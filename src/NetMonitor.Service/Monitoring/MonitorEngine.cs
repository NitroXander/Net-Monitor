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

    private KernelNetworkTrace? _trace;
    private Dictionary<FlowKey, Counter> _spare = new(256);
    private Task? _loop;
    private long _seq;
    private long _pendingMinute;
    private int _ticksSinceFlush;
    private long _lastPrune;
    private long _sessionIn;
    private long _sessionOut;

    public TrafficAggregator Aggregator { get; } = new();
    public ServiceSettings Settings { get; set; }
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
    }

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
        }
        _loop = Task.Run(LoopAsync);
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

        long totalIn = 0, totalOut = 0;
        foreach (var (flow, counter) in flows)
        {
            var app = _resolver.Resolve(flow.Pid);
            var appId = EnsureApp(app, now);
            var hostId = EnsureHost(flow);

            ref var pending = ref CollectionsMarshal.GetValueRefOrAddDefault(_pending, (appId, hostId), out _);
            pending.In += counter.In;
            pending.Out += counter.Out;

            ref var traffic = ref CollectionsMarshal.GetValueRefOrAddDefault(_tickApps, app.Key, out var exists);
            if (!exists)
                traffic = new AppTraffic { Key = app.Key };
            traffic!.In += counter.In;
            traffic.Out += counter.Out;

            totalIn += counter.In;
            totalOut += counter.Out;
        }
        flows.Clear();
        _spare = flows;

        var sample = new LiveSample { Time = now, In = totalIn, Out = totalOut, Apps = [.. _tickApps.Values] };
        _tickApps.Clear();
        lock (_ringLock)
        {
            sample.Seq = ++_seq;
            _ring[sample.Seq % RingSize] = sample;
            _sessionIn += totalIn;
            _sessionOut += totalOut;
        }

        if (++_ticksSinceFlush >= FlushEverySeconds)
            Flush();

        if (now - _lastPrune > 3600)
        {
            _lastPrune = now;
            _store.Prune(now - Math.Max(1, Settings.RetentionDays) * 86400L);
        }
    }

    private void Flush()
    {
        _ticksSinceFlush = 0;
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

        if (app.Path is not null && Settings.AlertOnNewApp && now >= _learningUntil)
            _store.AddAlert("newApp", $"{app.Name} accessed the network for the first time", app.Path, app.Key);
        return id;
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
        }
        catch (Exception ex)
        {
            Log.Error("Final flush failed", ex);
        }
    }
}
