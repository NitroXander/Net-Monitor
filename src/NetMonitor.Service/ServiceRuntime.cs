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
    private SystemWatcher? _watcher;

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
        _pipe = new PipeServer(HandleAsync);
    }

    public void Start(bool capture = true, bool servePipe = true)
    {
        Engine.Start(capture);
        if (servePipe)
            _pipe.Start();
        if (capture)
        {
            _watcher = new SystemWatcher(_store, _dataDirectory, () => Engine.Settings.AlertSystemChanges);
            _protection.Start();
        }
        _ = Task.Run(ReconcileBlockedApps);
        if (_geo.Available)
        {
            _ = Task.Run(BackfillCountries);
            if (_geo.NeedsRefresh)
                _geo.StartDownload();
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

    private async Task<Response> HandleAsync(Request request, CancellationToken cancel)
    {
        Engine.ReportIdle(request.IdleSeconds);
        switch (request.Op)
        {
            case Ops.Live:
                return new Response { Live = Engine.GetLive(request.Since) };
            case Ops.DataUsage:
                return new Response { DataUsage = Engine.DataUsage() };
            case Ops.Apps:
                return new Response { Apps = _store.Apps() };
            case Ops.Series:
                return new Response { Series = _store.Series(request.From, request.To, request.BucketSeconds, request.AppKey) };
            case Ops.AppUsage:
                return new Response { Usage = _store.AppUsage(request.From, request.To) };
            case Ops.HostUsage:
                return new Response { Usage = _store.HostUsage(request.From, request.To, request.AppKey) };
            case Ops.Alerts:
                return new Response { Alerts = _store.Alerts(request.Since) };
            case Ops.ClearAlerts:
                _store.ClearAlerts();
                return new Response();
            case Ops.SetBlocked:
                return await SetAppModeAsync(request.AppKey, request.Flag ? AppModes.Block : AppModes.Allow, cancel);
            case Ops.SetAppMode:
                return await SetAppModeAsync(request.AppKey, request.Mode, cancel);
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
                return new Response { Devices = await DeviceScanner.GetDevicesAsync(request.Flag, cancel) };
            case Ops.GetSettings:
                return new Response { Settings = Engine.Settings };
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
                settings.RetentionDays = Math.Clamp(settings.RetentionDays, 1, 3650);
                settings.DailyLimitMb = Math.Clamp(settings.DailyLimitMb, 0, 100_000_000);
                settings.MonthlyLimitMb = Math.Clamp(settings.MonthlyLimitMb, 0, 100_000_000);
                settings.BlockedDomains = [.. settings.BlockedDomains.Select(ProtectionManager.NormalizeDomain).OfType<string>().Distinct().Take(10_000)];
                settings.BlockedCountries = [.. settings.BlockedCountries.Select(c => c.Trim().ToUpperInvariant())
                    .Where(c => c.Length == 2 && c.All(char.IsAsciiLetterUpper)).Distinct()];
                var previous = Engine.Settings;
                _store.SaveSettings(settings);
                Engine.Settings = settings;
                _protection.OnSettingsChanged(previous, settings);
                return new Response { Settings = settings };
            default:
                return Response.Fail($"Unknown operation '{request.Op}'");
        }
    }

    private async Task<Response> SetAppModeAsync(string? appKey, int mode, CancellationToken cancel)
    {
        if (mode is < AppModes.Allow or > AppModes.Max)
            return Response.Fail("Unknown firewall mode.");
        if (appKey is null || _store.AppPath(appKey) is not { } path)
            return Response.Fail("This application cannot be blocked (no executable path).");
        if (_firewall.Enabled)
            await Task.Run(() => FirewallManager.SetMode(path, mode), cancel);
        _store.SetMode(appKey, mode);
        Log.Info($"Firewall mode {mode} for {path}");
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
        _watcher?.Dispose();
        _protection.Dispose();
        Engine.Dispose();
        _hosts.Dispose();
        _geo.Dispose();
        _store.Dispose();
        Log.Info("NetMonitor service stopped");
    }
}
