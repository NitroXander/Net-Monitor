using System.Buffers.Binary;
using System.ComponentModel;
using NetMonitor.Service;

namespace NetMonitor.Linux;

internal sealed class Capture : IDisposable
{
    private int _fd = -1;
    private Thread? _thread;
    private volatile bool _running;
    private readonly Action<PacketInfo, bool, byte[]?> _onPacket;
    private volatile HashSet<int> _ignored = [];
    private long _lastInterfaceRefresh;
    private volatile bool _refreshInterfaces = true;

    public string Status { get; private set; } = "Starting";
    public bool Running => _running;

    public Capture(Action<PacketInfo, bool, byte[]?> onPacket) => _onPacket = onPacket;

    public void Start()
    {
        try
        {
            RefreshInterfaces();
            var protocol = Native.Htons(0x0003); // ETH_P_ALL
            _fd = Native.socket(Native.AF_PACKET, Native.SOCK_DGRAM | Native.SOCK_CLOEXEC, protocol);
            if (_fd < 0) throw new Win32Exception(Native.Err);
            Native.SetTimeout(_fd, 500);
            Native.SetInt(_fd, Native.SO_RCVBUF, 8 * 1024 * 1024);
            _running = true;
            Status = "Monitoring network traffic";
            _thread = new Thread(Loop) { IsBackground = true, Name = "NetMonitor capture" };
            _thread.Start();
        }
        catch (Exception ex)
        {
            if (_fd >= 0) Native.close(_fd);
            _fd = -1;
            _running = false;
            Status = "Packet capture unavailable: " + ex.Message;
            Log.Warn(Status);
        }
    }

    public void RefreshInterfaces()
    {
        if (!_refreshInterfaces && Environment.TickCount64 - _lastInterfaceRefresh < 10000) return;
        _refreshInterfaces = false;
        _lastInterfaceRefresh = Environment.TickCount64;
        var ignored = new HashSet<int>();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories("/sys/class/net"))
            {
                var name = Path.GetFileName(dir);
                try
                {
                    var index = int.Parse(File.ReadAllText(Path.Combine(dir, "ifindex")).Trim());
                    var type = File.ReadAllText(Path.Combine(dir, "type")).Trim();
                    // Container and VM bridge ports duplicate traffic seen on the host's uplink.
                    if (type == "772" || name.StartsWith("veth", StringComparison.Ordinal) ||
                        name.StartsWith("docker", StringComparison.Ordinal) ||
                        name.StartsWith("br-", StringComparison.Ordinal) ||
                        name.StartsWith("virbr", StringComparison.Ordinal))
                        ignored.Add(index);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        _ignored = ignored;
    }

    private void Loop()
    {
        var buffer = new byte[65536];
        var addr = new byte[20];
        try
        {
            while (_running)
            {
                var addrLen = addr.Length;
                const int msgTrunc = 0x20;
                // Read only headers, except for DNS responses, which need more bytes.
                var n = (int)Native.recvfrom(_fd, buffer, (nuint)buffer.Length, msgTrunc, addr, ref addrLen);
                if (n < 0)
                {
                    var e = Native.Err;
                    if (e is Native.EINTR or Native.EAGAIN or Native.ENOBUFS) continue;
                    Status = "Packet capture stopped: " + new Win32Exception(e).Message;
                    Log.Warn(Status);
                    break;
                }
                if (addrLen < 12) continue;
                var protocol = BinaryPrimitives.ReadUInt16BigEndian(addr.AsSpan(2));
                var index = BitConverter.ToInt32(addr, 4);
                var kind = addr[10];
                if (_ignored.Contains(index) || kind == 3) continue; // PACKET_OTHERHOST
                var length = Math.Min(n, buffer.Length);
                var offset = 0;

                // VLAN-tagged frames can retain their tag on some devices.
                if (protocol is 0x8100 or 0x88a8)
                {
                    if (length < 4) continue;
                    protocol = BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(2));
                    offset = 4;
                }
                if (protocol is not (0x0800 or 0x86dd)) continue;
                var data = buffer.AsSpan(offset, length - offset);
                if (!Packets.TryParse(data, n - offset, out var packet)) continue;

                byte[]? dns = null;
                if (packet.Protocol == 17 && packet.SourcePort == 53 &&
                    packet.PayloadOffset + packet.PayloadLength <= data.Length)
                    dns = data.Slice(packet.PayloadOffset, packet.PayloadLength).ToArray();

                _onPacket(packet, kind != 4, dns); // PACKET_OUTGOING = 4
            }
        }
        catch (Exception ex)
        {
            Status = "Packet capture stopped: " + ex.Message;
            Log.Error("Capture failed", ex);
        }
        finally
        {
            _running = false;
        }
    }

    public void Dispose()
    {
        _running = false;
        _thread?.Join(2000);
        if (_fd >= 0) Native.close(_fd);
        _fd = -1;
    }
}

internal sealed class Hardware
{
    private ulong _lastTotal, _lastIdle;
    private ulong _lastRead, _lastWrite;
    private long _lastTime;

    public List<NetMonitor.Shared.Metric> Read()
    {
        var metrics = new List<NetMonitor.Shared.Metric>();
        void Add(string name, string value, double percent = -1) =>
            metrics.Add(new() { Name = name, Value = value, Percent = percent });

        Try(() =>
        {
            var first = File.ReadLines("/proc/stat").First();
            var v = first.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(ulong.Parse).ToArray();
            // guest and guest_nice are already included in user and nice.
            ulong total = 0;
            for (var i = 0; i < Math.Min(8, v.Length); i++) total += v[i];
            var idle = v[3] + (v.Length > 4 ? v[4] : 0);
            var dt = total - _lastTotal;
            var di = idle - _lastIdle;
            var cpu = _lastTotal != 0 && dt > 0 ? 100.0 * (dt - Math.Min(dt, di)) / dt : 0;
            _lastTotal = total;
            _lastIdle = idle;
            Add("CPU", $"{cpu:0.0}% · {Environment.ProcessorCount} logical processors", cpu);
        });

        Try(() =>
        {
            var mem = new Dictionary<string, long>();
            foreach (var line in File.ReadLines("/proc/meminfo"))
            {
                var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (p.Length >= 2 && long.TryParse(p[1], out var value)) mem[p[0].TrimEnd(':')] = value * 1024;
            }
            var total = mem.GetValueOrDefault("MemTotal");
            var used = total - mem.GetValueOrDefault("MemAvailable", mem.GetValueOrDefault("MemFree"));
            Add("Memory", $"{NetMonitor.Core.ByteFormat.Size(used)} / {NetMonitor.Core.ByteFormat.Size(total)}", Pct(used, total));
            var swap = mem.GetValueOrDefault("SwapTotal");
            if (swap > 0)
            {
                var su = swap - mem.GetValueOrDefault("SwapFree");
                Add("Swap", $"{NetMonitor.Core.ByteFormat.Size(su)} / {NetMonitor.Core.ByteFormat.Size(swap)}", Pct(su, swap));
            }
        });

        Try(() =>
        {
            ulong read = 0, write = 0;
            foreach (var line in File.ReadLines("/proc/diskstats"))
            {
                var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (p.Length < 10) continue;
                var name = p[2];
                if (name.StartsWith("loop") || name.StartsWith("ram") || name.StartsWith("dm-") || name.StartsWith("zram")) continue;
                if (!Directory.Exists($"/sys/block/{name}")) continue;
                read += ulong.Parse(p[5]) * 512;
                write += ulong.Parse(p[9]) * 512;
            }
            var now = Environment.TickCount64;
            var seconds = _lastTime == 0 ? 0 : (now - _lastTime) / 1000.0;
            var rr = seconds > 0 && read >= _lastRead ? (read - _lastRead) / seconds : 0;
            var wr = seconds > 0 && write >= _lastWrite ? (write - _lastWrite) / seconds : 0;
            _lastRead = read; _lastWrite = write; _lastTime = now;
            Add("Disk activity", $"Read {NetMonitor.Core.ByteFormat.Rate(rr)} · Write {NetMonitor.Core.ByteFormat.Rate(wr)}");
        });

        Try(() =>
        {
            var seen = new HashSet<string>();
            foreach (var line in File.ReadLines("/proc/mounts"))
            {
                var p = line.Split(' ');
                if (p.Length < 3) continue;
                if (!p[0].StartsWith("/dev/", StringComparison.Ordinal) && p[1] != "/") continue;
                if (p[2] is "squashfs" or "tmpfs" or "devtmpfs" or "overlay") continue;
                if (!seen.Add(p[0])) continue;
                var mount = p[1].Replace("\\040", " ");
                try
                {
                    var d = new DriveInfo(mount);
                    var total = d.TotalSize;
                    var used = total - d.TotalFreeSpace;
                    Add("Storage " + mount, $"{NetMonitor.Core.ByteFormat.Size(used)} / {NetMonitor.Core.ByteFormat.Size(total)}", Pct(used, total));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
            }
        });

        Try(() =>
        {
            if (!Directory.Exists("/sys/class/drm")) return;
            foreach (var card in Directory.EnumerateDirectories("/sys/class/drm", "card*").Order())
            {
                var name = Path.GetFileName(card);
                if (name.Contains('-')) continue;
                var busy = ReadText(Path.Combine(card, "device", "gpu_busy_percent"));
                var used = ReadText(Path.Combine(card, "device", "mem_info_vram_used"));
                var total = ReadText(Path.Combine(card, "device", "mem_info_vram_total"));
                double percent = -1;
                var parts = new List<string>();
                if (double.TryParse(busy, System.Globalization.CultureInfo.InvariantCulture, out var b))
                {
                    percent = b;
                    parts.Add($"{b:0}%");
                }
                if (long.TryParse(used, out var u) && long.TryParse(total, out var t) && t > 0)
                    parts.Add($"{NetMonitor.Core.ByteFormat.Size(u)} / {NetMonitor.Core.ByteFormat.Size(t)}");
                if (parts.Count > 0) Add("GPU " + name, string.Join(" · ", parts), percent);
            }
        });

        Try(() =>
        {
            if (!Directory.Exists("/sys/class/thermal")) return;
            foreach (var zone in Directory.EnumerateDirectories("/sys/class/thermal", "thermal_zone*").Take(12))
            {
                if (double.TryParse(ReadText(Path.Combine(zone, "temp")), System.Globalization.CultureInfo.InvariantCulture, out var t))
                    Add("Temperature " + (ReadText(Path.Combine(zone, "type")) ?? Path.GetFileName(zone)), $"{t / 1000:0.0} °C");
            }
        });

        Try(() =>
        {
            if (!Directory.Exists("/sys/class/power_supply")) return;
            foreach (var supply in Directory.EnumerateDirectories("/sys/class/power_supply"))
            {
                if (ReadText(Path.Combine(supply, "type")) != "Battery") continue;
                if (double.TryParse(ReadText(Path.Combine(supply, "capacity")), System.Globalization.CultureInfo.InvariantCulture, out var c))
                    Add("Battery " + Path.GetFileName(supply), $"{c:0}% · {ReadText(Path.Combine(supply, "status"))}", c);
            }
        });

        Try(() =>
        {
            var load = File.ReadAllText("/proc/loadavg").Split(' ');
            Add("Load average", string.Join(" / ", load.Take(3)));
            var up = double.Parse(File.ReadAllText("/proc/uptime").Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture);
            var ts = TimeSpan.FromSeconds(up);
            Add("Uptime", $"{(int)ts.TotalDays}d {ts.Hours}h {ts.Minutes}m");
        });

        Try(() =>
        {
            foreach (var line in File.ReadLines("/proc/net/dev").Skip(2))
            {
                var colon = line.IndexOf(':');
                if (colon < 0) continue;
                var name = line[..colon].Trim();
                if (name == "lo") continue;
                var p = line[(colon + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (p.Length < 9) continue;
                var state = ReadText($"/sys/class/net/{name}/operstate") ?? "unknown";
                Add("Interface " + name, $"{state} · received {NetMonitor.Core.ByteFormat.Size(double.Parse(p[0], System.Globalization.CultureInfo.InvariantCulture))} · sent {NetMonitor.Core.ByteFormat.Size(double.Parse(p[8], System.Globalization.CultureInfo.InvariantCulture))}");
            }
        });
        return metrics;
    }

    private static double Pct(double a, double b) => b <= 0 ? 0 : Math.Clamp(a * 100 / b, 0, 100);

    private static string? ReadText(string path)
    {
        try { return File.ReadAllText(path).Trim(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static void Try(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or InvalidOperationException or IndexOutOfRangeException) { }
    }
}
