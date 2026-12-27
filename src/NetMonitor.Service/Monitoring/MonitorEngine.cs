using System.Runtime.InteropServices;
using NetMonitor.Core;
using NetMonitor.Service.Capture;
using NetMonitor.Service.Geo;
using NetMonitor.Service.Storage;

namespace NetMonitor.Service.Monitoring;

/// <summary>
/// Drains the aggregator once per second, attributes flows to applications, keeps a 5-minute live ring
/// and rolls traffic up into per-minute rows in SQLite.
/// </summary>
internal sealed class MonitorEngine : IDisposable
{
    private const int RingSize = 300;
    private const int FlushEverySeconds = 15;
    private const long LearningPeriodSeconds = 120;

    private readonly UsageStore _store;
    private readonly HostResolver _hosts;
    private readonly GeoIpDatabase _geo;
    private readonly ProcessResolver _resolver = new();
    private readonly Dictionary<string, long> _appIds;
    private readonly Dictionary<string, long> _hostIdsByIp;
    private readonly Dictionary<(ulong, ulong), long> _hostIdsByAddress = new();
    private readonly Dictionary<(long AppId, long HostId), Counter> _pending = new();
    private readonly Dictionary<string, AppTraffic> _tickApps = new();
    private readonly LiveSample?[] _ring = new LiveSample?[RingSize];
    private readonly Lock _ringLock = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly long _learningUntil;
    private readonly ConnectionTracker _connections = new();
    private long _lastExpire;

    private KernelNetworkTrace? _trace;
    private DnsClientTrace? _dns;
    private Dictionary<FlowKey, Counter> _spare = new(256);

    // Idle upload detection: outbound bytes per app in the current one-minute window.
    private const int IdleSecondsForAlert = 300;
    private const long IdleUploadBytes = 20L * 1024 * 1024;
    private readonly Dictionary<string, (AppIdentity App, long Out)> _windowOut = new();
    private readonly Dictionary<string, long> _lastIdleAlert = new();
    private long _windowStart;
    private volatile int _idleSeconds = -1;
    private long _idleReportedAt;

    // Unusual traffic and data limits are checked periodically off the tick thread.
    private long _lastBaselineCheck;
    private long _lastLimitCheck;
    private int _checking;
    private Task? _loop;
    private long _seq;
    private long _pendingMinute;
    private int _ticksSinceFlush;
    private long _lastPrune;
    private long _sessionIn;
    private long _sessionOut;

    public TrafficAggregator Aggregator { get; } = new();
    public ServiceSettings Settings { get; set; }
    /// <summary>Ask to connect only blocks new apps while NetMonitor's firewall is switched on.</summary>
    public Func<bool> FirewallEnabled { get; set; } = () => true;
    /// <summary>Called (on the tick thread) the first time in a session an app with a file uses the network.</summary>
    public Action<string>? AppSeen { get; set; }
    /// <summary>The network the PC is on, so traffic totals can be kept per network.</summary>
    public Func<NetworkIdentity?>? CurrentNetwork { get; set; }
    private long _networkIn, _networkOut;
    /// <summary>Apps kept out of history: their traffic counts in the totals only.</summary>
    public HashSet<long> Incognito { get; set; } = [];
    private readonly HashSet<string> _seenThisSession = [];
    private long _seenResetAt;
    private readonly Dictionary<string, string> _remoteDesktopAlerts = new();
    public long StartedAt { get; } = ByteFormat.UnixNow();
    public string? CaptureError { get; private set; }

    public MonitorEngine(UsageStore store, HostResolver hosts, GeoIpDatabase geo)
    {
        _store = store;
        _hosts = hosts;
        _geo = geo;
        _appIds = store.LoadAppIds();
        _hostIdsByIp = store.LoadHostIds();
        Settings = store.LoadSettings();
        _learningUntil = store.IsNew ? StartedAt + LearningPeriodSeconds : 0;
        _connections.DnsBypass += OnDnsBypass;
    }

    /// <summary>
    /// Alerts once per app for encrypted DNS. Plain DNS sent by an app itself (Chromium and Electron apps do this)
    /// is only flagged in the connection list: such apps usually still honour the hosts file.
    /// </summary>
    private void OnDnsBypass(TrackedConnection connection)
    {
        if (!Settings.AlertDnsBypass || connection.Flag == ConnectionTracker.OwnDnsFlag || connection.App.Path is not { } path)
            return;
        var state = "doh." + connection.App.Key;
        if (_store.GetState(state) is not null)
            return;
        _store.SetState(state, DateTime.Now.ToString("yyyy-MM-dd"));
        _store.AddAlert(AlertKinds.DnsBypass, $"{connection.App.Name} uses encrypted DNS",
            $"It resolves names through {connection.Ip} ({connection.Flag}) instead of Windows, so domain block lists don't apply to it " +
            $"and its connections may show as IP addresses. Turn off secure DNS in the app to change this. {path}",
            connection.App.Key);
    }

    /// <summary>Open connections (traffic within the last <see cref="ConnectionTracker.IdleSeconds"/>) with domain and country.</summary>
    public List<ConnectionInfo> GetConnections()
    {
        var now = ByteFormat.UnixNow();
        var snapshot = _connections.Snapshot();
        var labels = _store.HostLabels(snapshot.Select(c => c.HostId));
        var result = new List<ConnectionInfo>(snapshot.Count);
        foreach (var c in snapshot)
        {
            var info = ConnectionTracker.ToInfo(c, now - c.Last <= 10);
            if (labels.TryGetValue(c.HostId, out var label))
            {
                info.Domain = _dns?.DomainOf(c.Ip) ?? label.Name;
                info.Country = label.Country;
            }
            else
            {
                info.Domain = _dns?.DomainOf(c.Ip);
            }
            result.Add(info);
        }
        return result;
    }

    /// <summary>Bytes per protocol and remote port of connections still open and active within [from, to].</summary>
    public List<(byte Protocol, int Port, long In, long Out)> OpenConnectionTraffic(long from, long to) =>
        [.. _connections.Snapshot().Where(c => c.Last >= from && c.First <= to).Select(c => (c.Protocol, (int)c.RemotePort, c.In, c.Out))];

    public void Start(bool capture = true)
    {
        if (capture)
        {
            try
            {
                _trace = new KernelNetworkTrace();
                _trace.Start(Aggregator);
                Log.Info("Kernel network capture started");
            }
            catch (Exception ex)
            {
                CaptureError = ex.Message;
                Log.Error("Network capture unavailable", ex);
            }

            try
            {
                _dns = new DnsClientTrace();
                _dns.Start();
                Log.Info("DNS client trace started");
            }
            catch (Exception ex)
            {
                _dns = null;
                Log.Error("DNS names unavailable", ex);
            }
        }
        _loop = Task.Run(LoopAsync);
    }

    /// <summary>Called when the UI reports how long the user has been away from mouse and keyboard.</summary>
    public void ReportIdle(int seconds)
    {
        if (seconds < 0)
            return;
        _idleSeconds = seconds;
        Interlocked.Exchange(ref _idleReportedAt, ByteFormat.UnixNow());
    }

    private readonly Lock _planLock = new();
    private readonly Lock _limitLock = new();
    private long _planBytes, _planLan;
    private string? _planDay;
    private volatile bool _limitCheckRequested;

    private static string DayKey(DateTime day) => day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private static DateTime CycleStart(DateTime today, int resetDay)
    {
        resetDay = Math.Clamp(resetDay, 1, 28);
        var start = new DateTime(today.Year, today.Month, resetDay);
        return today.Date >= start ? start : start.AddMonths(-1);
    }

    /// <summary>Traffic so far today and this billing month, local time, including traffic not yet written to disk.</summary>
    public DataUsageInfo DataUsage() => DataUsage(Settings, out _, out _);

    private DataUsageInfo DataUsage(ServiceSettings settings, out string dayKey, out string cycleKey)
    {
        var today = DateTime.Now.Date;
        var cycle = CycleStart(today, settings.DataResetDay);
        dayKey = DayKey(today);
        cycleKey = DayKey(cycle);
        lock (_planLock)
        {
            var day = _store.PlanUsage(dayKey, dayKey, settings.DataExcludeLan);
            var month = _store.PlanUsage(cycleKey, dayKey, settings.DataExcludeLan);
            var pending = settings.DataExcludeLan ? _planBytes - _planLan : _planBytes;
            if (_planDay == dayKey)
                day += pending;
            if (_planDay is not null && string.CompareOrdinal(_planDay, cycleKey) >= 0 && string.CompareOrdinal(_planDay, dayKey) <= 0)
                month += pending;
            var nextDay = today.AddDays(1);
            var nextCycle = cycle.AddMonths(1);
            return new DataUsageInfo
            {
                Today = day,
                Month = month,
                DayResets = new DateTimeOffset(nextDay, TimeZoneInfo.Local.GetUtcOffset(nextDay)).ToUnixTimeSeconds(),
                MonthResets = new DateTimeOffset(nextCycle, TimeZoneInfo.Local.GetUtcOffset(nextCycle)).ToUnixTimeSeconds(),
            };
        }
    }

    /// <summary>Checks the data limits now, after the user changed them.</summary>
    public void RequestDataLimitCheck() => _limitCheckRequested = true;

    private static (long DayStart, long MonthStart) PeriodStarts()
    {
        var local = DateTime.Now;
        var day = new DateTimeOffset(local.Date, TimeZoneInfo.Local.GetUtcOffset(local.Date)).ToUnixTimeSeconds();
        var first = new DateTime(local.Year, local.Month, 1);
        var month = new DateTimeOffset(first, TimeZoneInfo.Local.GetUtcOffset(first)).ToUnixTimeSeconds();
        return (day, month);
    }

    private async Task LoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(_cts.Token))
            {
                try
                {
                    Tick();
                }
                catch (Exception ex)
                {
                    Log.Error("Monitor tick failed", ex);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void Tick()
    {
        var flows = Aggregator.Swap(_spare);
        var now = ByteFormat.UnixNow();
        var minute = now / 60;

        if (_pendingMinute != 0 && minute != _pendingMinute)
            Flush();
        _pendingMinute = minute;

        // Files are checked again every six hours, so an app replaced while running is noticed too.
        if (now - _seenResetAt >= 6 * 3600)
        {
            _seenResetAt = now;
            _seenThisSession.Clear();
        }

        long totalIn = 0, totalOut = 0, totalLan = 0;
        var incognito = Incognito;
        foreach (var (flow, counter) in flows)
        {
            var app = _resolver.Resolve(flow.Pid);
            var appId = EnsureApp(app, now);
            var hostId = EnsureHost(flow);
            totalIn += counter.In;
            totalOut += counter.Out;
            if (IsLocalFlow(flow))
                totalLan += counter.In + counter.Out;
            if (app.Path is not null && _seenThisSession.Add(app.Key))
                AppSeen?.Invoke(app.Key);
            if (flow.LocalPort == 3389)
                OnRemoteDesktop(flow, now);
            if (incognito.Contains(appId))
                continue;

            ref var pending = ref CollectionsMarshal.GetValueRefOrAddDefault(_pending, (appId, hostId), out _);
            pending.In += counter.In;
            pending.Out += counter.Out;
            _connections.Add(app, appId, hostId, flow, counter, now);

            ref var traffic = ref CollectionsMarshal.GetValueRefOrAddDefault(_tickApps, app.Key, out var exists);
            if (!exists)
                traffic = new AppTraffic { Key = app.Key };
            traffic!.In += counter.In;
            traffic.Out += counter.Out;

            if (counter.Out > 0)
            {
                ref var window = ref CollectionsMarshal.GetValueRefOrAddDefault(_windowOut, app.Key, out _);
                window = (app, window.Out + counter.Out);
            }
        }
        flows.Clear();
        _spare = flows;

        if (totalIn + totalOut > 0)
        {
            lock (_planLock)
            {
                var day = DayKey(DateTimeOffset.FromUnixTimeSeconds(minute * 60).ToLocalTime().DateTime);
                if (_planDay is not null && _planDay != day)
                    FlushPlan();
                _planDay = day;
                _planBytes += totalIn + totalOut;
                _planLan += totalLan;
            }
        }

        var sample = new LiveSample { Time = now, In = totalIn, Out = totalOut, Apps = [.. _tickApps.Values] };
        _tickApps.Clear();
        lock (_ringLock)
        {
            sample.Seq = ++_seq;
            _ring[sample.Seq % RingSize] = sample;
            _sessionIn += totalIn;
            _sessionOut += totalOut;
        }
        _networkIn += totalIn;
        _networkOut += totalOut;

        if (++_ticksSinceFlush >= FlushEverySeconds)
            Flush();

        // Data limits are checked on their own, so a failure in other housekeeping can't suppress the notification.
        try
        {
            if (_limitCheckRequested || now - _lastLimitCheck >= 5 || now < _lastLimitCheck)
            {
                _limitCheckRequested = false;
                _lastLimitCheck = now;
                CheckDataLimits();
            }
        }
        catch (Exception ex)
        {
            Log.Error("Data limit check failed", ex);
        }

        if (now - _lastPrune > 3600)
        {
            _lastPrune = now;
            _store.Prune(now - Math.Max(1, Settings.RetentionDays) * 86400L);
            _store.PrunePlanUsage(DayKey(DateTime.Now.AddDays(-70)));
        }

        if (now - _lastExpire >= 10)
        {
            _lastExpire = now;
            _store.WriteConnections(_connections.Expire(now));
        }

        ApplyDnsUpdates();
        CheckIdleUpload(now);
        if (now - _lastBaselineCheck >= 300)
            StartPeriodicChecks(now);
    }

    private void ApplyDnsUpdates()
    {
        if (_dns is null)
            return;
        for (var i = 0; i < 500 && _dns.Updates.TryDequeue(out var update); i++)
        {
            if (_hostIdsByIp.TryGetValue(update.Ip, out var hostId))
                _store.SetHostDomain(hostId, update.Domain);
        }
    }

    /// <summary>Traffic on local port 3389 means someone is connected to this PC with Remote Desktop.</summary>
    private void OnRemoteDesktop(FlowKey flow, long now)
    {
        if (!Settings.AlertNetworkChanges)
            return;
        var address = TrafficAggregator.ToAddress(flow.AddrHi, flow.AddrLo);
        var ip = address.ToString();
        var day = DateTime.Now.ToString("yyyy-MM-dd");
        if (_remoteDesktopAlerts.GetValueOrDefault(ip) == day)
            return;
        _remoteDesktopAlerts[ip] = day;
        var country = _geo.Lookup(address);
        var from = country is null or GeoIpDatabase.LocalNetwork ? ip : $"{ip} ({country})";
        _store.AddAlert(AlertKinds.Network, $"Remote Desktop connection from {from}",
            "Someone is connected to this PC with Remote Desktop. If it isn't you or someone you trust, disconnect the network and " +
            "turn off Remote Desktop in Windows Settings > System > Remote Desktop.", null);
    }

    private void CheckIdleUpload(long now)
    {
        if (_windowStart == 0)
            _windowStart = now;
        if (now - _windowStart < 60)
            return;
        _windowStart = now;

        var idle = now - Interlocked.Read(ref _idleReportedAt) <= 15 && _idleSeconds >= IdleSecondsForAlert;
        if (idle && Settings.AlertIdleUpload)
        {
            foreach (var (key, (app, bytes)) in _windowOut)
            {
                if (bytes < IdleUploadBytes || app.Path is null)
                    continue;
                if (_lastIdleAlert.TryGetValue(key, out var last) && now - last < 1800)
                    continue;
                _lastIdleAlert[key] = now;
                _store.AddAlert(AlertKinds.IdleUpload, $"{app.Name} uploaded {ByteFormat.Size(bytes)} while you were away",
                    $"In the last minute, after {_idleSeconds / 60} minutes without mouse or keyboard input. {app.Path}", key);
            }
        }
        _windowOut.Clear();
    }

    private void StartPeriodicChecks(long now)
    {
        if (Interlocked.Exchange(ref _checking, 1) == 1)
            return;
        var baselines = now - _lastBaselineCheck >= 300;
        if (baselines)
            _lastBaselineCheck = now;
        _ = Task.Run(() =>
        {
            try
            {
                if (baselines && Settings.AlertUnusualTraffic)
                    CheckUnusualTraffic(now);
            }
            catch (Exception ex)
            {
                Log.Error("Periodic checks failed", ex);
            }
            finally
            {
                Volatile.Write(ref _checking, 0);
            }
        });
    }

    private void CheckDataLimits()
    {
        lock (_limitLock)
        {
            var settings = Settings;
            if (settings.DailyLimitMb <= 0 && settings.MonthlyLimitMb <= 0)
                return;
            var usage = DataUsage(settings, out var day, out var cycle);
            Check("day", day, "today's", usage.Today, settings.DailyLimitMb);
            Check("month", cycle, "this month's", usage.Month, settings.MonthlyLimitMb);

            void Check(string kind, string period, string label, long used, long limitMb)
            {
                if (limitMb <= 0)
                    return;
                var limit = limitMb * 1024 * 1024;
                var warning = settings.DataWarningPercent;
                var level = used >= limit ? 100 : warning is > 0 and < 100 && used >= limit * warning / 100 ? warning : 0;
                if (level == 0)
                    return;

                // State: period:level:limit:warning. Older versions stored only period:level.
                var previous = _store.GetState("limit." + kind);
                if (previous is not null)
                {
                    var parts = previous.Split(':');
                    var samePeriod = parts.Length >= 2 && (parts[0] == period ||
                        (kind == "month" && parts.Length == 2 && settings.DataResetDay == 1 && parts[0] == DateTime.Now.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture)));
                    var sameLimit = parts.Length < 3 || parts[2] == limitMb.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    if (samePeriod && sameLimit && int.TryParse(parts[1], out var reached))
                    {
                        var sameWarning = parts.Length < 4 || parts[3] == warning.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        if (reached >= 100 || (level < 100 && sameWarning && reached >= level))
                            return;
                    }
                }

                var title = level == 100
                    ? $"You have reached {label} data limit ({ByteFormat.Size(limit)})"
                    : $"You have used {level}% of {label} data limit";
                _store.AddAlert(AlertKinds.DataLimit, title, $"{ByteFormat.Size(used)} of {ByteFormat.Size(limit)} used.", null);
                _store.SetState("limit." + kind, string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"{period}:{level}:{limitMb}:{warning}"));
                Log.Info($"Data limit alert: {kind}, {level}%");
            }
        }
    }

    private void CheckUnusualTraffic(long now)
    {
        const long minimumBytes = 200L * 1024 * 1024;
        const double factor = 5;
        var day = DateTime.Now.ToString("yyyy-MM-dd");
        foreach (var (key, name, path, lastHour, average) in _store.AppBaselines(now / 60, 14))
        {
            if (lastHour < minimumBytes || (average > 0 ? lastHour < average * factor : lastHour < minimumBytes * 2.5))
                continue;
            if (_store.GetState("unusual." + key) == day)
                continue;
            _store.SetState("unusual." + key, day);
            var usual = average > 0 ? $"It usually uses about {ByteFormat.Size((long)average)} in an active hour." : "It rarely uses the network.";
            _store.AddAlert(AlertKinds.Unusual, $"{name} used {ByteFormat.Size(lastHour)} in the last hour", $"{usual} {path}", key);
        }
    }

    private readonly Dictionary<(ulong, ulong), bool> _localAddresses = new();

    private bool IsLocalFlow(FlowKey flow)
    {
        if (_localAddresses.TryGetValue(flow.Address, out var local))
            return local;
        if (_localAddresses.Count > 100_000)
            _localAddresses.Clear();
        local = GeoIpDatabase.IsLocal(TrafficAggregator.ToAddress(flow.AddrHi, flow.AddrLo));
        _localAddresses[flow.Address] = local;
        return local;
    }

    /// <summary>Caller holds <see cref="_planLock"/>.</summary>
    private void FlushPlan()
    {
        if (_planDay is null || _planBytes == 0)
            return;
        _store.AddPlanUsage(_planDay, _planBytes, _planLan);
        _planBytes = 0;
        _planLan = 0;
    }

    private void Flush()
    {
        _ticksSinceFlush = 0;
        lock (_planLock)
            FlushPlan();
        if (_networkIn + _networkOut > 0 && CurrentNetwork?.Invoke() is { } network)
        {
            _store.AddNetworkUsage(network.Id, network.Name, PeriodStarts().DayStart, _networkIn, _networkOut);
            _networkIn = _networkOut = 0;
        }
        if (_pending.Count == 0)
            return;
        _store.WriteUsage(_pendingMinute, _pending);
        _pending.Clear();
    }

    private long EnsureApp(AppIdentity app, long now)
    {
        if (_appIds.TryGetValue(app.Key, out var id))
            return id;

        id = _store.InsertApp(app, now);
        _appIds[app.Key] = id;

        if (app.Path is null || now < _learningUntil)
            return id;
        if (Settings.AskToConnect && FirewallEnabled() && !IsSystemPath(app.Path))
        {
            var path = app.Path;
            _store.SetBlocked(app.Key, true);
            _store.AddAlert(AlertKinds.AskToConnect, $"{app.Name} wants to use the network",
                $"It was blocked until you allow it. {path}", app.Key);
            _ = Task.Run(() =>
            {
                try
                {
                    Firewall.FirewallManager.SetBlocked(path, true);
                    Log.Info($"Lockdown: blocked new app {path}");
                }
                catch (Exception ex)
                {
                    Log.Error($"Lockdown could not block {path}", ex);
                    _store.SetBlocked(app.Key, false);
                }
            });
        }
        else if (Settings.AlertOnNewApp)
        {
            _store.AddAlert(AlertKinds.NewApp, $"{app.Name} accessed the network for the first time", app.Path, app.Key);
        }
        return id;
    }

    /// <summary>Windows components are never auto-blocked: blocking a new system binary could break updates or networking.</summary>
    private static bool IsSystemPath(string path)
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return path.StartsWith(windows + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
               path.Equals(Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);
    }

    private long EnsureHost(FlowKey flow)
    {
        if (_hostIdsByAddress.TryGetValue(flow.Address, out var id))
            return id;

        var address = TrafficAggregator.ToAddress(flow.AddrHi, flow.AddrLo);
        var ip = address.ToString();
        if (!_hostIdsByIp.TryGetValue(ip, out id))
        {
            id = _store.InsertHost(ip);
            _hostIdsByIp[ip] = id;
            _hosts.Enqueue(id, ip);
            if (_geo.Lookup(address) is { } country)
                _store.SetHostCountry(id, country);
            if (_dns?.DomainOf(ip) is { } domain)
                _store.SetHostDomain(id, domain);
        }
        if (_hostIdsByAddress.Count > 100_000)
            _hostIdsByAddress.Clear();
        _hostIdsByAddress[flow.Address] = id;
        return id;
    }

    public LiveData GetLive(long sinceSeq)
    {
        var data = new LiveData { StartedAt = StartedAt, CaptureError = CaptureError };
        lock (_ringLock)
        {
            data.SessionIn = _sessionIn;
            data.SessionOut = _sessionOut;
            var first = Math.Max(sinceSeq + 1, _seq - RingSize + 1);
            for (var seq = Math.Max(1, first); seq <= _seq; seq++)
            {
                if (_ring[seq % RingSize] is { } sample)
                    data.Samples.Add(sample);
            }
        }
        return data;
    }

    public void Dispose()
    {
        _trace?.Dispose();
        _dns?.Dispose();
        _cts.Cancel();
        try
        {
            _loop?.Wait(TimeSpan.FromSeconds(3));
        }
        catch (AggregateException)
        {
        }
        try
        {
            Flush();
            _store.WriteConnections(_connections.Expire(ByteFormat.UnixNow(), all: true));
        }
        catch (Exception ex)
        {
            Log.Error("Final flush failed", ex);
        }
    }
}
