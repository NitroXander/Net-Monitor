using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using NetMonitor.Core;
using NetMonitor.Service.Monitoring;

namespace NetMonitor.Service.Devices;

/// <summary>Lists devices on the local network from the ARP table, optionally after an ARP sweep of local subnets.</summary>
internal static class DeviceScanner
{
    private const int MaxSweepHosts = 1024;

    public static async Task<List<DeviceInfo>> GetDevicesAsync(bool sweep, CancellationToken cancel)
    {
        var swept = new Dictionary<string, string>();
        var own = new HashSet<string>();
        if (sweep)
        {
            try
            {
                swept = await ArpSweepAsync(own, cancel);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Error("Local network sweep failed", ex);
            }
        }

        var devices = ReadArpTable();
        // Swept devices normally land in the ARP table too, but entries can age out before it is read.
        foreach (var (ip, mac) in swept)
        {
            if (!own.Contains(ip) && devices.All(d => d.Ip != ip))
                devices.Add(new DeviceInfo { Ip = ip, Mac = mac });
        }
        devices.RemoveAll(d => own.Contains(d.Ip));
        await Parallel.ForEachAsync(devices, new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = cancel },
            async (device, token) =>
            {
                try
                {
                    device.Name = await HostResolver.ResolveAsync(device.Ip, TimeSpan.FromSeconds(1), token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Warn($"Name lookup for {device.Ip} failed: {ex.GetType().Name} {ex.Message}");
                }
            });
        return devices;
    }

    private static unsafe List<DeviceInfo> ReadArpTable()
    {
        var result = new List<DeviceInfo>();
        uint size = 0;
        Native.GetIpNetTable(null, ref size, true);
        if (size == 0)
            return result;

        var buffer = new byte[size];
        fixed (byte* p = buffer)
        {
            if (Native.GetIpNetTable(p, ref size, true) != 0)
                return result;

            var count = *(uint*)p;
            const int rowSize = 24;
            var seen = new HashSet<string>();
            for (var i = 0; i < count; i++)
            {
                var row = p + 4 + i * rowSize;
                var macLength = *(uint*)(row + 4);
                var address = *(uint*)(row + 16);
                var type = *(uint*)(row + 20);
                if (type is not (3 or 4) || macLength != 6)
                    continue;

                var octets = BitConverter.GetBytes(address);
                if (octets[0] >= 224 || octets[3] == 255 || octets[0] == 0)
                    continue;

                var mac = new ReadOnlySpan<byte>(row + 8, 6);
                if (mac.IndexOfAnyExcept((byte)0) < 0 || mac.IndexOfAnyExcept((byte)0xFF) < 0)
                    continue;

                var ip = new IPAddress(octets).ToString();
                if (!seen.Add(ip))
                    continue;
                result.Add(new DeviceInfo { Ip = ip, Mac = string.Join(':', mac.ToArray().Select(b => b.ToString("x2"))) });
            }
        }
        return result;
    }

    /// <summary>
    /// Sends an ARP request to every address in the local IPv4 subnets. Unlike ping this finds devices that drop ICMP,
    /// and it waits long enough for phones in Wi-Fi power save, which answer ARP slowly.
    /// </summary>
    private static async Task<Dictionary<string, string>> ArpSweepAsync(HashSet<string> own, CancellationToken cancel)
    {
        var targets = new List<IPAddress>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;
            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || unicast.PrefixLength < 22)
                    continue;

                own.Add(unicast.Address.ToString());
                var ip = BinaryPrimitives.ReadUInt32BigEndian(unicast.Address.GetAddressBytes());
                var mask = unicast.PrefixLength == 32 ? uint.MaxValue : ~(uint.MaxValue >> unicast.PrefixLength);
                var network = ip & mask;
                var broadcast = network | ~mask;
                for (var host = network + 1; host < broadcast && targets.Count < MaxSweepHosts; host++)
                {
                    if (host == ip)
                        continue;
                    var bytes = new byte[4];
                    BinaryPrimitives.WriteUInt32BigEndian(bytes, host);
                    targets.Add(new IPAddress(bytes));
                }
            }
        }

        var found = new System.Collections.Concurrent.ConcurrentDictionary<string, string>();
        await ProbeAsync(targets, found, 64, cancel);
        // Phones in deep Wi-Fi sleep can miss a single ARP request; give the silent addresses a second chance.
        await ProbeAsync(targets.Where(t => !found.ContainsKey(t.ToString())).ToList(), found, 128, cancel);

        var now = DateTime.UtcNow;
        foreach (var (ip, mac) in found)
            s_recent[ip] = (mac, now);
        foreach (var (ip, seen) in s_recent)
        {
            if (now - seen.Time > RecentWindow)
                s_recent.TryRemove(ip, out _);
            else
                found.TryAdd(ip, seen.Mac);
        }
        return new Dictionary<string, string>(found);
    }

    private static readonly TimeSpan RecentWindow = TimeSpan.FromMinutes(15);

    /// <summary>Devices answered recently, so a phone that dozes through one sweep doesn't vanish from the list.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Mac, DateTime Time)> s_recent = new();

    private static async Task ProbeAsync(List<IPAddress> targets, System.Collections.Concurrent.ConcurrentDictionary<string, string> found,
        int threads, CancellationToken cancel)
    {
        if (targets.Count == 0)
            return;
        // SendARP blocks for up to ~3 s per silent address, so use dedicated threads rather than starving the pool.
        var queue = new System.Collections.Concurrent.ConcurrentQueue<IPAddress>(targets);
        var workers = Enumerable.Range(0, Math.Min(threads, targets.Count)).Select(_ => Task.Factory.StartNew(() =>
        {
            while (!cancel.IsCancellationRequested && queue.TryDequeue(out var target))
            {
                if (Resolve(target) is { } mac)
                    found[target.ToString()] = mac;
            }
        }, cancel, TaskCreationOptions.LongRunning, TaskScheduler.Default));
        await Task.WhenAll(workers);
    }

    private static unsafe string? Resolve(IPAddress target)
    {
        var mac = stackalloc byte[8];
        uint length = 8;
        var destination = BitConverter.ToUInt32(target.GetAddressBytes());
        if (Native.SendARP(destination, 0, mac, ref length) != 0 || length != 6)
            return null;
        var span = new ReadOnlySpan<byte>(mac, 6);
        if (span.IndexOfAnyExcept((byte)0) < 0)
            return null;
        return string.Join(':', span.ToArray().Select(b => b.ToString("x2")));
    }
}
