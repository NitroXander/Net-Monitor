using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Text;
using NetMonitor.Service;
using NetMonitor.Shared;

namespace NetMonitor.Linux;

internal sealed class Policy
{
    public bool Enabled = true;
    public bool BlockAll;
    public bool AskToConnect;
    public bool RatesEnabled = true;
    public Dictionary<string, AppRule> Rules = new(StringComparer.Ordinal);
    public HashSet<string> Known = new(StringComparer.Ordinal);
    public Dictionary<string, CountryRanges> Countries = new(StringComparer.OrdinalIgnoreCase);

    public bool Active => (Enabled && (BlockAll || AskToConnect ||
        Rules.Values.Any(r => r.Inbound != Modes.Allow || r.Outbound != Modes.Allow))) ||
        Countries.Count > 0 ||
        (RatesEnabled && Rules.Values.Any(r => r.DownloadLimit > 0 || r.UploadLimit > 0));

    public Policy Copy() => new()
    {
        Enabled = Enabled, BlockAll = BlockAll, AskToConnect = AskToConnect, RatesEnabled = RatesEnabled,
        Rules = Rules.ToDictionary(r => r.Key, r => Clone(r.Value), StringComparer.Ordinal),
        Known = new HashSet<string>(Known, StringComparer.Ordinal),
        Countries = new Dictionary<string, CountryRanges>(Countries, StringComparer.OrdinalIgnoreCase)
    };

    public static AppRule Clone(AppRule r) => new()
    {
        App = r.App, Inbound = r.Inbound, Outbound = r.Outbound,
        DownloadLimit = r.DownloadLimit, UploadLimit = r.UploadLimit, ExpiresAt = r.ExpiresAt
    };

    public enum Decision { Allow, Block, Ask }

    public Decision Evaluate(string? app, bool inbound, IPAddress remote)
    {
        if (IPAddress.IsLoopback(remote)) return Decision.Allow;
        // Country rules are independent of the application firewall switch, as on Windows.
        foreach (var country in Countries.Values)
            if (country.Contains(remote)) return Decision.Block;
        if (!Enabled) return Decision.Allow;
        if (BlockAll) return Decision.Block;
        if (app is null) return Decision.Allow;
        if (Rules.TryGetValue(app, out var rule) && (rule.ExpiresAt <= 0 || rule.ExpiresAt > NetUtil.Now))
        {
            var mode = inbound ? rule.Inbound : rule.Outbound;
            if (mode == Modes.Block) return Decision.Block;
            if (mode == Modes.Local && !NetMonitor.Service.Geo.GeoIpDatabase.IsLocal(remote)) return Decision.Block;
        }
        if (AskToConnect && app.StartsWith('/') && !Known.Contains(app) && !LinuxPlatform.IsSystemPath(app))
            return Decision.Ask;
        return Decision.Allow;
    }
}

internal sealed class CountryRanges
{
    private readonly (byte[] Start, byte[] End)[] _ranges;

    public CountryRanges(IEnumerable<string> ranges)
    {
        var list = new List<(byte[] Start, byte[] End)>();
        foreach (var range in ranges)
        {
            var dash = range.IndexOf('-');
            if (dash < 0) continue;
            if (IPAddress.TryParse(range[..dash], out var start) && IPAddress.TryParse(range[(dash + 1)..], out var end))
                list.Add((Key(start), Key(end)));
        }
        list.Sort((a, b) => a.Start.AsSpan().SequenceCompareTo(b.Start));
        _ranges = [.. list];
    }

    private static byte[] Key(IPAddress ip) =>
        (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? ip.MapToIPv6() : ip).GetAddressBytes();

    public bool Contains(IPAddress ip)
    {
        Span<byte> buffer = stackalloc byte[16];
        var mapped = ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? ip.MapToIPv6() : ip;
        mapped.TryWriteBytes(buffer, out _);
        int lo = 0, hi = _ranges.Length - 1, found = -1;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            if (_ranges[mid].Start.AsSpan().SequenceCompareTo(buffer) <= 0) { found = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        return found >= 0 && _ranges[found].End.AsSpan().SequenceCompareTo(buffer) >= 0;
    }
}

internal sealed class Firewall : IDisposable
{
    public const ushort QueueNumber = 42107;
    private const int NF_INET_LOCAL_IN = 1;
    private const int NF_INET_LOCAL_OUT = 3;
    private readonly ProcessScanner _scanner;
    private readonly object _gate = new();
    private volatile Policy _policy = new();
    private int _fd = -1;
    private Thread? _thread;
    private volatile bool _running;
    private string? _lastScript;
    private uint _sequence;
    private readonly Dictionary<(string, bool), Bucket> _buckets = [];
    private readonly PriorityQueue<Delayed, long> _delayed = new();
    private readonly object _sendGate = new();
    private Thread? _delayThread;
    private readonly string _self;
    private readonly bool _disabled;

    public string Status { get; private set; } = "Starting";
    public Action<string, PacketInfo, bool, string>? Blocked;
    public Action<ProcessInfo>? NewApp;

    private sealed class Bucket
    {
        public long Rate;
        public double Tokens;
        public long Updated;
    }

    private sealed record Delayed(uint Id, string App, bool Accepted, bool Inbound, PacketInfo Packet);
    private const ushort NLM_F_REQUEST = 1, NLM_F_ACK = 4;
    private long _lastVerdictError;

    public Firewall(ProcessScanner scanner, bool disabled = false)
    {
        _scanner = scanner;
        _disabled = disabled;
        _self = Environment.ProcessPath ?? "";
        if (disabled) Status = "Firewall disabled for this development run";
    }

    public static string BuildRules(Policy p)
    {
        var b = new StringBuilder();
        // Adding and deleting the table in one transaction replaces only NetMonitor's own table.
        b.AppendLine("add table inet netmonitor");
        b.AppendLine("delete table inet netmonitor");
        b.AppendLine("table inet netmonitor {");
        if (!p.Active)
        {
            // Hold the first packet of new connections long enough to identify the application,
            // so that very short connections are attributed too. Bypass leaves traffic flowing
            // whenever this queue is unavailable.
            b.AppendLine("  chain output {");
            b.AppendLine("    type filter hook output priority filter - 5; policy accept;");
            b.AppendLine("    oifname \"lo\" return");
            b.AppendLine($"    meta l4proto {{ tcp, udp }} ct state new queue num {QueueNumber} bypass");
            b.AppendLine("  }");
            b.AppendLine("}");
            return b.ToString();
        }

        foreach (var inbound in new[] { false, true })
        {
            var name = inbound ? "input" : "output";
            var iface = inbound ? "iifname" : "oifname";
            b.AppendLine($"  chain {name} {{");
            b.AppendLine($"    type filter hook {name} priority filter - 5; policy accept;");
            b.AppendLine($"    {iface} \"lo\" return");
            b.AppendLine("    udp sport 67 udp dport 68 return");
            b.AppendLine("    udp sport 68 udp dport 67 return");
            b.AppendLine("    udp sport 547 udp dport 546 return");
            b.AppendLine("    udp sport 546 udp dport 547 return");
            b.AppendLine("    icmpv6 type { nd-router-solicit, nd-router-advert, nd-neighbor-solicit, nd-neighbor-advert } return");
            // No bypass flag: if the decision process disappears, queued traffic is dropped.
            b.AppendLine($"    meta nfproto {{ ipv4, ipv6 }} counter queue num {QueueNumber}");
            b.AppendLine("  }");
        }
        b.AppendLine("}");
        return b.ToString();
    }

    public Policy CurrentPolicy => _policy;

    public void Change(Action<Policy> change)
    {
        lock (_gate)
        {
            var next = _policy.Copy();
            change(next);
            Apply(next);
        }
    }

    public void Apply(Policy policy, bool force = false)
    {
        lock (_gate)
        {
            var previous = _policy;
            _policy = policy;
            if (_disabled) return;
            if (!policy.Active)
            {
                StartMonitoring(policy, force);
                Status = policy.Enabled ? "Active — no restrictions" : "Off";
                return;
            }
            try
            {
                if (_thread is { IsAlive: false }) StopQueue();
                StartQueue();
                var script = BuildRules(policy);
                if (force || script != _lastScript)
                {
                    Native.Run("nft", ["-f", "-"], script);
                    _lastScript = script;
                }
                Status = !policy.Enabled ? "Off" : "Active (nftables)";
            }
            catch (Exception ex)
            {
                Status = "Firewall error: " + ex.Message;
                _policy = previous;
                if (!previous.Active && _lastScript is null)
                    StopQueue();
                throw;
            }
        }
    }

    private void StartMonitoring(Policy policy, bool force)
    {
        try
        {
            if (_thread is { IsAlive: false }) StopQueue();
            StartQueue();
            var script = BuildRules(policy);
            if (force || script != _lastScript)
            {
                Native.Run("nft", ["-f", "-"], script);
                _lastScript = script;
            }
        }
        catch (Exception ex)
        {
            Log.Warn("Connection attribution queue unavailable: " + ex.Message);
            // Remove any enforcement rules before closing the queue.
            try { RemoveTable(); }
            catch (Exception removeError)
            {
                Log.Warn("Could not remove firewall table: " + removeError.Message);
                return;
            }
            _lastScript = null;
            StopQueue();
        }
    }

    public void CheckIntegrity()
    {
        lock (_gate)
        {
            if (_disabled || _lastScript is null) return;
            try
            {
                if (_thread is null || !_thread.IsAlive)
                {
                    StopQueue();
                    StartQueue();
                }
                Native.Run("nft", ["list", "table", "inet", "netmonitor"]);
            }
            catch (Exception ex)
            {
                Log.Warn("Restoring firewall rules: " + ex.Message);
                try { Apply(_policy, force: true); }
                catch (Exception again) { Log.Error("Could not restore firewall", again); }
            }
        }
    }

    public static void RemoveTable()
    {
        Native.Run("nft", ["-f", "-"], "add table inet netmonitor\ndelete table inet netmonitor\n");
    }

    private void StartQueue()
    {
        if (_fd >= 0) return;
        var fd = Native.socket(Native.AF_NETLINK, Native.SOCK_RAW | Native.SOCK_CLOEXEC, 12); // NETLINK_NETFILTER
        if (fd < 0) throw new Win32Exception(Native.Err, "Could not open NFQUEUE socket");
        try
        {
            var addr = new byte[12]; // sockaddr_nl
            BitConverter.GetBytes((ushort)Native.AF_NETLINK).CopyTo(addr, 0);
            if (Native.bind(fd, addr, addr.Length) != 0) throw new Win32Exception(Native.Err);
            Native.SetTimeout(fd, 250);
            Native.SetInt(fd, Native.SO_RCVBUF, 4 * 1024 * 1024);

            var cmd = new byte[4];
            cmd[0] = 1; // NFQNL_CFG_CMD_BIND
            var parms = new byte[5];
            BinaryPrimitives.WriteUInt32BigEndian(parms, 128);
            parms[4] = 2; // NFQNL_COPY_PACKET
            var max = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(max, 4096);
            var flags = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(flags, 4); // NFQA_CFG_F_GSO
            var seq = ++_sequence;
            var message = Message(2, seq, NLM_F_REQUEST | NLM_F_ACK, [(1, cmd), (2, parms), (3, max), (4, flags), (5, flags)]);
            SendTo(fd, message);

            var buffer = new byte[65536];
            var deadline = Environment.TickCount64 + 3000;
            var acknowledged = false;
            while (Environment.TickCount64 < deadline)
            {
                var n = (int)Native.recv(fd, buffer, (nuint)buffer.Length, 0);
                if (n < 0)
                {
                    var e = Native.Err;
                    if (e is Native.EINTR or Native.EAGAIN) continue;
                    throw new Win32Exception(e);
                }
                for (var off = 0; off + 16 <= n;)
                {
                    var len = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(off));
                    if (len < 16 || off + len > n) break;
                    var type = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(off + 4));
                    var s = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(off + 8));
                    if (type == 2 && s == seq && len >= 20)
                    {
                        var error = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(off + 16));
                        if (error != 0) throw new Win32Exception(-error, "NFQUEUE configuration failed: " + new Win32Exception(-error).Message);
                        acknowledged = true;
                    }
                    off += Align(len);
                }
                if (acknowledged) break;
            }
            if (!acknowledged) throw new TimeoutException("NFQUEUE did not acknowledge its configuration.");

            _fd = fd;
            _running = true;
            _thread = new Thread(Loop) { IsBackground = true, Name = "NetMonitor firewall" };
            _thread.Start();
            _delayThread = new Thread(DelayLoop) { IsBackground = true, Name = "NetMonitor rate limits" };
            _delayThread.Start();
        }
        catch
        {
            Native.close(fd);
            _fd = -1;
            throw;
        }
    }

    private void StopQueue()
    {
        if (_fd < 0) return;
        _running = false;
        _thread?.Join(2000);
        _delayThread?.Join(2000);
        lock (_sendGate)
        {
            Native.close(_fd);
            _fd = -1;
            _delayed.Clear();
            _buckets.Clear();
        }
        _thread = null;
        _delayThread = null;
    }

    private void Loop()
    {
        var buffer = new byte[262144];
        while (_running)
        {
            try
            {
                var n = (int)Native.recv(_fd, buffer, (nuint)buffer.Length, 0);
                if (n < 0)
                {
                    var e = Native.Err;
                    if (e is Native.EINTR or Native.EAGAIN or Native.ENOBUFS) continue;
                    if (_running) Log.Warn("NFQUEUE receive failed: " + new Win32Exception(e).Message);
                    break;
                }
                for (var off = 0; off + 16 <= n;)
                {
                    var len = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(off));
                    if (len < 16 || off + len > n) break;
                    var type = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(off + 4));
                    if (type == ((3 << 8) | 0) && len >= 20)
                        Handle(buffer.AsSpan(off, len));
                    else if (type == 2 && len >= 20 && Environment.TickCount64 - _lastVerdictError > 10000)
                    {
                        var error = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(off + 16));
                        if (error is not (0 or -2)) // ENOENT: the packet is already gone
                        {
                            _lastVerdictError = Environment.TickCount64;
                            Log.Warn("NFQUEUE rejected a verdict: " + new Win32Exception(-error).Message);
                        }
                    }
                    off += Align(len);
                }
            }
            catch (Exception ex)
            {
                Log.Error("Firewall packet processing failed", ex);
                if (!_running) break;
            }
        }
    }

    private void Handle(ReadOnlySpan<byte> msg)
    {
        uint id = 0;
        var haveId = false;
        var hook = 0;
        ReadOnlySpan<byte> payload = default;
        var capLen = 0;
        for (var off = 20; off + 4 <= msg.Length;)
        {
            var len = BinaryPrimitives.ReadUInt16LittleEndian(msg[off..]);
            var type = BinaryPrimitives.ReadUInt16LittleEndian(msg[(off + 2)..]) & 0x3fff;
            if (len < 4 || off + len > msg.Length) break;
            var data = msg.Slice(off + 4, len - 4);
            if (type == 1 && data.Length >= 7)
            {
                id = BinaryPrimitives.ReadUInt32BigEndian(data);
                hook = data[6];
                haveId = true;
            }
            else if (type == 10) payload = data;
            else if (type == 13 && data.Length >= 4) capLen = (int)BinaryPrimitives.ReadUInt32BigEndian(data);
            off += Align(len);
        }
        if (!haveId) return;

        var accept = false;
        try
        {
            if (!Packets.TryParse(payload, Math.Max(capLen, payload.Length), out var packet))
            {
                // Unparseable packets are allowed only when no global restriction is active.
                var current = _policy;
                accept = !current.Active || (!current.BlockAll && !current.AskToConnect);
                Verdict(id, accept);
                return;
            }
            var inbound = hook == NF_INET_LOCAL_IN;
            if (!inbound && hook != NF_INET_LOCAL_OUT)
            {
                Verdict(id, !_policy.Active);
                return;
            }
            var remote = inbound ? packet.Source : packet.Destination;
            var lp = inbound ? packet.DestinationPort : packet.SourcePort;

            var policy = _policy;
            ProcessInfo? process = null;
            // Firewall direction follows the side that opened the connection, as on Windows.
            var accepted = inbound;
            if (packet.Protocol is 6 or 17 && lp != 0)
            {
                var flow = FlowOwners.Resolve(_scanner, packet, inbound);
                process = flow.Owner;
                accepted = flow.Accepted;
            }

            if (!policy.Active || (process is not null && process.Pid == Environment.ProcessId))
            {
                Verdict(id, true);
                return;
            }

            var decision = policy.Evaluate(process?.Key, accepted, remote);
            if (decision == Policy.Decision.Ask && process is not null)
                NewApp?.Invoke(process);

            if (decision != Policy.Decision.Allow)
            {
                Verdict(id, false);
                Blocked?.Invoke(process?.Key ?? "", packet, inbound, decision == Policy.Decision.Ask ? "Waiting for approval" : "Blocked");
                return;
            }

            if (process is not null && policy.RatesEnabled && policy.Rules.TryGetValue(process.Key, out var rule))
            {
                var rate = inbound ? rule.DownloadLimit : rule.UploadLimit;
                if (rate > 0 && (rule.ExpiresAt <= 0 || rule.ExpiresAt > NetUtil.Now))
                {
                    lock (_sendGate)
                    {
                        var key = (process.Key, inbound);
                        var now = Stopwatch.GetTimestamp();
                        var bytesPerSecond = rate / 8.0;
                        var capacity = Math.Max(65535, bytesPerSecond / 10);
                        if (!_buckets.TryGetValue(key, out var bucket) || bucket.Rate != rate)
                            _buckets[key] = bucket = new Bucket { Rate = rate, Tokens = Math.Min(capacity, 16384), Updated = now };

                        bucket.Tokens = Math.Min(capacity, bucket.Tokens + (now - bucket.Updated) / (double)Stopwatch.Frequency * bytesPerSecond);
                        bucket.Updated = now;
                        bucket.Tokens -= packet.Length;
                        if (bucket.Tokens >= 0)
                        {
                            VerdictLocked(id, true);
                        }
                        else
                        {
                            var wait = -bucket.Tokens / bytesPerSecond;
                            // Admit large coalesced packets so that low limits do not stall the transfer.
                            var limit = Math.Max(0.75, 2.0 * packet.Length / bytesPerSecond);
                            if (wait > limit || _delayed.Count >= 2048)
                            {
                                bucket.Tokens += packet.Length;
                                VerdictLocked(id, false);
                            }
                            else
                            {
                                var due = now + (long)(wait * Stopwatch.Frequency);
                                _delayed.Enqueue(new Delayed(id, process.Key, accepted, inbound, packet), due);
                            }
                        }
                    }
                    return;
                }
            }
            Verdict(id, true);
        }
        catch (Exception ex)
        {
            Log.Error("Firewall decision failed", ex);
            Verdict(id, !_policy.Active);
        }
    }

    private void DelayLoop()
    {
        while (_running)
        {
            try
            {
                lock (_sendGate)
                {
                    var now = Stopwatch.GetTimestamp();
                    while (_delayed.TryPeek(out var item, out var due) && due <= now)
                    {
                        _delayed.Dequeue();
                        var remote = item.Inbound ? item.Packet.Source : item.Packet.Destination;
                        var allow = _policy.Evaluate(item.App, item.Accepted, remote) == Policy.Decision.Allow;
                        VerdictLocked(item.Id, allow);
                    }
                }
                Thread.Sleep(5);
            }
            catch (Exception ex)
            {
                Log.Error("Rate limiter failed", ex);
            }
        }
    }

    private void Verdict(uint id, bool accept)
    {
        lock (_sendGate) VerdictLocked(id, accept);
    }

    private void VerdictLocked(uint id, bool accept)
    {
        if (_fd < 0) return;
        SendTo(_fd, VerdictMessage(id, accept));
    }

    internal static byte[] VerdictMessage(uint id, bool accept)
    {
        var v = new byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(v, accept ? 1u : 0u);
        BinaryPrimitives.WriteUInt32BigEndian(v.AsSpan(4), id);
        // The kernel silently ignores netfilter messages that are not marked as requests.
        return Message(1, 0, NLM_F_REQUEST, [(2, v)]);
    }

    private static int Align(int n) => (n + 3) & ~3;

    internal static byte[] Message(int subtype, uint seq, ushort flags, (ushort Type, byte[] Data)[] attrs)
    {
        var size = 20;
        foreach (var a in attrs) size += Align(4 + a.Data.Length);
        var b = new byte[size];
        BinaryPrimitives.WriteInt32LittleEndian(b, size);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(4), (ushort)((3 << 8) | subtype));
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(6), flags);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(8), seq);
        b[16] = 0; // AF_UNSPEC
        b[17] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(18), QueueNumber);
        var off = 20;
        foreach (var (type, data) in attrs)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(off), (ushort)(4 + data.Length));
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(off + 2), type);
            data.CopyTo(b, off + 4);
            off += Align(4 + data.Length);
        }
        return b;
    }

    private static void SendTo(int fd, byte[] data)
    {
        while (true)
        {
            var n = Native.send(fd, data, (nuint)data.Length, 0);
            if (n >= 0) return;
            var e = Native.Err;
            if (e == Native.EINTR) continue;
            if (e is Native.ENOBUFS or Native.EAGAIN) return;
            throw new Win32Exception(e);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (!_disabled)
            {
                try { RemoveTable(); }
                catch (Exception ex) { Log.Warn("Could not remove firewall table: " + ex.Message); }
            }
            StopQueue();
        }
    }
}
