using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using NetMonitor.Core;
using NetMonitor.Service.Devices;
using NetMonitor.Service.Storage;

namespace NetMonitor.Service.Monitoring;

/// <summary>The network the PC is on, identified by the router's hardware (MAC) address.</summary>
internal sealed record NetworkIdentity(string Id, string Name);

/// <summary>
/// Polls the active network once a minute. Reports network changes (for automatic profile switching), and alerts when
/// the router's MAC address changes on the same connection (a sign of ARP spoofing), when the DNS servers change, and
/// when a device joins that was never seen on this network before.
/// </summary>
internal sealed partial class NetworkWatcher : IDisposable
{
    private const int MaxDeviceAlerts = 5;

    private readonly UsageStore _store;
    private readonly Func<ServiceSettings> _settings;
    private readonly Timer _timer;
    private readonly Lock _devicesLock = new();
    private (string Nic, string Gateway, string Own, string Mac)? _last;
    private long _lastDeviceCheck;
    private int _running;

    public NetworkIdentity? Current { get; private set; }

    /// <summary>Raised on a timer thread when the PC joins a different network.</summary>
    public event Action<NetworkIdentity>? Changed;

    public NetworkWatcher(UsageStore store, Func<ServiceSettings> settings)
    {
        _store = store;
        _settings = settings;
        _timer = new Timer(_ => Poll(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60));
        NetworkChange.NetworkAddressChanged += OnAddressChanged;
    }

    private void OnAddressChanged(object? sender, EventArgs e) => _timer.Change(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60));

    private void Poll()
    {
        if (Interlocked.Exchange(ref _running, 1) == 1)
            return;
        try
        {
            if (ActiveNetwork() is not { } active)
            {
                Current = null;
                _last = null;
                return;
            }
            var (nic, gateway, own, prefix) = active;
            var mac = RouterMac(gateway);
            var id = mac ?? "nic:" + nic.Id;
            if (Current?.Id != id)
            {
                Current = new NetworkIdentity(id, (mac is null ? null : ProfileName(mac)) ?? WifiName(nic) ?? nic.Name);
                Log.Info($"Network: {Current.Name} ({id})");
                Changed?.Invoke(Current);
            }

            var settings = _settings();
            var connection = (nic.Id, gateway.ToString(), own.ToString(), mac ?? "");
            if (settings.AlertNetworkChanges && mac is not null && _last is { } last && last.Mac.Length > 0 &&
                last.Nic == connection.Item1 && last.Gateway == connection.Item2 && last.Own == connection.Item3 && last.Mac != mac)
            {
                _store.AddAlert(AlertKinds.Network, $"Your router's hardware address changed on {Current.Name}",
                    $"The router {gateway} now answers from {mac} instead of {last.Mac} on the same connection. Another device on the " +
                    "network may be impersonating it (ARP spoofing) to read your traffic. If you didn't replace the router, disconnect and investigate.",
                    null);
            }
            _last = connection;
            CheckDns(nic, Current, settings);
            if (Environment.TickCount64 - _lastDeviceCheck >= 300_000)
                CheckDevices(Current, own, prefix, gateway, null);
        }
        catch (Exception ex)
        {
            Log.Error("Network check failed", ex);
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    /// <summary>Records devices from a scan the user started, so a new device shows up straight away.</summary>
    public void OnDevicesScanned(List<DeviceInfo> devices)
    {
        try
        {
            if (Current is { } network && ActiveNetwork() is { } active)
                CheckDevices(network, active.Own, active.Prefix, active.Gateway, devices);
        }
        catch (Exception ex)
        {
            Log.Error("Recording scanned devices failed", ex);
        }
    }

    private void CheckDns(NetworkInterface nic, NetworkIdentity network, ServiceSettings settings)
    {
        var servers = string.Join(", ", nic.GetIPProperties().DnsAddresses
            .Where(a => !a.IsIPv6SiteLocal)
            .Select(a => a.ToString())
            .Order(StringComparer.Ordinal));
        if (servers.Length == 0)
            return;
        var state = "net.dns." + network.Id;
        var previous = _store.GetState(state);
        if (previous == servers)
            return;
        _store.SetState(state, servers);
        if (previous is not null && settings.AlertNetworkChanges)
        {
            _store.AddAlert(AlertKinds.Network, $"DNS servers changed on {network.Name}",
                $"Now {servers} (was {previous}). Malware can change DNS servers to redirect websites. It's harmless if you or your " +
                "router changed them.", null);
        }
    }

    private void CheckDevices(NetworkIdentity network, IPAddress own, int prefix, IPAddress gateway, List<DeviceInfo>? scanned)
    {
        lock (_devicesLock)
        {
            _lastDeviceCheck = Environment.TickCount64;
            var now = ByteFormat.UnixNow();
            var devices = (scanned ?? DeviceScanner.ReadArpTable())
                .Where(d => IPAddress.TryParse(d.Ip, out var ip) && !ip.Equals(own) && SameSubnet(ip, own, prefix))
                .ToList();
            var learnState = "net.devices." + network.Id;
            var learning = _store.GetState(learnState) is null;
            var added = devices.Where(d => _store.TouchDevice(network.Id, d.Mac, d.Ip, now)).ToList();
            if (learning)
            {
                // The first look at a network only learns who is there.
                _store.SetState(learnState, now.ToString());
                return;
            }
            if (added.Count == 0 || !_settings().AlertNewDevice)
                return;
            if (added.Count > MaxDeviceAlerts)
            {
                _store.AddAlert(AlertKinds.NewDevice, $"{added.Count} new devices on {network.Name}",
                    string.Join(", ", added.Select(d => $"{d.Name ?? d.Ip} ({d.Mac})")), null);
                return;
            }
            foreach (var device in added)
            {
                var name = device.Name ?? TryResolve(device.Ip);
                var kind = device.Ip == gateway.ToString() ? " It answers as your router." : IsPrivateMac(device.Mac)
                    ? " It uses a private (randomised) Wi-Fi address, as phones, tablets and laptops do." : "";
                _store.AddAlert(AlertKinds.NewDevice, $"New device on {network.Name}: {name ?? device.Ip}",
                    $"IP address {device.Ip}, MAC address {device.Mac}.{kind} If you don't recognise it, check who has your Wi-Fi password.",
                    null);
            }
        }
    }

    private static string? TryResolve(string ip)
    {
        try
        {
            return HostResolver.ResolveAsync(ip, TimeSpan.FromSeconds(1), CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool IsPrivateMac(string mac) =>
        mac.Length >= 2 && byte.TryParse(mac[..2], System.Globalization.NumberStyles.HexNumber, null, out var first) && (first & 0x02) != 0;

    private static bool SameSubnet(IPAddress a, IPAddress b, int prefix)
    {
        if (a.AddressFamily != AddressFamily.InterNetwork || b.AddressFamily != AddressFamily.InterNetwork)
            return false;
        var mask = prefix <= 0 ? 0u : prefix >= 32 ? uint.MaxValue : ~(uint.MaxValue >> prefix);
        return (BinaryPrimitives.ReadUInt32BigEndian(a.GetAddressBytes()) & mask) == (BinaryPrimitives.ReadUInt32BigEndian(b.GetAddressBytes()) & mask);
    }

    /// <summary>The adapter carrying the default route (physical adapters before VPNs), with its gateway and IPv4 address.</summary>
    private static (NetworkInterface Nic, IPAddress Gateway, IPAddress Own, int Prefix)? ActiveNetwork()
    {
        var candidates = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .OrderBy(n => n.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet ? 0 : 1);
        foreach (var nic in candidates)
        {
            var props = nic.GetIPProperties();
            var gateway = props.GatewayAddresses.Select(g => g.Address)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any));
            var own = props.UnicastAddresses.FirstOrDefault(u => u.Address.AddressFamily == AddressFamily.InterNetwork);
            if (gateway is not null && own is not null)
                return (nic, gateway, own.Address, own.PrefixLength);
        }
        return null;
    }

    private static string? RouterMac(IPAddress gateway)
    {
        var ip = gateway.ToString();
        return DeviceScanner.ReadArpTable().FirstOrDefault(d => d.Ip == ip)?.Mac ?? DeviceScanner.Resolve(gateway);
    }

    /// <summary>
    /// The name Windows gave the network (the SSID for Wi-Fi), from its network list, matched by router MAC.
    /// netsh hides the SSID from services without location access on recent Windows versions.
    /// </summary>
    private static string? ProfileName(string routerMac)
    {
        try
        {
            using var signatures = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\NetworkList\Signatures\Unmanaged");
            if (signatures is null)
                return null;
            foreach (var name in signatures.GetSubKeyNames())
            {
                using var signature = signatures.OpenSubKey(name);
                if (signature?.GetValue("DefaultGatewayMac") is not byte[] { Length: 6 } bytes ||
                    !string.Equals(Convert.ToHexString(bytes), routerMac.Replace(":", ""), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (signature.GetValue("FirstNetwork") is string { Length: > 0 } first)
                    return first;
                if (signature.GetValue("Description") is string { Length: > 0 } description)
                    return description;
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or IOException or UnauthorizedAccessException)
        {
        }
        return null;
    }

    private static string? WifiName(NetworkInterface nic)
    {
        if (nic.NetworkInterfaceType != NetworkInterfaceType.Wireless80211)
            return null;
        try
        {
            using var process = Process.Start(new ProcessStartInfo("netsh", "wlan show interfaces")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (process is null)
                return null;
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(3000);
            var match = SsidLine().Match(output);
            return match.Success ? match.Groups[1].Value : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"^\s*SSID\s*:\s*(.+?)\s*$", RegexOptions.Multiline)]
    private static partial Regex SsidLine();

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnAddressChanged;
        _timer.Dispose();
    }
}
