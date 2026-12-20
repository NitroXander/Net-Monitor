using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using NetMonitor.Core;
using NetMonitor.Service.Monitoring;

namespace NetMonitor.Service.Devices;

/// <summary>Lists devices on the local network from the ARP table, optionally after a ping sweep of local subnets.</summary>
internal static class DeviceScanner
{
    private const int MaxSweepHosts = 1024;

    public static async Task<List<DeviceInfo>> GetDevicesAsync(bool sweep, CancellationToken cancel)
    {
        if (sweep)
        {
            try
            {
                await PingSweepAsync(cancel);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Error("Local network sweep failed", ex);
            }
        }

        var devices = ReadArpTable();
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

    private static async Task PingSweepAsync(CancellationToken cancel)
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

        await Parallel.ForEachAsync(targets, new ParallelOptions { MaxDegreeOfParallelism = 64, CancellationToken = cancel },
            async (target, _) =>
            {
                try
                {
                    using var ping = new Ping();
                    await ping.SendPingAsync(target, 400);
                }
                catch (Exception ex) when (ex is PingException or NetworkInformationException or SocketException)
                {
                }
            });
    }
}
