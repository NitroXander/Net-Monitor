using System.Net;
using NetMonitor.Core;
using NetMonitor.Service.Devices;
using NetMonitor.Service.Firewall;
using NetMonitor.Service.Geo;
using NetMonitor.Service.Ipc;
using NetMonitor.Service.Monitoring;
using NetMonitor.Service.Protection;
using NetMonitor.Service.Storage;

namespace NetMonitor.Service;

/// <summary>Owns every service component and dispatches IPC requests.</summary>
internal sealed class ServiceRuntime : IDisposable
{
    public static readonly string DataDirectory =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NetMonitor");

    private readonly UsageStore _store;
    private readonly HostResolver _hosts;
    private readonly GeoIpDatabase _geo;
    private readonly PipeServer _pipe;
    private readonly string _dataDirectory;
    private readonly ProtectionManager _protection;
    private readonly FirewallPolicy _firewall;
    private readonly AppFileChecker _files;
    private readonly VirusTotalClient _virusTotal;
    private readonly BlockedLog _blocked;
    private readonly PasswordLock _lock;
    private readonly RateLimiter _rates;
    private SystemWatcher? _watcher;
    private NetworkWatcher? _network;
    private Timer? _tempTimer;

    public MonitorEngine Engine { get; }

    public ServiceRuntime(string? dataDirectory = null, bool resolveHostNames = true)
    {
        dataDirectory ??= DataDirectory;
        Directory.CreateDirectory(dataDirectory);
        _dataDirectory = dataDirectory;
        _store = new UsageStore(Path.Combine(dataDirectory, "netmonitor.db"));
        _hosts = new HostResolver(_store) { Enabled = resolveHostNames };
        _geo = new GeoIpDatabase(dataDirectory);
        _geo.Updated += () => Task.Run(BackfillCountries);
        Engine = new MonitorEngine(_store, _hosts, _geo);
        _firewall = new FirewallPolicy(_store);
        Engine.FirewallEnabled = () => _firewall.Enabled;
        _protection = new ProtectionManager(dataDirectory, _geo, _store, () => Engine.Settings);
        _files = new AppFileChecker(_store, () => Engine.Settings);
        _virusTotal = new VirusTotalClient(_store, _files, () => Engine.Settings);
        _blocked = new BlockedLog(_store);
        _lock = new PasswordLock(_store);
        _rates = new RateLimiter(_store);
        Engine.AppSeen = _files.Enqueue;
        Engine.CurrentNetwork = () => _network?.Current;
        Engine.Incognito = _store.IncognitoAppIds();
        _pipe = new PipeServer(HandleAsync);
    }

    public void Start(bool capture = true, bool servePipe = true)
    {
        Engine.Start(capture);
        if (capture)
            _rates.Start(_firewall.Enabled);
        if (servePipe)
            _pipe.Start();
        if (capture)
        {
            _watcher = new SystemWatcher(_store, _dataDirectory, () => Engine.Settings.AlertSystemChanges, () => Engine.Settings.AlertNetworkChanges);
            _protection.Start();
            _network = new NetworkWatcher(_store, () => Engine.Settings);
            _network.Changed += network => _ = _firewall.OnNetworkChangedAsync(network);
            var logBlocked = Engine.Settings.LogBlocked;
            _ = Task.Run(() => _blocked.SetEnabled(logBlocked));
        }
        _tempTimer = new Timer(_ => RevertTemporaryModes(restart: false), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
        _ = Task.Run(ReconcileBlockedApps);
        if (_geo.Available)
        {
            _ = Task.Run(BackfillCountries);
            if (_geo.NeedsRefresh)
                _geo.StartDownload();
        }
        if (servePipe)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromMinutes(11));
                ServiceUpdater.Cleanup();
            });
        }
        Log.Info($"NetMonitor service started (data: {DataDirectory})");
    }

    /// <summary>Assigns countries to hosts recorded before the GeoIP database was available.</summary>
    private void BackfillCountries()
    {
        try
        {
            while (_geo.Available)
            {
                var batch = _store.HostsWithoutCountry(500);
                if (batch.Count == 0)
                    return;
                foreach (var (id, ip) in batch)
                    _store.SetHostCountry(id, IPAddress.TryParse(ip, out var address) ? _geo.Lookup(address) ?? "" : "");
            }
        }
        catch (Exception ex)
        {
            Log.Error("Country backfill failed", ex);
        }
    }

    /// <summary>Resets apps to "allow" when their firewall rules were removed outside NetMonitor.</summary>
    private void ReconcileBlockedApps()
    {
        try
        {
            RevertTemporaryModes(restart: true);
            _firewall.Reconcile();
            if (!_firewall.Enabled)
                return;
            foreach (var app in _store.Apps())
            {
                if (app.Mode != AppModes.Allow && (app.Path is null || !FirewallManager.HasRules(app.Path)))
                {
                    _store.SetMode(app.Key, AppModes.Allow);
                    Log.Info($"Firewall rule missing, marking as allowed: {app.Path ?? app.Name}");
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("Firewall reconciliation failed", ex);
        }
    }

    private int _reverting;

    /// <summary>Puts apps back to their permanent mode when a temporary one ends (or at start-up for "until restart").</summary>
    private void RevertTemporaryModes(bool restart)
    {
        if (Interlocked.Exchange(ref _reverting, 1) == 1)
            return;
        try
        {
            foreach (var (key, mode) in _store.ExpiredTemps(ByteFormat.UnixNow(), restart))
            {
                var result = SetAppModeAsync(key, mode, 0, CancellationToken.None).GetAwaiter().GetResult();
                if (!result.Ok)
                    _store.SetTemp(key, 0, 0);
                Log.Info($"Temporary firewall mode ended for {key}");
            }
        }
        catch (Exception ex)
        {
            Log.Error("Reverting temporary firewall modes failed", ex);
        }
        finally
        {
            Volatile.Write(ref _reverting, 0);
        }
    }

    /// <summary>Settings as sent to the UI: the VirusTotal key stays in the service.</summary>
    private ServiceSettings PublicSettings()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(Engine.Settings, ProtocolJson.Default.ServiceSettings);
        var copy = System.Text.Json.JsonSerializer.Deserialize(json, ProtocolJson.Default.ServiceSettings)!;
        copy.VirusTotalKeySet = !string.IsNullOrEmpty(copy.VirusTotalApiKey);
        copy.VirusTotalApiKey = null;
        copy.PasswordSet = _lock.IsSet;
        return copy;
    }

    private List<AppInfo> Apps()
    {
        var apps = _store.Apps();
        foreach (var app in apps)
        {
            (app.RateIn, app.RateOut) = _rates.Get(app.Key);
            if (_virusTotal.IsPending(app.Key))
                app.VtNote = "Checking with VirusTotal…";
        }
        return apps;
    }

    private List<UsageRow> HostUsage(long from, long to, string? appKey)
    {
        var rows = _store.HostUsage(from, to, appKey);
        foreach (var row in rows)
        {
            if (IPAddress.TryParse(row.Key, out var address))
                row.Country = _geo.Lookup(address);
        }
        return rows;
    }

    private List<BlockedInfo> Blocked(long from, long to)
    {
        var rows = _blocked.Query(from, to, 5000);
        foreach (var row in rows)
        {
            if (IPAddress.TryParse(row.RemoteIp, out var address))
                row.Country = _geo.Lookup(address);
        }
        return rows;
    }

    private async Task<List<DeviceInfo>> DevicesAsync(bool sweep, CancellationToken cancel)
    {
        var devices = await DeviceScanner.GetDevicesAsync(sweep, cancel);
        if (_network is { } network)
            _ = Task.Run(() => network.OnDevicesScanned(devices), CancellationToken.None);
        return devices;
    }

    private Response SaveSettings(ServiceSettings settings)
    {
        settings.RetentionDays = Math.Clamp(settings.RetentionDays, 1, 3650);
        settings.DailyLimitMb = Math.Clamp(settings.DailyLimitMb, 0, 100_000_000);
        settings.MonthlyLimitMb = Math.Clamp(settings.MonthlyLimitMb, 0, 100_000_000);
        settings.DataWarningPercent = settings.DataWarningPercent <= 0 ? 0 : Math.Clamp(settings.DataWarningPercent, 1, 99);
        settings.DataResetDay = Math.Clamp(settings.DataResetDay, 1, 28);
        settings.BlockedDomains = [.. settings.BlockedDomains.Select(ProtectionManager.NormalizeDomain).OfType<string>().Distinct().Take(10_000)];
        settings.BlockedCountries = [.. settings.BlockedCountries.Select(c => c.Trim().ToUpperInvariant())
            .Where(c => c.Length == 2 && c.All(char.IsAsciiLetterUpper)).Distinct()];
        var previous = Engine.Settings;
        settings.VirusTotalApiKey = settings.VirusTotalApiKey is null ? previous.VirusTotalApiKey
            : settings.VirusTotalApiKey.Trim() is { Length: > 0 } key ? key : null;
        settings.VirusTotalKeySet = false;
        settings.PasswordSet = false;
        _store.SaveSettings(settings);
        Engine.Settings = settings;
        if (previous.DailyLimitMb != settings.DailyLimitMb || previous.MonthlyLimitMb != settings.MonthlyLimitMb ||
            previous.DataWarningPercent != settings.DataWarningPercent || previous.DataResetDay != settings.DataResetDay ||
            previous.DataExcludeLan != settings.DataExcludeLan)
            Engine.RequestDataLimitCheck();
        _protection.OnSettingsChanged(previous, settings);
        if (settings.LogBlocked != previous.LogBlocked)
            _ = Task.Run(() => _blocked.SetEnabled(settings.LogBlocked));
        if (settings.VirusTotalApiKey != previous.VirusTotalApiKey || settings.VirusTotalAuto != previous.VirusTotalAuto)
            _ = Task.Run(_virusTotal.OnSettingsChanged);
        return new Response { Settings = PublicSettings() };
    }

    private async Task<Response> HandleAsync(Request request, CancellationToken cancel)
    {
        Engine.ReportIdle(request.IdleSeconds);
        if ((Ops.NeedsPassword(request.Op) || request.Op == Ops.CheckPassword) && !await _lock.CheckAsync(request.Password, cancel))
            return new Response { Ok = false, Locked = true, Error = "NetMonitor settings are locked with a password." };
        switch (request.Op)
        {
            case Ops.CheckPassword:
                return new Response();
            case Ops.ApplyUpdate:
                return await ServiceUpdater.ApplyAsync(request);
            case Ops.SetPassword:
                if (request.Text is { Length: > 0 and < 4 })
                    return Response.Fail("Use at least 4 characters.");
                _lock.Set(request.Text);
                return new Response { Settings = PublicSettings() };
            case Ops.Live:
                return new Response { Live = Engine.GetLive(request.Since) };
            case Ops.DataUsage:
                return new Response { DataUsage = Engine.DataUsage() };
            case Ops.Apps:
                return new Response { Apps = Apps() };
            case Ops.Series:
                return new Response { Series = _store.Series(request.From, request.To, request.BucketSeconds, request.AppKey) };
            case Ops.AppUsage:
                return new Response { Usage = _store.AppUsage(request.From, request.To) };
            case Ops.HostUsage:
                return new Response { Usage = HostUsage(request.From, request.To, request.AppKey) };
            case Ops.Alerts:
                return new Response { Alerts = _store.Alerts(request.Since) };
            case Ops.ClearAlerts:
                _store.ClearAlerts();
                return new Response();
            case Ops.SetBlocked:
                return await SetAppModeAsync(request.AppKey, request.Flag ? AppModes.Block : AppModes.Allow, 0, cancel);
            case Ops.SetAppMode:
                return await SetAppModeAsync(request.AppKey, request.Mode, request.Seconds, cancel);
            case Ops.SetRateLimit when request.AppKey is { } rateKey:
                return await SetRateLimitAsync(rateKey, request, cancel);
            case Ops.SetIncognito when request.AppKey is { } incognitoKey:
                _store.SetIncognito(incognitoKey, request.Flag);
                Engine.Incognito = _store.IncognitoAppIds();
                return new Response();
            case Ops.CheckVirusTotal when request.AppKey is { } vtKey:
                _virusTotal.Enqueue(vtKey, manual: true);
                return new Response();
            case Ops.Blocked:
                return new Response { Blocked = Blocked(request.From, request.To) };
            case Ops.NetworkUsage:
                var fromDay = DateTimeOffset.FromUnixTimeSeconds(request.From).ToLocalTime();
                return new Response { Usage = _store.NetworkUsage(new DateTimeOffset(fromDay.Date, fromDay.Offset).ToUnixTimeSeconds(), request.To) };
            case Ops.Connections:
                return new Response { Connections = Engine.GetConnections() };
            case Ops.ConnectionHistory:
                return new Response { Connections = _store.ConnectionHistory(request.From, request.To, request.Text, 5000) };
            case Ops.Protection:
                return new Response { Protection = _protection.Status };
            case Ops.TrafficTypes:
                return new Response { Usage = TrafficTypeUsage(request.From, request.To) };
            case Ops.Totals:
                return new Response { Totals = Totals(request.From, request.To) };
            case Ops.Firewall:
                return new Response { Firewall = _firewall.State(Engine.Settings.AskToConnect) };
            case Ops.SetFirewall when request.Firewall is { } change:
                return await SetFirewallAsync(change, cancel);
            case Ops.Devices:
                return new Response { Devices = await DevicesAsync(request.Flag, cancel) };
            case Ops.GetSettings:
                return new Response { Settings = PublicSettings() };
            case Ops.GeoStatus:
                return new Response { Geo = _geo.Status };
            case Ops.GeoDownload:
                _geo.StartDownload();
                return new Response { Geo = _geo.Status };
            case Ops.Map:
                return new Response { Geo = _geo.Status, Map = _store.MapUsage(request.From, request.To, request.AppKey) };
            case Ops.AppStarts:
                return new Response { Starts = _store.AppStarts(request.From, request.To, Math.Max(5, request.BucketSeconds / 60)) };
            case Ops.SetSettings when request.Settings is { } settings:
                return SaveSettings(settings);
            default:
                return Response.Fail($"Unknown operation '{request.Op}'");
        }
    }

    /// <param name="seconds">Temporary for this long (-1 = until restart), then back to the current permanent mode; 0 = permanent.</param>
    private async Task<Response> SetAppModeAsync(string? appKey, int mode, int seconds, CancellationToken cancel)
    {
        if (mode is < AppModes.Allow or > AppModes.Max)
            return Response.Fail("Unknown firewall mode.");
        if (appKey is null || _store.App(appKey) is not { Path: { } path } app)
            return Response.Fail("This application cannot be blocked (no executable path).");
        var revert = app.TempUntil != 0 ? _store.TempRevertMode(appKey) : app.Mode;
        if (_firewall.Enabled)
            await Task.Run(() => FirewallManager.SetMode(path, mode), cancel);
        _store.SetMode(appKey, mode);
        if (seconds != 0)
            _store.SetTemp(appKey, seconds > 0 ? ByteFormat.UnixNow() + seconds : -1, revert);
        else if (app.TempUntil != 0)
            _store.SetTemp(appKey, 0, 0);
        Log.Info($"Firewall mode {mode} for {path}" + (seconds != 0 ? $" (temporary, {seconds} s)" : ""));
        return new Response();
    }

    private async Task<Response> SetRateLimitAsync(string appKey, Request request, CancellationToken cancel)
    {
        if (request.RateBits < 0 || request.RateBits > RateFormat.Maximum)
            return Response.Fail("Enter a positive speed limit.");
        if (_store.App(appKey) is not { Path: { } path } app)
            return Response.Fail("This application cannot be limited (no executable path).");
        var before = _rates.Get(appKey);
        try
        {
            await Task.Run(() => _rates.Set(appKey, request.Flag, request.RateBits), cancel);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Error($"Could not set rate limit for {path}", ex);
            return Response.Fail(ex.Message);
        }
        if (request.LimitMode is { } mode && mode != app.Mode)
        {
            var result = await SetAppModeAsync(appKey, mode, 0, cancel);
            if (!result.Ok)
            {
                _rates.Set(appKey, request.Flag, request.Flag ? before.In : before.Out);
                return result;
            }
        }
        Log.Info($"Rate limit {(request.Flag ? "download" : "upload")} {request.RateBits} bps for {path}");
        return new Response();
    }

    private async Task<Response> SetFirewallAsync(FirewallChange change, CancellationToken cancel)
    {
        if (change.AskToConnect is { } ask && ask != Engine.Settings.AskToConnect)
        {
            Engine.Settings.AskToConnect = ask;
            _store.SaveSettings(Engine.Settings);
        }
        var error = await _firewall.ApplyAsync(change, cancel);
        _rates.SetEnabled(_firewall.Enabled);
        var state = _firewall.State(Engine.Settings.AskToConnect);
        return error is null ? new Response { Firewall = state } : new Response { Ok = false, Error = error, Firewall = state };
    }

    /// <summary>Traffic grouped by kind (HTTPS, DNS, QUIC…), from closed and still-open connections.</summary>
    private List<UsageRow> TrafficTypeUsage(long from, long to)
    {
        var totals = new Dictionary<string, (long In, long Out)>();
        foreach (var (protocol, port, bytesIn, bytesOut) in _store.ConnectionTraffic(from, to).Concat(Engine.OpenConnectionTraffic(from, to)))
        {
            var name = TrafficTypes.Name(Monitoring.ConnectionTracker.ProtocolName(protocol), port);
            var t = totals.GetValueOrDefault(name);
            totals[name] = (t.In + bytesIn, t.Out + bytesOut);
        }
        return [.. totals
            .Select(t => new UsageRow { Key = t.Key, Name = t.Key, In = t.Value.In, Out = t.Value.Out })
            .OrderByDescending(r => r.In + r.Out)];
    }

    private TrafficTotals Totals(long from, long to)
    {
        var totals = new TrafficTotals();
        foreach (var (ip, bytesIn, bytesOut) in _store.HostTotals(from, to))
        {
            totals.In += bytesIn;
            totals.Out += bytesOut;
            if (IPAddress.TryParse(ip, out var address) && GeoIpDatabase.IsLocal(address))
            {
                totals.LanIn += bytesIn;
                totals.LanOut += bytesOut;
            }
        }
        return totals;
    }

    public void Dispose()
    {
        _pipe.Dispose();
        _rates.Dispose();
        _tempTimer?.Dispose();
        _watcher?.Dispose();
        _network?.Dispose();
        _blocked.Dispose();
        _virusTotal.Dispose();
        _files.Dispose();
        _protection.Dispose();
        Engine.Dispose();
        _hosts.Dispose();
        _geo.Dispose();
        _store.Dispose();
        Log.Info("NetMonitor service stopped");
    }
}
