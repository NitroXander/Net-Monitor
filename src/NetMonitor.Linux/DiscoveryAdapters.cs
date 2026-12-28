using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using NetMonitor.Core;
using NetMonitor.Linux;
using NetMonitor.Service.Monitoring;
using NetMonitor.Service.Storage;

namespace NetMonitor.Service.Devices
{
    internal static class DeviceScanner
    {
        private const int MaxSweepHosts = 1024;

        public static async Task<List<DeviceInfo>> GetDevicesAsync(bool sweep, CancellationToken cancel)
        {
            var own = new HashSet<string>(StringComparer.Ordinal);
            var subnets = new List<(uint Address, int Prefix)>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;
                foreach (var u in nic.GetIPProperties().UnicastAddresses)
                {
                    own.Add(u.Address.ToString());
                    if (u.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var name = nic.Name;
                    if (name.StartsWith("docker") || name.StartsWith("veth") || name.StartsWith("br-") || name.StartsWith("virbr")) continue;
                    subnets.Add((BinaryPrimitives.ReadUInt32BigEndian(u.Address.GetAddressBytes()), u.PrefixLength));
                }
            }

            if (sweep)
            {
                var targets = new HashSet<uint>();
                foreach (var (address, originalPrefix) in subnets)
                {
                    // Limit large networks to the /22 surrounding this computer.
                    var prefix = Math.Clamp(originalPrefix, 22, 32);
                    if (prefix >= 31) continue;
                    var mask = uint.MaxValue << (32 - prefix);
                    var network = address & mask;
                    var broadcast = network | ~mask;
                    for (var host = network + 1; host < broadcast && targets.Count < MaxSweepHosts; host++)
                        if (host != address) targets.Add(host);
                }
                using var udp = new UdpClient(AddressFamily.InterNetwork);
                var count = 0;
                foreach (var target in targets)
                {
                    cancel.ThrowIfCancellationRequested();
                    var bytes = new byte[4];
                    BinaryPrimitives.WriteUInt32BigEndian(bytes, target);
                    try
                    {
                        // A UDP datagram to the discard port causes the kernel to resolve the neighbour with ARP.
                        await udp.SendAsync(new byte[] { 0 }, new IPEndPoint(new IPAddress(bytes), 9), cancel);
                    }
                    catch (SocketException) { }
                    if (++count % 64 == 0) await Task.Delay(20, cancel);
                }
                await Task.Delay(1500, cancel);
            }

            var devices = ReadArpTable();
            devices.RemoveAll(d => own.Contains(d.Ip));
            await Parallel.ForEachAsync(devices, new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = cancel },
                async (device, token) =>
                {
                    try { device.Name = await HostResolver.ResolveAsync(device.Ip, TimeSpan.FromSeconds(1), token); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Log.Warn($"Name lookup for {device.Ip} failed: {ex.GetType().Name}");
                    }
                });
            return devices;
        }

        public static List<DeviceInfo> ReadArpTable()
        {
            var devices = new Dictionary<string, DeviceInfo>(StringComparer.Ordinal);
            try
            {
                if (File.Exists("/proc/net/arp"))
                {
                    foreach (var line in File.ReadLines("/proc/net/arp").Skip(1))
                    {
                        var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (p.Length < 6 || p[2] == "0x0") continue;
                        Add(devices, p[0], p[3]);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

            try
            {
                var json = Native.Run("ip", ["-j", "neigh", "show"], timeoutMs: 3000);
                using var doc = JsonDocument.Parse(json);
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    if (!item.TryGetProperty("dst", out var dst) || !item.TryGetProperty("lladdr", out var mac)) continue;
                    if (item.TryGetProperty("state", out var state))
                    {
                        var states = state.ValueKind == JsonValueKind.Array
                            ? state.EnumerateArray().Select(s => s.GetString() ?? "").ToArray()
                            : [state.ToString()];
                        if (states.Any(s => s is "FAILED" or "INCOMPLETE")) continue;
                    }
                    Add(devices, dst.GetString() ?? "", mac.GetString() ?? "");
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or TimeoutException or System.ComponentModel.Win32Exception) { }
            return [.. devices.Values];
        }

        private static void Add(Dictionary<string, DeviceInfo> devices, string ip, string mac)
        {
            if (!IPAddress.TryParse(ip, out _) || mac.Length != 17 || mac == "00:00:00:00:00:00" ||
                mac.Equals("ff:ff:ff:ff:ff:ff", StringComparison.OrdinalIgnoreCase)) return;
            devices.TryAdd(ip, new DeviceInfo { Ip = ip, Mac = mac.ToUpperInvariant() });
        }

        public static string? Resolve(IPAddress target)
        {
            try
            {
                using var udp = new UdpClient(target.AddressFamily);
                udp.Send(new byte[] { 0 }, 1, new IPEndPoint(target, 9));
                Thread.Sleep(100);
            }
            catch (SocketException) { }
            return ReadArpTable().FirstOrDefault(d => d.Ip == target.ToString())?.Mac;
        }
    }
}

namespace NetMonitor.Service.Monitoring
{
    /// <summary>Watches Linux autostart entries, systemd units, cron jobs, the hosts file and proxy settings.</summary>
    internal sealed class SystemWatcher : IDisposable
    {
        private readonly UsageStore _store;
        private readonly Func<bool> _enabled;
        private readonly Func<bool> _proxyEnabled;
        private readonly string _snapshotPath;
        private readonly Timer _timer;
        private Dictionary<string, string>? _last;
        private int _running;

        public SystemWatcher(UsageStore store, string dataDirectory, Func<bool> enabled, Func<bool> proxyEnabled)
        {
            _store = store;
            _enabled = enabled;
            _proxyEnabled = proxyEnabled;
            _snapshotPath = Path.Combine(dataDirectory, "linux-system-snapshot.json");
            _timer = new Timer(_ => Poll(), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30));
        }

        private void Poll()
        {
            if (Interlocked.Exchange(ref _running, 1) == 1) return;
            try
            {
                var current = Snapshot();
                if (_last is null && File.Exists(_snapshotPath))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(_snapshotPath));
                    _last = doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "", StringComparer.Ordinal);
                }
                if (_last is not null)
                {
                    foreach (var (key, value) in current)
                    {
                        if (_last.TryGetValue(key, out var old))
                        {
                            if (old != value) Report(key, value, false);
                        }
                        else Report(key, value, true);
                    }
                    foreach (var (key, value) in _last)
                        if (!current.ContainsKey(key) && _enabled() && !key.StartsWith("hosts|") && !key.StartsWith("proxy|"))
                            _store.AddAlert(AlertKinds.Startup, $"Removed from startup: {Path.GetFileName(key)}", key, null);
                }
                if (_last is null || _last.Count != current.Count || current.Any(e => !_last.TryGetValue(e.Key, out var v) || v != e.Value))
                {
                    using var ms = new MemoryStream();
                    using (var w = new Utf8JsonWriter(ms))
                    {
                        w.WriteStartObject();
                        foreach (var (k, v) in current) w.WriteString(k, v);
                        w.WriteEndObject();
                    }
                    File.WriteAllBytes(_snapshotPath, ms.ToArray());
                }
                _last = current;
            }
            catch (Exception ex) { Log.Error("Startup/hosts check failed", ex); }
            finally { Volatile.Write(ref _running, 0); }
        }

        private void Report(string key, string value, bool added)
        {
            if (key.StartsWith("proxy|", StringComparison.Ordinal))
            {
                if (_proxyEnabled())
                    _store.AddAlert(AlertKinds.Network, "Proxy settings changed", $"{key[6..]}: {value}", null);
            }
            else if (!_enabled()) return;
            else if (key.StartsWith("hosts|", StringComparison.Ordinal))
                _store.AddAlert(AlertKinds.Hosts, "The hosts file was changed",
                    $"{LinuxPlatform.HostsPath} now has {value}. Programs can use it to redirect websites.", null);
            else
                _store.AddAlert(AlertKinds.Startup,
                    added ? $"Added to startup: {Path.GetFileName(key)}" : $"Startup entry changed: {Path.GetFileName(key)}",
                    $"{key}: {value}", null);
        }

        private static Dictionary<string, string> Snapshot()
        {
            var entries = new Dictionary<string, string>(StringComparer.Ordinal);

            void FileEntry(string path)
            {
                try
                {
                    var info = new FileInfo(path);
                    var link = info.LinkTarget;
                    if (!info.Exists && link is null) return;
                    // Record metadata only: user-controlled paths must not make the root service read arbitrary files.
                    entries["startup|" + path] = link is not null
                        ? $"link to {link}"
                        : $"{info.Length} bytes, {info.LastWriteTimeUtc:O}";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }

            void Folder(string path, bool recursive = false)
            {
                try
                {
                    if (!Directory.Exists(path)) return;
                    var options = new EnumerationOptions
                    {
                        RecurseSubdirectories = recursive,
                        IgnoreInaccessible = true,
                        AttributesToSkip = 0,
                        MaxRecursionDepth = 2,
                        ReturnSpecialDirectories = false
                    };
                    foreach (var file in Directory.EnumerateFiles(path, "*", options).Take(5000))
                        FileEntry(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }

            Folder("/etc/xdg/autostart");
            Folder("/etc/systemd/system", true);
            Folder("/etc/cron.d");
            Folder("/etc/cron.hourly");
            Folder("/etc/cron.daily");
            Folder("/etc/cron.weekly");
            Folder("/etc/cron.monthly");
            Folder("/var/spool/cron/crontabs");
            FileEntry("/etc/crontab");
            FileEntry("/etc/rc.local");

            var homes = new List<string> { "/root" };
            try
            {
                if (Directory.Exists("/home")) homes.AddRange(Directory.EnumerateDirectories("/home"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            foreach (var home in homes)
            {
                Folder(Path.Combine(home, ".config", "autostart"));
                Folder(Path.Combine(home, ".config", "systemd", "user"), true);
            }

            foreach (var path in new[] { "/etc/environment", "/etc/profile", "/etc/apt/apt.conf" })
                Proxy(path);
            try
            {
                if (Directory.Exists("/etc/profile.d"))
                    foreach (var path in Directory.EnumerateFiles("/etc/profile.d")) Proxy(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

            void Proxy(string path)
            {
                try
                {
                    if (!File.Exists(path)) return;
                    var lines = File.ReadLines(path).Where(l => l.Contains("proxy", StringComparison.OrdinalIgnoreCase) &&
                                                               !l.TrimStart().StartsWith('#')).ToArray();
                    if (lines.Length > 0) entries["proxy|" + path] = string.Join("; ", lines);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }

            var hosts = LinuxPlatform.HostsPath;
            if (File.Exists(hosts))
            {
                var text = Protection.ProtectionManager.WithoutSection(File.ReadAllText(hosts)).TrimEnd();
                var bytes = System.Text.Encoding.UTF8.GetBytes(text);
                var lines = text.Split('\n').Count(l => l.Trim() is { Length: > 0 } t && !t.StartsWith('#'));
                entries["hosts|contents"] = $"{lines} active entr{(lines == 1 ? "y" : "ies")} (sha256 {Convert.ToHexString(SHA256.HashData(bytes))[..16]})";
            }
            return entries;
        }

        public void Dispose() => _timer.Dispose();
    }
}
