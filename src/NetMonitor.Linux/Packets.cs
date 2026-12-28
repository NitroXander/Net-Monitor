using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using NetMonitor.Shared;

namespace NetMonitor.Linux;

internal readonly record struct PacketInfo(
    int Protocol, IPAddress Source, IPAddress Destination,
    int SourcePort, int DestinationPort, int Length, int PayloadOffset, int PayloadLength, byte TcpFlags)
{
    public string ProtocolName => Protocol switch { 6 => "TCP", 17 => "UDP", 1 => "ICMP", 58 => "ICMPv6", _ => $"IP {Protocol}" };
}

internal static class Packets
{
    public static bool TryParse(ReadOnlySpan<byte> data, int capturedLength, out PacketInfo packet)
    {
        packet = default;
        if (data.Length < 1) return false;
        var version = data[0] >> 4;
        IPAddress src, dst;
        int proto, offset, total;
        var fragment = false;

        if (version == 4)
        {
            if (data.Length < 20) return false;
            offset = (data[0] & 15) * 4;
            if (offset < 20 || data.Length < offset) return false;
            total = BinaryPrimitives.ReadUInt16BigEndian(data[2..]);
            if (total == 0) total = capturedLength;
            if (total < offset) return false;
            proto = data[9];
            src = new IPAddress(data.Slice(12, 4));
            dst = new IPAddress(data.Slice(16, 4));
            fragment = (BinaryPrimitives.ReadUInt16BigEndian(data[6..]) & 0x1fff) != 0;
        }
        else if (version == 6)
        {
            if (data.Length < 40) return false;
            var payload = BinaryPrimitives.ReadUInt16BigEndian(data[4..]);
            total = payload == 0 ? capturedLength : 40 + payload;
            proto = data[6];
            src = new IPAddress(data.Slice(8, 16));
            dst = new IPAddress(data.Slice(24, 16));
            offset = 40;
            for (var i = 0; i < 8; i++)
            {
                if (proto is 0 or 43 or 60)
                {
                    if (data.Length < offset + 2) return false;
                    var next = data[offset];
                    offset += (data[offset + 1] + 1) * 8;
                    proto = next;
                }
                else if (proto == 44)
                {
                    if (data.Length < offset + 8) return false;
                    var next = data[offset];
                    fragment = (BinaryPrimitives.ReadUInt16BigEndian(data[(offset + 2)..]) & 0xfff8) != 0;
                    offset += 8;
                    proto = next;
                    if (fragment) break;
                }
                else if (proto == 51)
                {
                    if (data.Length < offset + 2) return false;
                    var next = data[offset];
                    offset += (data[offset + 1] + 2) * 4;
                    proto = next;
                }
                else break;
                if (offset > data.Length) return false;
            }
        }
        else return false;

        int sport = 0, dport = 0;
        byte flags = 0;
        var transport = offset;
        if (!fragment && proto is 6 or 17)
        {
            var min = proto == 6 ? 20 : 8;
            if (data.Length < offset + min || total < offset + min) return false;
            sport = BinaryPrimitives.ReadUInt16BigEndian(data[offset..]);
            dport = BinaryPrimitives.ReadUInt16BigEndian(data[(offset + 2)..]);
            if (proto == 6)
            {
                var h = (data[offset + 12] >> 4) * 4;
                if (h < 20 || offset + h > total) return false;
                flags = data[offset + 13];
                transport = offset + h;
            }
            else transport = offset + 8;
        }
        return Finish(out packet, proto, src, dst, sport, dport, total, transport, flags);
    }

    private static bool Finish(out PacketInfo p, int proto, IPAddress src, IPAddress dst, int sport, int dport, int total, int transport, byte flags)
    {
        p = new PacketInfo(proto, src, dst, sport, dport, total, transport, Math.Max(0, total - transport), flags);
        return true;
    }

    /// <summary>Reads only the answer section of a DNS response to associate addresses with names.</summary>
    public static List<(string Ip, string Name)> ParseDns(ReadOnlySpan<byte> d)
    {
        var result = new List<(string, string)>();
        try
        {
            if (d.Length < 12 || (d[2] & 0x80) == 0) return result;
            int qd = BinaryPrimitives.ReadUInt16BigEndian(d[4..]);
            int an = BinaryPrimitives.ReadUInt16BigEndian(d[6..]);
            if (qd > 16 || an > 128) return result;
            var pos = 12;
            string question = "";
            for (var i = 0; i < qd; i++)
            {
                var n = ReadName(d, ref pos);
                if (i == 0) question = n;
                pos += 4;
            }
            for (var i = 0; i < an; i++)
            {
                var name = ReadName(d, ref pos);
                if (pos + 10 > d.Length) break;
                var type = BinaryPrimitives.ReadUInt16BigEndian(d[pos..]);
                var len = BinaryPrimitives.ReadUInt16BigEndian(d[(pos + 8)..]);
                pos += 10;
                if (pos + len > d.Length) break;
                if ((type == 1 && len == 4) || (type == 28 && len == 16))
                    result.Add((new IPAddress(d.Slice(pos, len)).ToString(), question.Length > 0 ? question : name));
                pos += len;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or FormatException) { }
        return result;
    }

    private static string ReadName(ReadOnlySpan<byte> d, ref int pos)
    {
        var labels = new List<string>();
        var p = pos;
        var jumped = false;
        for (var steps = 0; steps < 128; steps++)
        {
            if (p < 0 || p >= d.Length) throw new FormatException();
            var len = d[p++];
            if (len == 0)
            {
                if (!jumped) pos = p;
                return string.Join(".", labels);
            }
            if ((len & 0xc0) == 0xc0)
            {
                if (p >= d.Length) throw new FormatException();
                var target = ((len & 0x3f) << 8) | d[p++];
                if (!jumped) pos = p;
                jumped = true;
                p = target;
                continue;
            }
            if (len > 63 || p + len > d.Length) throw new FormatException();
            var chars = new char[len];
            for (var i = 0; i < len; i++)
            {
                var c = (char)d[p + i];
                chars[i] = char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '?';
            }
            labels.Add(new string(chars));
            p += len;
        }
        throw new FormatException();
    }
}

internal sealed record ProcessInfo(int Pid, string Key, string Name, uint Uid, string Cgroup, string StartTime);

internal sealed class SocketEntry
{
    public int Protocol;
    public IPAddress Local = IPAddress.Any;
    public int LocalPort;
    public IPAddress Remote = IPAddress.Any;
    public int RemotePort;
    public string State = "";
    public uint Uid;
    public ulong Inode;
    public ProcessInfo? Process;
}

internal sealed class SocketTable
{
    public Dictionary<(int, int), List<SocketEntry>> ByPort = [];
    public List<SocketEntry> All = [];
    public Dictionary<int, ProcessInfo> Processes = [];

    public SocketEntry? Find(int protocol, IPAddress local, int localPort, IPAddress remote, int remotePort)
    {
        if (!ByPort.TryGetValue((protocol, localPort), out var list)) return null;
        SocketEntry? best = null;
        var bestScore = -1;
        foreach (var s in list)
        {
            var score = 0;
            if (s.RemotePort != 0)
            {
                if (s.RemotePort != remotePort || !s.Remote.Equals(remote)) continue;
                score += 4;
            }
            if (!IsAny(s.Local))
            {
                if (!s.Local.Equals(local)) continue;
                score += 2;
            }
            if (s.Process is not null) score += 1;
            if (score > bestScore) { best = s; bestScore = score; }
        }
        return best;
    }

    private static bool IsAny(IPAddress ip) => ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any);
}

internal sealed class ProcessScanner
{
    public const string Unknown = "unknown";
    private readonly object _gate = new();
    private SocketTable _table = new();
    private long _lastRefresh;
    private long _lastFullFdScan;
    private Dictionary<ulong, ProcessInfo> _owners = [];
    private Dictionary<int, ProcessInfo> _processes = [];
    private readonly string _proc;

    public ProcessScanner(string proc = "/proc") => _proc = proc;

    public SocketTable Current { get { lock (_gate) return _table; } }

    public SocketTable Refresh(bool force = false, int maxAgeMs = 500)
    {
        lock (_gate)
        {
            var now = Environment.TickCount64;
            if (!force && _lastRefresh != 0 && now - _lastRefresh < maxAgeMs) return _table;
            _lastRefresh = now;
            var table = new SocketTable();
            foreach (var (file, proto) in new[] { ("tcp", 6), ("tcp6", 6), ("udp", 17), ("udp6", 17) })
            {
                try
                {
                    foreach (var line in File.ReadLines(Path.Combine(_proc, "net", file)))
                    {
                        var s = ParseSocket(line, proto);
                        if (s is not null) table.All.Add(s);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }

            var processes = new Dictionary<int, ProcessInfo>();
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(_proc))
                {
                    if (!int.TryParse(Path.GetFileName(dir), NumberStyles.None, CultureInfo.InvariantCulture, out var pid)) continue;
                    var info = ReadProcess(pid);
                    if (info is not null) processes[pid] = info;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

            var owners = new Dictionary<ulong, ProcessInfo>();
            foreach (var (inode, owner) in _owners)
            {
                if (processes.TryGetValue(owner.Pid, out var current) && current.StartTime == owner.StartTime)
                    owners[inode] = current;
            }

            var missing = new HashSet<ulong>();
            foreach (var s in table.All)
                if (s.Inode != 0 && !owners.ContainsKey(s.Inode)) missing.Add(s.Inode);

            var full = now - _lastFullFdScan > 5000;
            if (missing.Count > 0 || full)
            {
                if (full)
                {
                    _lastFullFdScan = now;
                    owners.Clear();
                }
                // Check newer processes first, since they are most likely to own newly opened connections.
                IEnumerable<KeyValuePair<int, ProcessInfo>> candidates = full
                    ? processes
                    : processes.OrderByDescending(p => p.Key);
                foreach (var (pid, info) in candidates)
                {
                    if (!full && missing.Count == 0)
                        break;
                    try
                    {
                        foreach (var fd in Directory.EnumerateFileSystemEntries(Path.Combine(_proc, pid.ToString(CultureInfo.InvariantCulture), "fd")))
                        {
                            string? target;
                            try { target = ReadLink(fd); }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                            if (target is null || !target.StartsWith("socket:[", StringComparison.Ordinal) || !target.EndsWith(']')) continue;
                            if (ulong.TryParse(target.AsSpan(8, target.Length - 9), out var inode))
                            {
                                missing.Remove(inode);
                                // Prefer the original owner only if none is known; otherwise keep a stable owner.
                                if (!owners.TryGetValue(inode, out var existing) || pid < existing.Pid)
                                    owners[inode] = info;
                            }
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }

            var live = new HashSet<ulong>(table.All.Select(s => s.Inode));
            foreach (var inode in owners.Keys.Where(k => !live.Contains(k)).ToArray()) owners.Remove(inode);

            foreach (var s in table.All)
            {
                if (owners.TryGetValue(s.Inode, out var owner)) s.Process = owner;
                var key = (s.Protocol, s.LocalPort);
                if (!table.ByPort.TryGetValue(key, out var list)) table.ByPort[key] = list = [];
                list.Add(s);
            }
            table.Processes = processes;
            _owners = owners;
            _processes = processes;
            _table = table;
            return table;
        }
    }

    private ProcessInfo? ReadProcess(int pid)
    {
        var dir = Path.Combine(_proc, pid.ToString(CultureInfo.InvariantCulture));
        try
        {
            var stat = File.ReadAllText(Path.Combine(dir, "stat"));
            var close = stat.LastIndexOf(')');
            if (close < 0) return null;
            var fields = stat[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            // fields[0] is field 3 (state); starttime is field 22.
            var start = fields.Length > 19 ? fields[19] : "";
            string? exe = null;
            try { exe = ReadLink(Path.Combine(dir, "exe")); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            if (exe is not null && exe.EndsWith(" (deleted)", StringComparison.Ordinal))
                exe = exe[..^10];

            uint uid = 0;
            try
            {
                foreach (var line in File.ReadLines(Path.Combine(dir, "status")))
                {
                    if (!line.StartsWith("Uid:", StringComparison.Ordinal)) continue;
                    var p = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    if (p.Length > 1) uint.TryParse(p[1], out uid);
                    break;
                }
            }
            catch (IOException) { }

            var cgroup = "";
            try
            {
                foreach (var line in File.ReadLines(Path.Combine(dir, "cgroup")))
                    if (line.StartsWith("0::", StringComparison.Ordinal)) cgroup = line[3..];
            }
            catch (IOException) { }

            if (string.IsNullOrEmpty(exe))
            {
                var open = stat.IndexOf('(');
                var comm = open >= 0 && close > open ? stat[(open + 1)..close] : pid.ToString(CultureInfo.InvariantCulture);
                return new ProcessInfo(pid, "process:" + comm, comm, uid, cgroup, start);
            }
            return new ProcessInfo(pid, exe, Path.GetFileName(exe), uid, cgroup, start);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
    private static extern nint readlink(string path, byte[] buffer, nuint size);

    private static string? ReadLink(string path)
    {
        var buffer = new byte[4096];
        var n = readlink(path, buffer, (nuint)buffer.Length);
        if (n < 0) return null;
        return System.Text.Encoding.UTF8.GetString(buffer, 0, (int)n);
    }

    public static SocketEntry? ParseSocket(string line, int protocol)
    {
        var p = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (p.Length < 10 || !p[0].EndsWith(':')) return null;
        if (!ParseEndpoint(p[1], out var local, out var lp) || !ParseEndpoint(p[2], out var remote, out var rp)) return null;
        if (!uint.TryParse(p[7], out var uid) || !ulong.TryParse(p[9], out var inode)) return null;
        var state = protocol == 6 ? p[3] switch
        {
            "01" => "Established",
            "02" => "Connecting",
            "03" => "Connecting",
            "04" or "05" or "06" or "08" or "09" or "0B" => "Closing",
            "07" => "Closed",
            "0A" => "Listening",
            _ => p[3]
        } : rp == 0 ? "Bound" : "Connected";
        return new SocketEntry
        {
            Protocol = protocol, Local = local, LocalPort = lp, Remote = remote, RemotePort = rp,
            State = state, Uid = uid, Inode = inode
        };
    }

    public static bool ParseEndpoint(string text, out IPAddress address, out int port)
    {
        address = IPAddress.Any;
        port = 0;
        var colon = text.IndexOf(':');
        if (colon < 0) return false;
        var hex = text.AsSpan(0, colon);
        if (hex.Length is not (8 or 32)) return false;
        if (!int.TryParse(text.AsSpan(colon + 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out port)) return false;
        byte[] bytes;
        try { bytes = Convert.FromHexString(hex); }
        catch (FormatException) { return false; }
        if (BitConverter.IsLittleEndian)
            for (var i = 0; i < bytes.Length; i += 4) Array.Reverse(bytes, i, 4);
        address = NetUtil.Normalize(new IPAddress(bytes));
        return true;
    }
}
