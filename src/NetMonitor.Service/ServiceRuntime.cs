using System.Net;
using NetMonitor.Core;
using NetMonitor.Service.Devices;
using NetMonitor.Service.Firewall;
using NetMonitor.Service.Geo;
using NetMonitor.Service.Ipc;
using NetMonitor.Service.Monitoring;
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
        _pipe = new PipeServer(HandleAsync);
    }

    public void Start(bool capture = true, bool servePipe = true)
    {
        Engine.Start(capture);
        if (servePipe)
            _pipe.Start();
        if (capture)
            _watcher = new SystemWatcher(_store, _dataDirectory, () => Engine.Settings.AlertSystemChanges);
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

    /// <summary>Clears "blocked" flags whose firewall rules were removed outside NetMonitor.</summary>
    private void ReconcileBlockedApps()
    {
        try
        {
            foreach (var app in _store.Apps())
            {
                if (app.Blocked && (app.Path is null || !FirewallManager.IsBlocked(app.Path)))
                {
                    _store.SetBlocked(app.Key, false);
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
                if (request.AppKey is null || _store.AppPath(request.AppKey) is not { } path)
                    return Response.Fail("This application cannot be blocked (no executable path).");
                await Task.Run(() => FirewallManager.SetBlocked(path, request.Flag), cancel);
                _store.SetBlocked(request.AppKey, request.Flag);
                Log.Info($"{(request.Flag ? "Blocked" : "Unblocked")} {path}");
                return new Response();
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
                _store.SaveSettings(settings);
                Engine.Settings = settings;
                return new Response { Settings = settings };
            default:
                return Response.Fail($"Unknown operation '{request.Op}'");
        }
    }

    public void Dispose()
    {
        _pipe.Dispose();
        _watcher?.Dispose();
        Engine.Dispose();
        _hosts.Dispose();
        _geo.Dispose();
        _store.Dispose();
        Log.Info("NetMonitor service stopped");
    }
}
