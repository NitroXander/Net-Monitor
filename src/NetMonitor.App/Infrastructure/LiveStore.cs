using System.Windows.Threading;
using NetMonitor.Core;

namespace NetMonitor.App.Infrastructure;

/// <summary>Client-side copy of the service's 5-minute live ring plus the known-app table. Polls only while the window is open.</summary>
public sealed class LiveStore
{
    public const int Capacity = 300;

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private long _lastSeq;
    private long _startedAt;
    private bool _busy;
    private int _users;

    public List<LiveSample> Samples { get; } = new(Capacity);
    public Dictionary<string, AppInfo> Apps { get; } = new();
    public long SessionIn { get; private set; }
    public long SessionOut { get; private set; }
    public bool Connected { get; private set; }
    public string? CaptureError { get; private set; }

    public event Action? Updated;

    public LiveStore() => _timer.Tick += async (_, _) => await PollAsync();

    /// <summary>Starts polling; every <see cref="Start"/> (main window, mini viewer) needs a matching <see cref="Stop"/>.</summary>
    public void Start()
    {
        if (_users++ > 0)
            return;
        _timer.Start();
        _ = PollAsync();
    }

    public void Stop()
    {
        if (_users == 0 || --_users > 0)
            return;
        _timer.Stop();
        Samples.Clear();
        Samples.TrimExcess();
        Apps.Clear();
        Apps.TrimExcess();
        _lastSeq = 0;
        _startedAt = 0;
    }

    public AppInfo? GetApp(string key) => Apps.GetValueOrDefault(key);

    public async Task RefreshAppsAsync()
    {
        var response = await App.Service.SendAsync(new Request { Op = Ops.Apps });
        if (response.Apps is null)
            return;
        Apps.Clear();
        foreach (var app in response.Apps)
            Apps[app.Key] = app;
    }

    private async Task PollAsync()
    {
        if (_busy)
            return;
        _busy = true;
        try
        {
            var response = await App.Service.SendAsync(new Request { Op = Ops.Live, Since = _lastSeq });
            Connected = response.Ok;
            if (response.Live is { } live)
            {
                if (live.StartedAt != _startedAt)
                {
                    var hadData = _startedAt != 0;
                    _startedAt = live.StartedAt;
                    Samples.Clear();
                    _lastSeq = 0;
                    if (hadData)
                        return;
                }

                CaptureError = live.CaptureError;
                SessionIn = live.SessionIn;
                SessionOut = live.SessionOut;

                var unknownApp = false;
                foreach (var sample in live.Samples)
                {
                    Samples.Add(sample);
                    _lastSeq = sample.Seq;
                    foreach (var app in sample.Apps)
                        unknownApp |= !Apps.ContainsKey(app.Key);
                }
                if (Samples.Count > Capacity)
                    Samples.RemoveRange(0, Samples.Count - Capacity);
                if (unknownApp)
                    await RefreshAppsAsync();
            }
            Updated?.Invoke();
        }
        finally
        {
            _busy = false;
        }
    }
}
