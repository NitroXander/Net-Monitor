using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using NetMonitor.App.Infrastructure;
using NetMonitor.Core;

namespace NetMonitor.App.Views;

public sealed class FirewallRowVm : ObservableObject
{
    private long _inRate;
    private long _outRate;
    private long _recent;
    private int _mode;
    private bool _busy;

    public FirewallRowVm(AppInfo app)
    {
        Key = app.Key;
        Name = app.Name;
        Path = app.Path;
        _mode = app.Mode;
    }

    public string Key { get; }
    public string Name { get; }
    public string? Path { get; }

    public long InRate { get => _inRate; set { if (Set(ref _inRate, value)) Raise(nameof(InRateText)); } }
    public long OutRate { get => _outRate; set { if (Set(ref _outRate, value)) Raise(nameof(OutRateText)); } }
    public long Recent { get => _recent; set { if (Set(ref _recent, value)) Raise(nameof(RecentText)); } }
    public int Mode { get => _mode; set => Set(ref _mode, value); }
    public bool Busy { get => _busy; set { if (Set(ref _busy, value)) Raise(nameof(CanBlock)); } }

    public bool CanBlock => Path is not null && !_busy;
    public string InRateText => _inRate == 0 ? "" : ByteFormat.Rate(_inRate);
    public string OutRateText => _outRate == 0 ? "" : ByteFormat.Rate(_outRate);
    public string RecentText => _recent == 0 ? "" : ByteFormat.Size(_recent);
}

public partial class FirewallView : UserControl, IPage
{
    private readonly Dictionary<string, FirewallRowVm> _rows = new();
    private readonly ObservableCollection<FirewallRowVm> _visible = new();
    private int _tick;
    private bool _searchChanged;

    public FirewallView()
    {
        InitializeComponent();
        AppsList.ItemsSource = _visible;
    }

    public async void Activate()
    {
        App.Live.Updated += OnLiveUpdated;
        await App.Live.RefreshAppsAsync();
        Rebuild();
    }

    public void Deactivate() => App.Live.Updated -= OnLiveUpdated;

    private void OnLiveUpdated()
    {
        if (++_tick % 3 == 0)
            Rebuild();
        else
            UpdateRates();
    }

    private void UpdateRates()
    {
        var samples = App.Live.Samples;
        var last = samples.Count > 0 ? samples[^1] : null;
        var recent = new Dictionary<string, long>();
        foreach (var sample in samples)
        {
            foreach (var app in sample.Apps)
                recent[app.Key] = recent.GetValueOrDefault(app.Key) + app.In + app.Out;
        }

        foreach (var row in _rows.Values)
        {
            row.InRate = 0;
            row.OutRate = 0;
            row.Recent = recent.GetValueOrDefault(row.Key);
        }
        if (last is null)
            return;
        foreach (var app in last.Apps)
        {
            if (_rows.TryGetValue(app.Key, out var row))
            {
                row.InRate = app.In;
                row.OutRate = app.Out;
            }
        }
    }

    private void Rebuild()
    {
        foreach (var app in App.Live.Apps.Values)
        {
            if (!_rows.TryGetValue(app.Key, out var existing))
                _rows[app.Key] = new FirewallRowVm(app);
            else if (!existing.Busy)
                existing.Mode = app.Mode;
        }
        UpdateRates();

        var search = SearchBox.Text.Trim();
        var matches = _rows.Values
            .Where(r => search.Length == 0
                        || r.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                        || (r.Path?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false))
            .ToList();

        List<FirewallRowVm> ordered;
        if (AppsList.IsMouseOver && !_searchChanged)
        {
            // Keep rows still under the pointer; only append newly seen apps.
            var visible = new HashSet<FirewallRowVm>(_visible);
            ordered = [.. _visible.Where(matches.Contains), .. matches.Where(r => !visible.Contains(r))];
        }
        else
        {
            ordered = matches
                .OrderByDescending(r => r.InRate + r.OutRate)
                .ThenByDescending(r => r.Recent)
                .ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
        _searchChanged = false;
        SyncOrder(_visible, ordered);
    }

    private static void SyncOrder<T>(ObservableCollection<T> target, IReadOnlyList<T> desired)
    {
        var wanted = new HashSet<T>(desired);
        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!wanted.Contains(target[i]))
                target.RemoveAt(i);
        }
        for (var i = 0; i < desired.Count; i++)
        {
            var current = target.IndexOf(desired[i]);
            if (current < 0)
                target.Insert(i, desired[i]);
            else if (current != i)
                target.Move(current, i);
        }
    }

    private async void Mode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox { DataContext: FirewallRowVm row } combo || combo.SelectedIndex < 0 || combo.SelectedIndex == row.Mode || row.Busy)
            return;

        var mode = combo.SelectedIndex;
        row.Busy = true;
        try
        {
            var response = await App.Service.SendAsync(new Request { Op = Ops.SetAppMode, AppKey = row.Key, Mode = mode });
            if (!response.Ok)
            {
                combo.SelectedIndex = row.Mode;
                MessageBox.Show(Window.GetWindow(this)!, response.Error, "NetMonitor", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            row.Mode = mode;
            if (App.Live.GetApp(row.Key) is { } info)
            {
                info.Mode = mode;
                info.Blocked = mode == AppModes.Block;
            }
        }
        finally
        {
            row.Busy = false;
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _searchChanged = true;
        if (IsLoaded)
            Rebuild();
    }
}
