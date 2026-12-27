using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Navigation;
using System.Windows.Threading;
using NetMonitor.App.Controls;
using NetMonitor.App.Infrastructure;
using NetMonitor.Core;

namespace NetMonitor.App.Views;

/// <summary>
/// Traffic Monitor: graph, usage columns, map and connections for one time window, with a Filter (apps) panel,
/// a time range menu, download/upload totals with WAN/LAN split, and a timeline to look back in time.
/// </summary>
public partial class GraphView : UserControl, IPage
{
    private enum Mode { Graph, Usage, Map, Connections }
    private enum RangeKind { Minutes5, Hours3, Hours24, Days7, Days30, Today, ThisWeek, ThisMonth, Custom }

    private static readonly (RangeKind Kind, string Label)[] RangeLabels =
    [
        (RangeKind.Minutes5, "5 Minutes"), (RangeKind.Hours3, "3 Hours"), (RangeKind.Hours24, "24 Hours"),
        (RangeKind.Days7, "Last 7 Days"), (RangeKind.Days30, "Last 30 Days"),
        (RangeKind.Today, "Day"), (RangeKind.ThisWeek, "Week"), (RangeKind.ThisMonth, "Month"),
    ];

    /// <summary>An app counts as "starting" when it had no traffic for this many seconds before.</summary>
    private const int LiveQuietSeconds = 30;
    /// <summary>The timeline shows this many windows of the selected length.</summary>
    private const int TimelineWindows = 12;
    private const string HostGlyph = "\uE774";
    private const string TypeGlyph = "\uE968";

    private readonly ObservableCollection<UsageRowVm> _filterApps = new();
    private readonly ObservableCollection<UsageRowVm> _usageApps = new();
    private readonly ObservableCollection<UsageRowVm> _usageHosts = new();
    private readonly ObservableCollection<UsageRowVm> _usageTypes = new();
    private readonly ObservableCollection<UsageRowVm> _usageCountries = new();
    private readonly ObservableCollection<UsageRowVm> _countries = new();
    private readonly ObservableCollection<UsageRowVm> _countryApps = new();
    private readonly DispatcherTimer _historyTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private List<UsageRow> _filterRows = [];
    private RangeKind _range = RangeKind.Minutes5;
    /// <summary>How far the window is moved back on the timeline: seconds for rolling ranges, whole periods for Day/Week/Month.</summary>
    private long _back;
    /// <summary>A window stretched on the timeline; replaces the selected range until another range is picked.</summary>
    private (long From, long To)? _custom;
    private DateRangeDialog.Selection? _dateSelection;
    private Mode _mode = Mode.Graph;
    private string? _filterKey;
    private string? _usageAppKey;
    private string? _selectedCountry;
    private List<MapRow> _mapRows = [];
    private bool _geoDownloading;
    private bool _syncing;
    private bool _active;
    private int _tick;
    private int _version;

    public GraphView()
    {
        InitializeComponent();
        AppsList.ItemsSource = _filterApps;
        UsageApps.ItemsSource = _usageApps;
        UsageHosts.ItemsSource = _usageHosts;
        UsageTypes.ItemsSource = _usageTypes;
        UsageCountries.ItemsSource = _usageCountries;
        CountriesList.ItemsSource = _countries;
        CountryAppsList.ItemsSource = _countryApps;
        Map.CountryClicked += code =>
        {
            SelectCountry(code);
            if (code is not null && _countriesCollapsed)
                SetCountriesCollapsed(false);
        };
        Map.ZoomHintChanged += hint => MapZoomHint.Text = hint;
        try
        {
            SetCountriesCollapsed(Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\NetMonitor") is { } key && ReadCollapsed(key));
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException)
        {
        }

        static bool ReadCollapsed(Microsoft.Win32.RegistryKey key)
        {
            using (key)
                return key.GetValue("MapCountriesCollapsed") is int value && value == 1;
        }
        Timeline.WindowMoved += Timeline_WindowMoved;
        Timeline.WindowResized += Timeline_WindowResized;
        Timeline.WindowReset += () =>
        {
            _custom = null;
            _back = 0;
            _ = RefreshAsync();
        };
        Timeline.WindowReleased += () => _ = RefreshAsync();
        _historyTimer.Tick += async (_, _) =>
        {
            if ((_back == 0 && _custom is null && !IsLive) ||
                (_range == RangeKind.Custom && _custom is null && _dateSelection is { } dates && dates.End > DateTime.Now.AddMinutes(-1)))
                await RefreshAsync();
            await RefreshTimelineAsync();
        };
    }

    public void Activate()
    {
        _active = true;
        App.Live.Updated += OnLiveUpdated;
        _historyTimer.Start();
        if (_mode == Mode.Connections)
            Connections.Activate();
        _ = RefreshAsync();
        _ = RefreshTimelineAsync();
    }

    public void Deactivate()
    {
        _active = false;
        App.Live.Updated -= OnLiveUpdated;
        _historyTimer.Stop();
        Connections.Deactivate();
    }

    // ---- Time window ----

    private bool IsCalendar => _range is RangeKind.Today or RangeKind.ThisWeek or RangeKind.ThisMonth;

    private bool IsLive => _range == RangeKind.Minutes5 && _back == 0 && _custom is null;

    private long Span => _range switch
    {
        RangeKind.Minutes5 => LiveStore.Capacity,
        RangeKind.Hours3 => 3 * 3600L,
        RangeKind.Hours24 => 86400L,
        RangeKind.Days7 => 7 * 86400L,
        RangeKind.Days30 => 30 * 86400L,
        _ => 0,
    };

    private static long Unix(DateTime local) => new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local)).ToUnixTimeSeconds();

    private DateTime PeriodStart(int offset)
    {
        var today = DateTime.Today;
        return _range switch
        {
            RangeKind.ThisWeek => today.AddDays(-(((int)today.DayOfWeek - (int)CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek + 7) % 7)).AddDays(7 * offset),
            RangeKind.ThisMonth => new DateTime(today.Year, today.Month, 1).AddMonths(offset),
            _ => today.AddDays(offset),
        };
    }

    private (long From, long To) Window()
    {
        if (_custom is { } custom)
            return custom;
        var now = ByteFormat.UnixNow();
        if (_range == RangeKind.Custom && _dateSelection is { } dates)
        {
            var from = Unix(dates.Start);
            var to = Unix(dates.End);
            // A range that runs into the present ends now, but always covers at least the current minute.
            if (to > now)
                to = Math.Max(from + 60, (now / 60 + 1) * 60);
            return (from, to);
        }
        if (!IsCalendar)
            return (now - _back - Span, now - _back);
        return (Unix(PeriodStart(-(int)_back)), Math.Min(Unix(PeriodStart(-(int)_back + 1)), now));
    }

    private (long From, long To) TimelineRange()
    {
        var now = ByteFormat.UnixNow();
        if (_range == RangeKind.Custom && _dateSelection is { } dates)
        {
            var from = Unix(dates.Start);
            var to = Unix(dates.End);
            var padding = Math.Max(3600, (to - from) / 4) / 60 * 60;
            var end = Math.Min(to + padding, Math.Max(to, (now / 60 + 1) * 60));
            return (from - padding, end);
        }
        return IsCalendar ? (Unix(PeriodStart(-(TimelineWindows - 1))), now) : (now - Span * TimelineWindows, now);
    }

    private static int Bucket(long span) => span <= 3 * 3600 ? 60 : span <= 86400 ? 300 : span <= 8 * 86400 ? 1800
        : span <= 60 * 86400L ? 7200 : (int)Math.Min(int.MaxValue / 2, (span / 500 / 86400 + 1) * 86400);

    private string RangeLabel() => _range == RangeKind.Custom ? "Custom range" : RangeLabels.First(r => r.Kind == _range).Label;

    private string WindowTitle()
    {
        var (from, to) = Window();
        var start = DateTimeOffset.FromUnixTimeSeconds(from).ToLocalTime();
        var end = DateTimeOffset.FromUnixTimeSeconds(to).ToLocalTime();
        if (_custom is null && _range == RangeKind.Custom && _dateSelection is { } dates)
        {
            var years = dates.StartDate.Year != dates.EndDate.Year || dates.EndDate.Year != DateTime.Today.Year;
            string Format(DateTime date, TimeSpan? time) =>
                date.ToString(years ? "d MMM yyyy" : "d MMM", CultureInfo.CurrentCulture) +
                (time is { } t ? " " + t.ToString(@"hh\:mm") : "");
            if (dates.StartDate == dates.EndDate && dates.StartTime is null && dates.EndTime is null)
                return Format(dates.StartDate, null);
            return $"{Format(dates.StartDate, dates.StartTime)} \u2013 {Format(dates.EndDate, dates.EndTime)}";
        }
        if (_custom is not null)
        {
            var sameDay = start.Date == end.Date;
            var startText = start.ToString(sameDay && start.Date == DateTime.Today ? "HH:mm" : "d MMM HH:mm", CultureInfo.CurrentCulture);
            return $"{startText} \u2013 {end.ToString(sameDay ? "HH:mm" : "d MMM HH:mm", CultureInfo.CurrentCulture)}";
        }
        return _range switch
        {
            RangeKind.Today => _back == 0 ? "Today" : _back == 1 ? "Yesterday" : start.ToString("ddd d MMM", CultureInfo.CurrentCulture),
            RangeKind.ThisWeek => _back == 0 ? "This week" : "Week of " + start.ToString("d MMM", CultureInfo.CurrentCulture),
            RangeKind.ThisMonth => _back == 0 ? "This month" : start.ToString("MMMM yyyy", CultureInfo.CurrentCulture),
            _ when _back == 0 => RangeLabel(),
            _ => $"{RangeLabel()} to {end.ToString(Span >= 86400 ? "d MMM HH:mm" : "HH:mm", CultureInfo.CurrentCulture)}",
        };
    }

    private void UpdateRangeText()
    {
        RangeText.Text = WindowTitle();
        var (from, to) = Window();
        RangeButton.ToolTip = _range == RangeKind.Custom
            ? $"{DateTimeOffset.FromUnixTimeSeconds(from).ToLocalTime():f} \u2013 {DateTimeOffset.FromUnixTimeSeconds(to).ToLocalTime():f}"
            : null;
        Timeline.SetWindow(from, to);
    }

    private void Range_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = RangeButton, Placement = PlacementMode.Bottom, VerticalOffset = 6 };
        foreach (var (kind, label) in RangeLabels)
        {
            if (kind == RangeKind.Today)
                menu.Items.Add(new Separator());
            var item = new MenuItem { Header = label, IsChecked = kind == _range };
            item.Click += (_, _) => SetRange(kind);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var custom = new MenuItem { Header = "Custom range\u2026", IsChecked = _range == RangeKind.Custom };
        custom.Click += (_, _) => Dispatcher.BeginInvoke(ChooseCustomRange);
        menu.Items.Add(custom);
        menu.IsOpen = true;
    }

    private void ChooseCustomRange()
    {
        DateRangeDialog.Selection initial;
        if (_range == RangeKind.Custom && _dateSelection is { } previous)
            initial = previous;
        else
        {
            var (from, to) = Window();
            var start = DateTimeOffset.FromUnixTimeSeconds(from).ToLocalTime().Date;
            var end = DateTimeOffset.FromUnixTimeSeconds(Math.Max(from, to - 1)).ToLocalTime().Date;
            initial = new DateRangeDialog.Selection(start, null, end > DateTime.Today ? DateTime.Today : end, null);
        }
        if (DateRangeDialog.Ask(System.Windows.Window.GetWindow(this), initial) is not { } selection)
            return;
        _dateSelection = selection;
        SetRange(RangeKind.Custom);
    }

    private void SetRange(RangeKind kind)
    {
        _range = kind;
        _back = 0;
        _custom = null;
        _ = RefreshAsync();
        _ = RefreshTimelineAsync();
    }

    private void Timeline_WindowResized(double start, double end)
    {
        var (timelineFrom, timelineTo) = TimelineRange();
        // Snap to whole minutes (or the timeline's resolution on long ranges) and keep at least two minutes.
        var snap = Math.Max(60, (timelineTo - timelineFrom) / 400 / 60 * 60);
        var from = Math.Clamp((long)start / snap * snap, timelineFrom, timelineTo);
        var to = Math.Clamp(((long)end + snap - 1) / snap * snap, timelineFrom, timelineTo);
        var minimum = Math.Max(120, snap);
        if (to - from < minimum)
        {
            if ((long)end == Window().To)
                from = Math.Max(timelineFrom, to - minimum);
            else
                to = Math.Min(timelineTo, from + minimum);
        }
        if (_custom == (from, to))
            return;
        _custom = (from, to);
        UpdateRangeText();
    }

    private void Timeline_WindowMoved(double end)
    {
        var now = ByteFormat.UnixNow();
        if (_custom is { } custom)
        {
            var (timelineFrom, timelineTo) = TimelineRange();
            var width = custom.To - custom.From;
            var to = Math.Clamp((long)end / 60 * 60, timelineFrom + width, Math.Max(timelineFrom + width, timelineTo));
            if (to != custom.To)
            {
                _custom = (to - width, to);
                UpdateRangeText();
            }
            return;
        }
        long back;
        if (!IsCalendar)
        {
            var snap = Bucket(Span);
            var (timelineFrom, _) = TimelineRange();
            back = Math.Clamp((now - (long)end) / snap * snap, 0, Math.Max(0, now - timelineFrom - Span));
        }
        else
        {
            back = TimelineWindows - 1;
            for (var k = 0; k < TimelineWindows; k++)
            {
                if (end > Unix(PeriodStart(-k)))
                {
                    back = k;
                    break;
                }
            }
        }
        if (back == _back)
            return;
        _back = back;
        UpdateRangeText();
    }

    // ---- Refresh ----

    private void OnLiveUpdated()
    {
        _tick++;
        var last = App.Live.Samples.Count > 0 ? App.Live.Samples[^1] : null;
        var (rateIn, rateOut) = last is null ? (0, 0) : Traffic(last);
        InRateText.Text = ByteFormat.Rate(rateIn);
        OutRateText.Text = ByteFormat.Rate(rateOut);

        if (!IsLive)
        {
            if (_mode == Mode.Map && _geoDownloading && _tick % 2 == 0)
                _ = RefreshMapAsync(Window());
            return;
        }

        var (totalIn, totalOut) = LiveTotals();
        ShowTotals(totalIn, totalOut);
        if (_mode == Mode.Graph)
            RenderLive();
        if (_tick % 2 == 0 && AppsPanel.Visibility == Visibility.Visible)
            ShowFilterApps(LiveAppRows());
        if (_tick % 5 == 0)
        {
            _ = RefreshNetworkSplitAsync(Window());
            if (_mode == Mode.Usage)
                _ = RefreshUsageAsync(Window());
            else if (_mode == Mode.Map)
                _ = RefreshMapAsync(Window());
            UpdateRangeText();
        }
        if (_tick % 60 == 0)
            _ = RefreshTimelineAsync();
    }

    private async Task RefreshAsync()
    {
        if (!_active)
            return;
        var version = ++_version;
        UpdateRangeText();
        var window = Window();
        var live = IsLive;
        Connections.SetRange(window.From, window.To, live, live ? "Live connections" : $"Connections · {WindowTitle()}");
        _ = RefreshNetworkSplitAsync(window);

        if (live)
        {
            var (totalIn, totalOut) = LiveTotals();
            ShowTotals(totalIn, totalOut);
            RenderLive();
            ShowFilterApps(LiveAppRows());
        }
        else
        {
            await RefreshHistoryGraphAsync(window, version);
            if (AppsPanel.Visibility == Visibility.Visible)
            {
                var usage = await App.Service.SendAsync(new Request { Op = Ops.AppUsage, From = window.From, To = window.To });
                if (version == _version && usage.Usage is { } rows)
                    ShowFilterApps(rows);
            }
        }

        if (_mode == Mode.Usage)
            await RefreshUsageAsync(window);
        else if (_mode == Mode.Map)
            await RefreshMapAsync(window);
    }

    private (long In, long Out) Traffic(LiveSample sample)
    {
        if (_filterKey is null)
            return (sample.In, sample.Out);
        foreach (var app in sample.Apps)
        {
            if (app.Key == _filterKey)
                return (app.In, app.Out);
        }
        return (0, 0);
    }

    private (long In, long Out) LiveTotals()
    {
        long totalIn = 0, totalOut = 0;
        foreach (var sample in App.Live.Samples)
        {
            var (bytesIn, bytesOut) = Traffic(sample);
            totalIn += bytesIn;
            totalOut += bytesOut;
        }
        return (totalIn, totalOut);
    }

    private void ShowTotals(long totalIn, long totalOut)
    {
        InTotalText.Text = ByteFormat.Size(totalIn);
        OutTotalText.Text = ByteFormat.Size(totalOut);
        AllTotalText.Text = ByteFormat.Size(totalIn + totalOut);
        Gauge.SetValues(totalIn, totalOut);
    }

    private async Task RefreshNetworkSplitAsync((long From, long To) window)
    {
        var version = _version;
        var totals = (await App.Service.SendAsync(new Request { Op = Ops.Totals, From = window.From, To = window.To })).Totals;
        if (totals is null || version != _version)
            return;
        long wanIn = totals.In - totals.LanIn, wanOut = totals.Out - totals.LanOut;
        WanText.Text = ByteFormat.Size(wanIn + wanOut);
        LanText.Text = ByteFormat.Size(totals.LanIn + totals.LanOut);
        const double barWidth = 170;
        var max = Math.Max(1.0, Math.Max(wanIn + wanOut, totals.LanIn + totals.LanOut));
        WanInBar.Width = barWidth * wanIn / max;
        WanOutBar.Width = barWidth * wanOut / max;
        LanInBar.Width = barWidth * totals.LanIn / max;
        LanOutBar.Width = barWidth * totals.LanOut / max;
    }

    private bool ShowMarkers => _filterKey is null;

    private void RenderLive()
    {
        var samples = App.Live.Samples;
        var points = new GraphPoint[samples.Count];
        for (var i = 0; i < samples.Count; i++)
        {
            var (bytesIn, bytesOut) = Traffic(samples[i]);
            points[i] = new GraphPoint(samples[i].Time, bytesIn, bytesOut);
        }
        var end = samples.Count > 0 ? samples[^1].Time : ByteFormat.UnixNow();
        Graph.SetData(points, end - LiveStore.Capacity, end);
        Graph.SetMarkers(ShowMarkers ? LiveMarkers(samples) : []);
    }

    /// <summary>Apps that sent or received traffic after at least <see cref="LiveQuietSeconds"/> of silence.</summary>
    private static List<GraphMarker> LiveMarkers(List<LiveSample> samples)
    {
        var markers = new List<GraphMarker>();
        if (samples.Count == 0)
            return markers;
        var windowStart = samples[0].Time;
        var lastSeen = new Dictionary<string, long>();
        foreach (var sample in samples)
        {
            foreach (var app in sample.Apps)
            {
                var isNew = lastSeen.TryGetValue(app.Key, out var last)
                    ? sample.Time - last > LiveQuietSeconds
                    : sample.Time - windowStart > LiveQuietSeconds;
                lastSeen[app.Key] = sample.Time;
                if (isNew && Marker(app.Key, sample.Time) is { } marker)
                    markers.Add(marker);
            }
        }
        return markers;
    }

    private static GraphMarker? Marker(string key, long time)
    {
        if (key is "system" or "unknown")
            return null;
        var info = App.Live.GetApp(key);
        return new GraphMarker(time, info?.Name ?? System.IO.Path.GetFileName(key), info?.Path);
    }

    private static List<UsageRow> LiveAppRows()
    {
        var totals = new Dictionary<string, (long In, long Out)>();
        foreach (var sample in App.Live.Samples)
        {
            foreach (var app in sample.Apps)
            {
                totals.TryGetValue(app.Key, out var t);
                totals[app.Key] = (t.In + app.In, t.Out + app.Out);
            }
        }
        return totals
            .OrderByDescending(t => t.Value.In + t.Value.Out)
            .Take(200)
            .Select(t =>
            {
                var info = App.Live.GetApp(t.Key);
                return new UsageRow { Key = t.Key, Name = info?.Name ?? t.Key, Path = info?.Path, In = t.Value.In, Out = t.Value.Out };
            })
            .ToList();
    }

    private async Task RefreshHistoryGraphAsync((long From, long To) window, int version)
    {
        var (from, to) = window;
        var bucket = Bucket(to - from);
        var response = await App.Service.SendAsync(new Request { Op = Ops.Series, From = from, To = to, BucketSeconds = bucket, AppKey = _filterKey });
        if (version != _version || response.Series is not { } series)
            return;

        var byTime = series.ToDictionary(p => p.Time);
        var points = new List<GraphPoint>();
        long totalIn = 0, totalOut = 0;
        for (var t = from / bucket * bucket; t <= to; t += bucket)
        {
            byTime.TryGetValue(t, out var p);
            points.Add(new GraphPoint(t, (p?.In ?? 0) / (double)bucket, (p?.Out ?? 0) / (double)bucket));
            totalIn += p?.In ?? 0;
            totalOut += p?.Out ?? 0;
        }
        Graph.SetData(points.ToArray(), from, to);
        ShowTotals(totalIn, totalOut);

        if (ShowMarkers)
        {
            var starts = await App.Service.SendAsync(new Request { Op = Ops.AppStarts, From = from, To = to, BucketSeconds = bucket });
            if (version == _version && ShowMarkers)
                Graph.SetMarkers(starts.Starts?.Select(s => Marker(s.AppKey, s.Time)).OfType<GraphMarker>().ToList() ?? []);
        }
        else
        {
            Graph.SetMarkers([]);
        }
    }

    private async Task RefreshTimelineAsync()
    {
        if (!_active)
            return;
        var (from, to) = TimelineRange();
        var bucket = (int)Math.Max(60, (to - from) / 160 / 60 * 60);
        var response = await App.Service.SendAsync(new Request { Op = Ops.Series, From = from, To = to, BucketSeconds = bucket, AppKey = _filterKey });
        if (response.Series is not { } series)
            return;
        if (_range == RangeKind.Custom)
        {
            var current = TimelineRange();
            if (current.From != from)
                return;
        }
        var byTime = series.ToDictionary(p => p.Time);
        var points = new List<GraphPoint>();
        for (var t = from / bucket * bucket; t <= to; t += bucket)
        {
            byTime.TryGetValue(t, out var p);
            points.Add(new GraphPoint(t, p?.In ?? 0, p?.Out ?? 0));
        }
        Timeline.SetData(points.ToArray(), from, to);
        UpdateRangeText();
    }

    // ---- Usage columns ----

    private async Task RefreshUsageAsync((long From, long To) window)
    {
        var (from, to) = window;
        var version = _version;
        var apps = IsLive ? LiveAppRows() : (await App.Service.SendAsync(new Request { Op = Ops.AppUsage, From = from, To = to })).Usage;
        if (version != _version)
            return;
        if (apps is not null)
        {
            _syncing = true;
            try
            {
                UsageRowVm.Sync(_usageApps, apps.Take(100).ToList());
                UsageApps.SelectedItem = _usageAppKey is null ? null : _usageApps.FirstOrDefault(a => a.Key == _usageAppKey);
            }
            finally
            {
                _syncing = false;
            }
        }

        var hostsFor = _usageAppKey ?? _filterKey;
        HostsHeader.Text = hostsFor is null ? "Hosts" : $"Hosts · {App.Live.GetApp(hostsFor)?.Name ?? hostsFor}";
        var hosts = await App.Service.SendAsync(new Request { Op = Ops.HostUsage, From = from, To = to, AppKey = hostsFor });
        if (version != _version)
            return;
        if (hosts.Usage is { } hostRows)
            UsageRowVm.Sync(_usageHosts, hostRows.Take(100).ToList(), _ => HostGlyph);

        var types = await App.Service.SendAsync(new Request { Op = Ops.TrafficTypes, From = from, To = to });
        if (version != _version)
            return;
        if (types.Usage is { } typeRows)
            UsageRowVm.Sync(_usageTypes, typeRows, _ => TypeGlyph);

        var map = await App.Service.SendAsync(new Request { Op = Ops.Map, From = from, To = to, AppKey = _filterKey });
        if (version != _version)
            return;
        if (map.Map is { } mapRows)
        {
            var countries = ByCountry(mapRows);
            UsageRowVm.Sync(_usageCountries,
                countries.Select(c => new UsageRow { Key = c.Code, Name = WorldData.CountryName(c.Code), In = c.In, Out = c.Out }).ToList(),
                row => string.Join(", ", countries.First(c => c.Code == row.Key).Apps.Take(3).Select(a => ToMapApp(a).Name)));
        }
    }

    private void UsageApps_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing)
            return;
        _usageAppKey = (UsageApps.SelectedItem as UsageRowVm)?.Key;
        _ = RefreshUsageAsync(Window());
    }

    // ---- Map ----

    private static List<(string Code, long In, long Out, List<MapRow> Apps)> ByCountry(List<MapRow> rows) => rows
        .GroupBy(r => r.Country, StringComparer.OrdinalIgnoreCase)
        .Select(g => (Code: g.Key.ToUpperInvariant(), In: g.Sum(r => r.In), Out: g.Sum(r => r.Out), Apps: g.OrderByDescending(r => r.In + r.Out).ToList()))
        .OrderByDescending(c => c.In + c.Out)
        .ToList();

    private async Task RefreshMapAsync((long From, long To) window)
    {
        var version = _version;
        var response = await App.Service.SendAsync(new Request { Op = Ops.Map, From = window.From, To = window.To, AppKey = _filterKey });
        if (_mode != Mode.Map || version != _version)
            return;

        UpdateGeoPrompt(response.Geo, response.Ok ? null : response.Error);
        _mapRows = response.Map ?? [];
        if (_mapRows.Any(r => App.Live.GetApp(r.AppKey) is null))
            await App.Live.RefreshAppsAsync();
        RenderMap();
    }

    private void RenderMap()
    {
        var byCountry = ByCountry(_mapRows);
        var bubbles = new List<CountryBubble>();
        foreach (var country in byCountry)
        {
            if (WorldData.Countries.TryGetValue(country.Code, out var info))
                bubbles.Add(new CountryBubble(info, country.In, country.Out, country.Apps.Select(ToMapApp).ToList()));
        }
        Map.SetData(bubbles);
        Map.SelectedCountry = _selectedCountry;

        var rows = byCountry.Select(c => new UsageRow { Key = c.Code, Name = WorldData.CountryName(c.Code), In = c.In, Out = c.Out }).ToList();
        _syncing = true;
        try
        {
            UsageRowVm.Sync(_countries, rows, row => string.Join(", ",
                byCountry.First(c => c.Code == row.Key).Apps.Take(3).Select(a => ToMapApp(a).Name)));
            CountriesList.SelectedItem = _countries.FirstOrDefault(c => c.Key == _selectedCountry);
        }
        finally
        {
            _syncing = false;
        }

        var selected = byCountry.FirstOrDefault(c => c.Code == _selectedCountry);
        UsageRowVm.Sync(_countryApps, selected.Apps?.Select(a =>
        {
            var app = App.Live.GetApp(a.AppKey);
            return new UsageRow { Key = a.AppKey, Name = app?.Name ?? a.AppKey, Path = app?.Path, In = a.In, Out = a.Out };
        }).ToList() ?? []);
        CountryCard.Visibility = byCountry.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static MapApp ToMapApp(MapRow row)
    {
        var app = App.Live.GetApp(row.AppKey);
        return new MapApp(app?.Name ?? System.IO.Path.GetFileName(row.AppKey), app?.Path, row.In + row.Out);
    }

    private void UpdateGeoPrompt(GeoInfo? geo, string? error)
    {
        _geoDownloading = geo?.Downloading == true;
        var show = geo is null ? error is not null : !geo.Available;
        GeoPrompt.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show)
            return;
        GeoDownloadButton.IsEnabled = geo is not null && !_geoDownloading;
        GeoDownloadButton.Content = _geoDownloading ? "Downloading\u2026" : geo?.Error is null ? "Download database" : "Try again";
        GeoPromptText.Text = error ?? (geo?.Error is { } failed
            ? $"Download failed: {failed}"
            : "The map needs a free IP-to-country database (DB-IP Lite, about 5 MB, refreshed monthly). It is stored locally and lookups never leave your PC.");
    }

    private async void GeoDownload_Click(object sender, RoutedEventArgs e)
    {
        var response = await App.Service.SendAsync(new Request { Op = Ops.GeoDownload });
        UpdateGeoPrompt(response.Geo, response.Ok ? null : response.Error);
    }

    private void SelectCountry(string? code)
    {
        if (_selectedCountry == code)
            return;
        _selectedCountry = code;
        UpdateCountryPanel();
        RenderMap();
    }

    private bool _countriesCollapsed;

    private void CountryToggle_Click(object sender, RoutedEventArgs e)
    {
        SetCountriesCollapsed(!_countriesCollapsed);
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\NetMonitor");
            key.SetValue("MapCountriesCollapsed", _countriesCollapsed ? 1 : 0, Microsoft.Win32.RegistryValueKind.DWord);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException)
        {
        }
    }

    private void SetCountriesCollapsed(bool collapsed)
    {
        _countriesCollapsed = collapsed;
        CountryBody.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        CountryCard.Width = collapsed ? double.NaN : 290;
        CountryCard.MaxWidth = collapsed ? 290 : double.PositiveInfinity;
        CountryCard.VerticalAlignment = collapsed ? VerticalAlignment.Top : VerticalAlignment.Stretch;
        CountryCard.Padding = collapsed ? new Thickness(0, 8, 0, 8) : new Thickness(0, 10, 0, 6);
        CountryHeader.Margin = collapsed ? new Thickness(8, 0, 8, 0) : new Thickness(8, 0, 8, 6);
        CountryToggleIcon.Text = collapsed ? "\uE76B" : "\uE76C";
        var label = collapsed ? "Expand countries" : "Collapse countries";
        CountryToggle.ToolTip = label;
        System.Windows.Automation.AutomationProperties.SetName(CountryToggle, label);
        UpdateCountryPanel();
    }

    private void UpdateCountryPanel()
    {
        var selected = _selectedCountry is not null;
        CountriesList.Visibility = selected ? Visibility.Collapsed : Visibility.Visible;
        CountryAppsList.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        PanelBack.Visibility = selected && !_countriesCollapsed ? Visibility.Visible : Visibility.Collapsed;
        PanelTitle.Text = selected ? $"Apps connecting to {WorldData.CountryName(_selectedCountry!)}" : "Countries";
    }

    private void CountriesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncing && CountriesList.SelectedItem is UsageRowVm row)
            SelectCountry(row.Key);
    }

    private void PanelBack_Click(object sender, RoutedEventArgs e) => SelectCountry(null);

    private void Link_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }

    // ---- Mode and filter ----

    private void Mode_Checked(object sender, RoutedEventArgs e)
    {
        if (Graph is null)
            return;
        var previous = _mode;
        _mode = ModeMap.IsChecked == true ? Mode.Map
            : ModeUsage.IsChecked == true ? Mode.Usage
            : ModeConnections.IsChecked == true ? Mode.Connections
            : Mode.Graph;
        Graph.Visibility = _mode == Mode.Graph ? Visibility.Visible : Visibility.Collapsed;
        UsagePanel.Visibility = _mode == Mode.Usage ? Visibility.Visible : Visibility.Collapsed;
        MapPanel.Visibility = _mode == Mode.Map ? Visibility.Visible : Visibility.Collapsed;
        Connections.Visibility = _mode == Mode.Connections ? Visibility.Visible : Visibility.Collapsed;
        if (previous == Mode.Connections)
            Connections.Deactivate();
        if (_mode == Mode.Connections && _active)
            Connections.Activate();
        _ = RefreshAsync();
    }

    private void Filter_Toggled(object sender, RoutedEventArgs e)
    {
        if (AppsPanel is null)
            return;
        var show = FilterButton.IsChecked == true;
        AppsPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        AppsColumn.Width = show ? new GridLength(320) : new GridLength(0);
        if (show)
            _ = RefreshAsync();
    }

    private void CloseFilter_Click(object sender, RoutedEventArgs e) => FilterButton.IsChecked = false;

    private void ShowFilterApps(List<UsageRow> rows)
    {
        _filterRows = rows;
        var search = AppSearch.Text.Trim();
        var visible = search.Length == 0 ? rows : rows.Where(r => r.Name.Contains(search, StringComparison.OrdinalIgnoreCase)).ToList();
        _syncing = true;
        try
        {
            UsageRowVm.Sync(_filterApps, visible);
            AppsList.SelectedItem = _filterKey is null ? null : _filterApps.FirstOrDefault(a => a.Key == _filterKey);
        }
        finally
        {
            _syncing = false;
        }
    }

    private void AppSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        AppSearchHint.Visibility = AppSearch.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowFilterApps(_filterRows);
    }

    private void AppsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncing && AppsList.SelectedItem is UsageRowVm row)
            SetFilter(row.Key, row.Name, row.Path);
    }

    private void ClearFilter_Click(object sender, RoutedEventArgs e)
    {
        AppsList.SelectedItem = null;
        SetFilter(null, null, null);
    }

    private void SetFilter(string? key, string? name, string? path)
    {
        if (_filterKey == key)
            return;
        _filterKey = key;
        FilterChip.Visibility = key is null ? Visibility.Collapsed : Visibility.Visible;
        FilterText.Text = name;
        FilterIcon.Source = IconCache.Get(path);
        _ = RefreshAsync();
        _ = RefreshTimelineAsync();
    }
}
