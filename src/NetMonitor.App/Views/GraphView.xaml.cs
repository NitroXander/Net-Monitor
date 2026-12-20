using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Navigation;
using System.Windows.Threading;
using NetMonitor.App.Controls;
using NetMonitor.App.Infrastructure;
using NetMonitor.Core;

namespace NetMonitor.App.Views;

public partial class GraphView : UserControl, IPage
{
    private enum Scale { Live, Hours3, Day, Week }
    private enum Mode { Traffic, Apps, Map }

    /// <summary>An app counts as "starting" when it had no traffic for this many seconds before.</summary>
    private const int LiveQuietSeconds = 30;

    private readonly ObservableCollection<UsageRowVm> _apps = new();
    private readonly ObservableCollection<UsageRowVm> _countries = new();
    private readonly ObservableCollection<UsageRowVm> _countryApps = new();
    private readonly DispatcherTimer _historyTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private Scale _scale = Scale.Live;
    private Mode _mode = Mode.Traffic;
    private string? _filterKey;
    private string? _selectedCountry;
    private List<MapRow> _mapRows = [];
    private bool _geoDownloading;
    private bool _syncing;
    private int _tick;

    public GraphView()
    {
        InitializeComponent();
        AppsList.ItemsSource = _apps;
        CountriesList.ItemsSource = _countries;
        CountryAppsList.ItemsSource = _countryApps;
        Map.CountryClicked += SelectCountry;
        _historyTimer.Tick += async (_, _) => await RefreshHistoryAsync();
    }

    public void Activate()
    {
        App.Live.Updated += OnLiveUpdated;
        _historyTimer.Start();
        _ = RefreshAsync();
    }

    public void Deactivate()
    {
        App.Live.Updated -= OnLiveUpdated;
        _historyTimer.Stop();
    }

    private void OnLiveUpdated()
    {
        UpdateLegend();
        _tick++;
        if (_mode == Mode.Map)
        {
            if ((_scale == Scale.Live && _tick % 5 == 0) || (_geoDownloading && _tick % 2 == 0))
                _ = RefreshMapAsync();
            return;
        }
        if (_scale != Scale.Live)
            return;
        RenderLive();
        if (_mode == Mode.Apps && _tick % 2 == 0)
            UpdateLiveApps();
    }

    private async Task RefreshAsync()
    {
        UpdateLegend();
        if (_mode == Mode.Map)
        {
            await RefreshMapAsync();
        }
        else if (_scale == Scale.Live)
        {
            RenderLive();
            UpdateLiveApps();
        }
        else
        {
            await RefreshHistoryAsync();
        }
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

    private bool ShowMarkers => _mode == Mode.Traffic && _filterKey is null;

    private void RenderLive()
    {
        var samples = App.Live.Samples;
        var points = new GraphPoint[samples.Count];
        long totalIn = 0, totalOut = 0;
        for (var i = 0; i < samples.Count; i++)
        {
            var (bytesIn, bytesOut) = Traffic(samples[i]);
            points[i] = new GraphPoint(samples[i].Time, bytesIn, bytesOut);
            totalIn += bytesIn;
            totalOut += bytesOut;
        }
        var end = samples.Count > 0 ? samples[^1].Time : ByteFormat.UnixNow();
        Graph.SetData(points, end - LiveStore.Capacity, end);
        Graph.SetMarkers(ShowMarkers ? LiveMarkers(samples) : []);
        RangeTotalText.Text = $"Last 5 min  \u2193 {ByteFormat.Size(totalIn)}  \u2191 {ByteFormat.Size(totalOut)}";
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

    private void UpdateLiveApps()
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
        var rows = totals
            .OrderByDescending(t => t.Value.In + t.Value.Out)
            .Take(100)
            .Select(t =>
            {
                var info = App.Live.GetApp(t.Key);
                return new UsageRow { Key = t.Key, Name = info?.Name ?? t.Key, Path = info?.Path, In = t.Value.In, Out = t.Value.Out };
            })
            .ToList();
        SyncApps(rows);
    }

    private (long From, long To, int Bucket) Range()
    {
        var to = ByteFormat.UnixNow();
        var (span, bucket) = _scale switch
        {
            Scale.Live => (LiveStore.Capacity, 60),
            Scale.Hours3 => (3 * 3600L, 60),
            Scale.Day => (86400L, 300),
            _ => (7 * 86400L, 1800),
        };
        return (to - span, to, bucket);
    }

    private async Task RefreshHistoryAsync()
    {
        if (_mode == Mode.Map)
        {
            if (_scale != Scale.Live)
                await RefreshMapAsync();
            return;
        }
        if (_scale == Scale.Live)
            return;

        var (from, to, bucket) = Range();
        var scale = _scale;

        var response = await App.Service.SendAsync(new Request { Op = Ops.Series, From = from, To = to, BucketSeconds = bucket, AppKey = _filterKey });
        if (scale != _scale || response.Series is not { } series)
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
        RangeTotalText.Text = $"In range  \u2193 {ByteFormat.Size(totalIn)}  \u2191 {ByteFormat.Size(totalOut)}";

        if (ShowMarkers)
        {
            var starts = await App.Service.SendAsync(new Request { Op = Ops.AppStarts, From = from, To = to, BucketSeconds = bucket });
            if (scale == _scale && ShowMarkers)
                Graph.SetMarkers(starts.Starts?.Select(s => Marker(s.AppKey, s.Time)).OfType<GraphMarker>().ToList() ?? []);
        }
        else
        {
            Graph.SetMarkers([]);
        }

        if (_mode == Mode.Apps)
        {
            var usage = await App.Service.SendAsync(new Request { Op = Ops.AppUsage, From = from, To = to });
            if (scale == _scale && usage.Usage is { } rows)
                SyncApps(rows.Take(100).ToList());
        }
    }

    private async Task RefreshMapAsync()
    {
        var (from, to, _) = Range();
        var scale = _scale;
        var response = await App.Service.SendAsync(new Request { Op = Ops.Map, From = from, To = to, AppKey = _filterKey });
        if (scale != _scale || _mode != Mode.Map)
            return;

        UpdateGeoPrompt(response.Geo, response.Ok ? null : response.Error);
        _mapRows = response.Map ?? [];
        if (_mapRows.Any(r => App.Live.GetApp(r.AppKey) is null))
            await App.Live.RefreshAppsAsync();
        RenderMap();
    }

    private void RenderMap()
    {
        var byCountry = _mapRows
            .GroupBy(r => r.Country, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Code: g.Key.ToUpperInvariant(), In: g.Sum(r => r.In), Out: g.Sum(r => r.Out), Apps: g.OrderByDescending(r => r.In + r.Out).ToList()))
            .OrderByDescending(c => c.In + c.Out)
            .ToList();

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

        long totalIn = byCountry.Sum(c => c.In), totalOut = byCountry.Sum(c => c.Out);
        RangeTotalText.Text = $"{byCountry.Count} countries  \u2193 {ByteFormat.Size(totalIn)}  \u2191 {ByteFormat.Size(totalOut)}";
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

    private void SyncApps(List<UsageRow> rows)
    {
        _syncing = true;
        try
        {
            UsageRowVm.Sync(_apps, rows);
            AppsList.SelectedItem = _filterKey is null ? null : _apps.FirstOrDefault(a => a.Key == _filterKey);
        }
        finally
        {
            _syncing = false;
        }
    }

    private void UpdateLegend()
    {
        var samples = App.Live.Samples;
        var (bytesIn, bytesOut) = samples.Count > 0 ? Traffic(samples[^1]) : (0, 0);
        InRateText.Text = ByteFormat.Rate(bytesIn);
        OutRateText.Text = ByteFormat.Rate(bytesOut);
        SessionText.Text = $"Since service start  \u2193 {ByteFormat.Size(App.Live.SessionIn)}  \u2191 {ByteFormat.Size(App.Live.SessionOut)}";
    }

    private void Scale_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string tag } && Enum.TryParse<Scale>(tag, out var scale))
        {
            _scale = scale;
            if (IsLoaded)
                _ = RefreshAsync();
        }
    }

    private void Mode_Checked(object sender, RoutedEventArgs e)
    {
        if (AppsPanel is null)
            return;
        _mode = ModeMap.IsChecked == true ? Mode.Map : ModeApps.IsChecked == true ? Mode.Apps : Mode.Traffic;
        var map = _mode == Mode.Map;
        var panel = _mode != Mode.Traffic;
        AppsPanel.Visibility = panel ? Visibility.Visible : Visibility.Collapsed;
        AppsColumn.Width = panel ? new GridLength(330) : new GridLength(0);
        Graph.Visibility = map ? Visibility.Collapsed : Visibility.Visible;
        MapPanel.Visibility = map ? Visibility.Visible : Visibility.Collapsed;
        UpdatePanel();
        if (_mode == Mode.Traffic && _filterKey is not null)
            SetFilter(null);
        else if (IsLoaded)
            _ = RefreshAsync();
    }

    private void UpdatePanel()
    {
        var map = _mode == Mode.Map;
        AppsList.Visibility = map ? Visibility.Collapsed : Visibility.Visible;
        CountriesList.Visibility = map && _selectedCountry is null ? Visibility.Visible : Visibility.Collapsed;
        CountryAppsList.Visibility = map && _selectedCountry is not null ? Visibility.Visible : Visibility.Collapsed;
        PanelBack.Visibility = CountryAppsList.Visibility;
        PanelTitle.Text = !map ? "Apps" : _selectedCountry is null ? "Countries" : $"Apps connecting to {WorldData.CountryName(_selectedCountry)}";
    }

    private void SelectCountry(string? code)
    {
        if (_selectedCountry == code)
            return;
        _selectedCountry = code;
        UpdatePanel();
        RenderMap();
    }

    private void CountriesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncing && CountriesList.SelectedItem is UsageRowVm row)
            SelectCountry(row.Key);
    }

    private void PanelBack_Click(object sender, RoutedEventArgs e) => SelectCountry(null);

    private void AppsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncing)
            SetFilter(AppsList.SelectedItem as UsageRowVm);
    }

    private void ClearFilter_Click(object sender, RoutedEventArgs e)
    {
        AppsList.SelectedItem = null;
        SetFilter(null);
    }

    private void Link_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }

    private void SetFilter(UsageRowVm? row)
    {
        if (_filterKey == row?.Key)
            return;
        _filterKey = row?.Key;
        FilterChip.Visibility = row is null ? Visibility.Collapsed : Visibility.Visible;
        FilterText.Text = row?.Name;
        FilterIcon.Source = IconCache.Get(row?.Path);
        _ = RefreshAsync();
    }
}
