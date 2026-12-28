using NetMonitor.Core;
using NetMonitor.Linux;
using NetMonitor.Service.Storage;

namespace NetMonitor.Service.Firewall;

internal static class FirewallManager
{
    public static void SetBlocked(string programPath, bool blocked) =>
        SetMode(programPath, blocked ? AppModes.Block : AppModes.Allow);

    public static void SetMode(string programPath, int mode)
    {
        if (mode != AppModes.Allow && programPath == Environment.ProcessPath)
            throw new InvalidOperationException("The NetMonitor service cannot be restricted.");
        LinuxPlatform.Change(p =>
        {
            var enabled = LinuxPlatform.Store?.GetState("firewall.enabled") != "0";
            p.Enabled = enabled;
            LinuxPlatform.SetMode(p, programPath, mode);
        });
    }

    public static bool HasRules(string programPath)
    {
        var p = LinuxPlatform.Firewall?.CurrentPolicy;
        return p is not null && p.Rules.TryGetValue(programPath, out var r) &&
               (r.Inbound != NetMonitor.Shared.Modes.Allow || r.Outbound != NetMonitor.Shared.Modes.Allow);
    }

    public static void SetCountryRules(string country, IReadOnlyList<string> ranges)
    {
        var parsed = ranges.Count == 0 ? null : new CountryRanges(ranges);
        LinuxPlatform.Change(p =>
        {
            if (parsed is null) p.Countries.Remove(country);
            else p.Countries[country] = parsed;
        });
    }

    public static bool HasCountryRules(string country) =>
        LinuxPlatform.Firewall?.CurrentPolicy.Countries.ContainsKey(country) == true;

    public static void SetBlockAll(bool blocked) => LinuxPlatform.Change(p =>
    {
        p.Enabled = LinuxPlatform.Store?.GetState("firewall.enabled") != "0";
        p.BlockAll = blocked;
    });

    public static bool HasBlockAll() => LinuxPlatform.Firewall?.CurrentPolicy.BlockAll == true;
}

internal sealed class RateLimiter : IDisposable
{
    private readonly UsageStore _store;

    public RateLimiter(UsageStore store) => _store = store;

    public (long In, long Out) Get(string app)
    {
        long input = 0, output = 0;
        foreach (var (key, incoming, bits) in _store.RateLimits())
        {
            if (key != app) continue;
            if (incoming) input = bits; else output = bits;
        }
        return (input, output);
    }

    public void Start(bool enabled) => SetEnabled(enabled);

    public void SetEnabled(bool enabled) => LinuxPlatform.Change(p =>
    {
        p.Enabled = enabled;
        p.RatesEnabled = enabled;
    });

    public void Set(string app, bool incoming, long bits)
    {
        var path = _store.AppPath(app) ?? app;
        if (path == Environment.ProcessPath && bits > 0)
            throw new InvalidOperationException("The NetMonitor service cannot be restricted.");
        var before = Get(app);
        void Apply(long value) => LinuxPlatform.Change(p =>
        {
            var rule = LinuxPlatform.Rule(p, path);
            if (incoming) rule.DownloadLimit = value; else rule.UploadLimit = value;
        });
        Apply(bits);
        try { _store.SetRateLimit(app, incoming, bits); }
        catch
        {
            Apply(incoming ? before.In : before.Out);
            throw;
        }
    }

    public void Dispose() { }
}

internal sealed class BlockedLog : IDisposable
{
    private readonly UsageStore _store;
    private readonly object _gate = new();
    private readonly Dictionary<(string, bool, string, int, string), BlockedInfo> _pending = new();
    private readonly Timer _timer;
    private volatile bool _enabled;

    public BlockedLog(UsageStore store)
    {
        _store = store;
        LinuxPlatform.Blocked = this;
        _timer = new Timer(_ => Flush(), null, 2000, 2000);
    }

    public bool Running => _enabled;

    public void SetEnabled(bool enabled)
    {
        _enabled = enabled;
        if (!enabled) Flush();
    }

    public void Record(string app, PacketInfo packet, bool inbound)
    {
        if (!_enabled) return;
        var remote = (inbound ? packet.Source : packet.Destination).ToString();
        var port = inbound ? packet.SourcePort : packet.DestinationPort;
        var now = ByteFormat.UnixNow();
        lock (_gate)
        {
            var key = (app, inbound, remote, port, packet.ProtocolName);
            if (_pending.TryGetValue(key, out var existing) && now - existing.Time < 60)
            {
                existing.Count++;
                return;
            }
            if (_pending.Count >= 5000) return;
            if (existing is not null)
            {
                // Keep the earlier minute by writing it before replacing it.
                _store.AddBlocked([existing]);
            }
            _pending[key] = new BlockedInfo
            {
                Time = now,
                AppPath = app.Length == 0 ? null : app,
                Direction = inbound ? "In" : "Out",
                RemoteIp = remote,
                RemotePort = port,
                LocalPort = inbound ? packet.DestinationPort : packet.SourcePort,
                Protocol = packet.ProtocolName,
                Count = 1
            };
        }
    }

    private void Flush()
    {
        try
        {
            lock (_gate)
            {
                if (_pending.Count == 0) return;
                var incognito = new HashSet<string>(
                    _store.Apps().Where(a => a.Incognito).Select(a => a.Path ?? a.Key), StringComparer.Ordinal);
                var rows = _pending.Values.Where(r => r.AppPath is null || !incognito.Contains(r.AppPath)).ToList();
                _store.AddBlocked(rows);
                _pending.Clear();
            }
        }
        catch (Exception ex) { Log.Error("Could not save blocked connections", ex); }
    }

    public List<BlockedInfo> Query(long from, long to, int limit)
    {
        Flush();
        return _store.Blocked(from, to, limit);
    }

    public void Dispose()
    {
        _timer.Dispose();
        Flush();
        if (LinuxPlatform.Blocked == this) LinuxPlatform.Blocked = null;
    }
}
