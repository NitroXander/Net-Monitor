using NetMonitor.Core;
using NetMonitor.Service.Capture;

namespace NetMonitor.Service.Monitoring;

/// <summary>A connection being tracked; closed ones are handed back from <see cref="ConnectionTracker.Expire"/> for storage.</summary>
internal sealed class TrackedConnection
{
    public required AppIdentity App { get; init; }
    public required long AppId { get; init; }
    public required long HostId { get; init; }
    public required string Ip { get; init; }
    public ushort RemotePort { get; init; }
    public ushort LocalPort { get; init; }
    public byte Protocol { get; init; }
    public string? Flag { get; init; }
    public long First { get; init; }
    public long Last { get; set; }
    public long In { get; set; }
    public long Out { get; set; }
}

/// <summary>
/// Turns per-second flows into connections. TCP connections are told apart by local port; UDP is grouped per
/// remote port, because every UDP query (DNS especially) uses a fresh local port. Only touched from the tick thread,
/// except <see cref="Snapshot"/> which takes the lock.
/// </summary>
internal sealed class ConnectionTracker
{
    /// <summary>A connection with no traffic for this long is considered closed.</summary>
    public const int IdleSeconds = 120;
    public const string OwnDnsFlag = "Own DNS lookups";
    private const int MaxConnections = 5000;

    private readonly record struct Key(long AppId, ulong Hi, ulong Lo, ushort RemotePort, ushort LocalPort, byte Protocol);

    private static readonly HashSet<string> DohResolvers =
    [
        "1.1.1.1", "1.0.0.1", "1.1.1.2", "1.0.0.2", "1.1.1.3", "1.0.0.3",
        "8.8.8.8", "8.8.4.4", "9.9.9.9", "149.112.112.112", "9.9.9.11", "149.112.112.11",
        "208.67.222.222", "208.67.220.220", "94.140.14.14", "94.140.15.15", "45.90.28.0", "45.90.30.0",
        "185.228.168.168", "185.228.169.168", "76.76.2.0", "76.76.10.0", "194.242.2.2",
        "2606:4700:4700::1111", "2606:4700:4700::1001", "2001:4860:4860::8888", "2001:4860:4860::8844",
        "2620:fe::fe", "2620:fe::9", "2620:119:35::35", "2620:119:53::53", "2a10:50c0::ad1:ff", "2a07:a8c0::",
    ];

    private readonly Dictionary<Key, TrackedConnection> _connections = new();
    private readonly Lock _lock = new();

    /// <summary>Raised (on the tick thread) the first time an app is seen doing DNS outside Windows' DNS client.</summary>
    public event Action<TrackedConnection>? DnsBypass;

    public void Add(AppIdentity app, long appId, long hostId, FlowKey flow, Counter counter, long now)
    {
        var localPort = flow.Protocol == 6 ? flow.LocalPort : (ushort)0;
        var key = new Key(appId, flow.AddrHi, flow.AddrLo, flow.RemotePort, localPort, flow.Protocol);
        lock (_lock)
        {
            if (!_connections.TryGetValue(key, out var connection))
            {
                if (_connections.Count >= MaxConnections)
                    return;
                var ip = TrafficAggregator.ToAddress(flow.AddrHi, flow.AddrLo).ToString();
                connection = new TrackedConnection
                {
                    App = app, AppId = appId, HostId = hostId, Ip = ip,
                    RemotePort = flow.RemotePort, LocalPort = localPort, Protocol = flow.Protocol,
                    Flag = DnsFlag(app, ip, flow.RemotePort, flow.Protocol), First = now,
                };
                _connections[key] = connection;
                if (connection.Flag is not null)
                    DnsBypass?.Invoke(connection);
            }
            connection.Last = now;
            connection.In += counter.In;
            connection.Out += counter.Out;
        }
    }

    /// <summary>Removes and returns connections idle for <see cref="IdleSeconds"/>, or all of them when <paramref name="all"/>.</summary>
    public List<TrackedConnection> Expire(long now, bool all = false)
    {
        var closed = new List<TrackedConnection>();
        lock (_lock)
        {
            foreach (var (key, connection) in _connections)
            {
                if (all || now - connection.Last >= IdleSeconds)
                {
                    closed.Add(connection);
                    _connections.Remove(key);
                }
            }
        }
        return closed;
    }

    public List<TrackedConnection> Snapshot()
    {
        lock (_lock)
            return [.. _connections.Values];
    }

    /// <summary>
    /// DNS that does not go through Windows' DNS client: encrypted DNS to well-known resolvers, DNS over TLS,
    /// or plain DNS sent by an app itself. Those lookups never show up as domain names and skip hosts-file block lists.
    /// </summary>
    private static string? DnsFlag(AppIdentity app, string ip, ushort port, byte protocol)
    {
        if (port == 853 && protocol == 6)
            return "DNS over TLS";
        if (port == 443 && DohResolvers.Contains(ip))
            return "Encrypted DNS";
        if (port == 53 && app.Path is { } path && !IsWindowsDnsClient(path))
            return OwnDnsFlag;
        return null;
    }

    /// <summary>The DNS client service runs inside svchost; the service itself also resolves names.</summary>
    private static bool IsWindowsDnsClient(string path) =>
        Path.GetFileName(path).Equals("svchost.exe", StringComparison.OrdinalIgnoreCase) ||
        path.Equals(Environment.ProcessPath, StringComparison.OrdinalIgnoreCase) ||
        path.Equals("System", StringComparison.OrdinalIgnoreCase);

    public static string ProtocolName(byte protocol) => protocol == 6 ? "TCP" : "UDP";

    public static ConnectionInfo ToInfo(TrackedConnection c, bool active) => new()
    {
        AppKey = c.App.Key,
        AppName = c.App.Name,
        AppPath = c.App.Path,
        Ip = c.Ip,
        RemotePort = c.RemotePort,
        LocalPort = c.LocalPort,
        Protocol = ProtocolName(c.Protocol),
        In = c.In,
        Out = c.Out,
        First = c.First,
        Last = c.Last,
        Active = active,
        Flag = c.Flag,
    };
}
