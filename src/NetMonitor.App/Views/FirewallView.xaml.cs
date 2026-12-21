using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using NetMonitor.App.Infrastructure;
using NetMonitor.Core;

namespace NetMonitor.App.Views;

/// <summary>Collapsible group header in the Protect list ("Apps", "Windows and services", "Uninstalled apps").</summary>
public sealed class FirewallGroupVm : ObservableObject
{
    private bool _expanded = true;
    private int _count;

    public FirewallGroupVm(string name) => Name = name;

    public string Name { get; }
    public bool Expanded { get => _expanded; set { if (Set(ref _expanded, value)) Raise(nameof(Chevron)); } }
    public int Count { get => _count; set { if (Set(ref _count, value)) Raise(nameof(CountText)); } }
    public string Chevron => _expanded ? "\uE70D" : "\uE76C";
    public string CountText => _count.ToString();
}

public sealed class FirewallRowVm : ObservableObject
{
    private const double MaxBar = 100;
    private static readonly string WindowsFolder = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + System.IO.Path.DirectorySeparatorChar;

    private long _inRate, _outRate, _in, _out;
    private double _fraction;
    private int _mode;
    private bool _busy;
    private bool _firewallOn = true;
    private string? _host, _country, _hostsTip;
    private int _hostCount;

    public FirewallRowVm(AppInfo app)
    {
        Key = app.Key;
        Name = app.Name;
        Path = app.Path;
        _mode = app.Mode;
        Group = Path is null || !System.IO.Path.IsPathRooted(Path) || Path.StartsWith(WindowsFolder, StringComparison.OrdinalIgnoreCase)
            ? FirewallView.SystemGroup
            : File.Exists(Path) ? FirewallView.AppsGroup
            : FirewallView.UninstalledGroup;
    }

    public string Key { get; }
    public string Name { get; }
    public string? Path { get; }
    public string Group { get; }

    public int Mode
    {
        get => _mode;
        set
        {
            if (Set(ref _mode, value))
            {
                Raise(nameof(InState));
                Raise(nameof(OutState));
            }
        }
    }

    public bool Busy { get => _busy; set { if (Set(ref _busy, value)) Raise(nameof(CanChange)); } }
    public bool FirewallOn { get => _firewallOn; set { if (Set(ref _firewallOn, value)) Raise(nameof(CanChange)); } }
    public bool CanChange => Path is not null && !_busy && _firewallOn;

    /// <summary>"Allowed", "Blocked" or "Local" for each direction, derived from <see cref="Mode"/>.</summary>
    public string InState => _mode switch { AppModes.Block or AppModes.BlockInbound => "Blocked", AppModes.LocalOnly => "Local", _ => "Allowed" };
    public string OutState => _mode switch { AppModes.Block or AppModes.BlockOutbound => "Blocked", AppModes.LocalOnly => "Local", _ => "Allowed" };

    public long InRate { get => _inRate; set { if (Set(ref _inRate, value)) Raise(nameof(InRateText)); } }
    public long OutRate { get => _outRate; set { if (Set(ref _outRate, value)) Raise(nameof(OutRateText)); } }
    public string InRateText => "Now " + ByteFormat.Rate(_inRate);
    public string OutRateText => "Now " + ByteFormat.Rate(_outRate);

    public long In { get => _in; set { if (Set(ref _in, value)) { Raise(nameof(InText)); RaiseBars(); } } }
    public long Out { get => _out; set { if (Set(ref _out, value)) { Raise(nameof(OutText)); RaiseBars(); } } }
    public long Total => _in + _out;
    public string InText => _in == 0 ? "" : ByteFormat.Size(_in);
    public string OutText => _out == 0 ? "" : ByteFormat.Size(_out);
    public double Fraction { get => _fraction; set { if (Set(ref _fraction, value)) RaiseBars(); } }
    public double InBarWidth => Total == 0 ? 0 : Math.Max(2, _fraction * MaxBar) * _in / Total;
    public double OutBarWidth => Total == 0 ? 0 : Math.Max(2, _fraction * MaxBar) * _out / Total;

    public string? Host => _host;
    public string? Country => _country;
    public string? HostsTip => _hostsTip;
    public Visibility CountryVisibility => string.IsNullOrEmpty(_country) ? Visibility.Collapsed : Visibility.Visible;
    public string MoreHosts => _hostCount > 1 ? $"+{_hostCount - 1} more" : "";

    public void SetHosts(List<(string Name, string? Country)> hosts)
    {
        var first = hosts.Count > 0 ? hosts[0] : default;
        _host = first.Name;
        _country = first.Country is { Length: 2 } code ? code : null;
        _hostCount = hosts.Count;
        _hostsTip = hosts.Count == 0 ? null : string.Join("\n", hosts.Take(15).Select(h => h.Name)) + (hosts.Count > 15 ? $"\n+{hosts.Count - 15} more" : "");
        Raise(nameof(Host));
        Raise(nameof(Country));
        Raise(nameof(HostsTip));
        Raise(nameof(CountryVisibility));
        Raise(nameof(MoreHosts));
    }

    private void RaiseBars()
    {
        Raise(nameof(InBarWidth));
        Raise(nameof(OutBarWidth));
    }
}

/// <summary>
/// Protect: firewall switch, profile and mode at the top; every app with separate incoming and outgoing
/// Allowed/Blocked pills, its current hosts and recent traffic, grouped and collapsible.
/// </summary>
public partial class FirewallView : UserControl, IPage
{
    public const string AppsGroup = "Apps";
    public const string SystemGroup = "Windows and services";
    public const string UninstalledGroup = "Uninstalled apps";

    private readonly Dictionary<string, FirewallRowVm> _rows = new();
    private readonly Dictionary<string, FirewallGroupVm> _groups = new()
    {
        [AppsGroup] = new FirewallGroupVm(AppsGroup),
        [SystemGroup] = new FirewallGroupVm(SystemGroup),
        [UninstalledGroup] = new FirewallGroupVm(UninstalledGroup),
    };
    private readonly ObservableCollection<object> _visible = new();
    private FirewallState? _state;
    private int _tick;
    private bool _searchChanged;

    public FirewallView()
    {
        InitializeComponent();
        AppsList.ItemsSource = _visible;
        _groups[UninstalledGroup].Expanded = false;
    }

    public async void Activate()
    {
        App.Live.Updated += OnLiveUpdated;
        await App.Live.RefreshAppsAsync();
        Rebuild();
        await RefreshStateAsync();
        await RefreshHostsAsync();
    }

    public void Deactivate() => App.Live.Updated -= OnLiveUpdated;

    private void OnLiveUpdated()
    {
        _tick++;
        if (_tick % 3 == 0)
            Rebuild();
        else
            UpdateTraffic();
        if (_tick % 5 == 0)
        {
            _ = RefreshHostsAsync();
            _ = RefreshStateAsync();
        }
    }

    // ---- Firewall switch, profile, mode ----

    private async Task RefreshStateAsync()
    {
        var response = await App.Service.SendAsync(new Request { Op = Ops.Firewall });
        if (response.Firewall is { } state)
            ShowState(state);
    }

    private void ShowState(FirewallState state)
    {
        _state = state;
        FirewallSwitch.IsChecked = state.Enabled;
        ProfileText.Text = state.ActiveProfile;
        ModeText.Text = state.BlockAll ? "Block All" : state.AskToConnect ? "Ask to Connect" : "Click to Block";
        ProfileButton.IsEnabled = ModeButton.IsEnabled = !state.Busy;
        StateBanner.Visibility = !state.Enabled || state.BlockAll ? Visibility.Visible : Visibility.Collapsed;
        StateText.Text = !state.Enabled
            ? "The firewall is off: NetMonitor's rules are lifted and every app is allowed. Your choices are kept for when you turn it back on."
            : "Block All is on: every app, including Windows, is cut off from the network until you choose another mode.";
        foreach (var row in _rows.Values)
            row.FirewallOn = state.Enabled;
    }

    private async Task ChangeAsync(FirewallChange change)
    {
        ProfileButton.IsEnabled = ModeButton.IsEnabled = FirewallSwitch.IsEnabled = false;
        try
        {
            var response = await App.Service.SendAsync(new Request { Op = Ops.SetFirewall, Firewall = change });
            if (response.Firewall is { } state)
                ShowState(state);
            if (!response.Ok)
                MessageBox.Show(Window.GetWindow(this)!, response.Error, "NetMonitor", MessageBoxButton.OK, MessageBoxImage.Warning);
            await App.Live.RefreshAppsAsync();
            foreach (var app in App.Live.Apps.Values)
            {
                if (_rows.TryGetValue(app.Key, out var row))
                    row.Mode = app.Mode;
            }
        }
        finally
        {
            FirewallSwitch.IsEnabled = true;
            if (_state is { Busy: false })
                ProfileButton.IsEnabled = ModeButton.IsEnabled = true;
        }
    }

    private void FirewallSwitch_Click(object sender, RoutedEventArgs e) =>
        _ = ChangeAsync(new FirewallChange { Enabled = FirewallSwitch.IsChecked == true });

    private void Profile_Click(object sender, RoutedEventArgs e)
    {
        if (_state is null)
            return;
        var menu = new ContextMenu { PlacementTarget = ProfileButton, Placement = PlacementMode.Bottom, VerticalOffset = 6 };
        foreach (var profile in _state.Profiles)
        {
            var item = new MenuItem { Header = profile, IsChecked = profile == _state.ActiveProfile };
            item.Click += (_, _) => _ = ChangeAsync(new FirewallChange { SwitchProfile = profile });
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var create = new MenuItem { Header = "Create New Profile\u2026", Icon = Glyph("\uE710") };
        create.Click += (_, _) =>
        {
            if (InputDialog.Ask(Window.GetWindow(this), "New firewall profile",
                    "Name the profile. It starts with your current rules; switch profiles to use different rules at home, at work or on public Wi-Fi.") is { } name)
                _ = ChangeAsync(new FirewallChange { CreateProfile = name });
        };
        menu.Items.Add(create);
        if (_state.Profiles.Count > 1)
        {
            var active = _state.ActiveProfile;
            var delete = new MenuItem { Header = $"Delete \"{active}\"", Icon = Glyph("\uE74D") };
            delete.Click += (_, _) =>
            {
                if (MessageBox.Show(Window.GetWindow(this)!, $"Delete the profile \"{active}\" and its rules?", "NetMonitor",
                        MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK)
                    _ = ChangeAsync(new FirewallChange { DeleteProfile = active });
            };
            menu.Items.Add(delete);
        }
        menu.IsOpen = true;
    }

    private void Mode_Click(object sender, RoutedEventArgs e)
    {
        if (_state is null)
            return;
        var menu = new ContextMenu { PlacementTarget = ModeButton, Placement = PlacementMode.Bottom, VerticalOffset = 6 };
        menu.Items.Add(ModeItem("Click to Block", "New apps are allowed; block any app with one click.",
            !_state.BlockAll && !_state.AskToConnect, new FirewallChange { BlockAll = false, AskToConnect = false }));
        menu.Items.Add(ModeItem("Ask to Connect", "New apps are blocked until you allow them from the notification.",
            !_state.BlockAll && _state.AskToConnect, new FirewallChange { BlockAll = false, AskToConnect = true }));
        menu.Items.Add(ModeItem("Block All", "Cut every app off from the network.",
            _state.BlockAll, new FirewallChange { BlockAll = true, AskToConnect = false }));
        menu.IsOpen = true;
    }

    private MenuItem ModeItem(string title, string description, bool selected, FirewallChange change)
    {
        var header = new StackPanel { MaxWidth = 300 };
        header.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold });
        header.Children.Add(new TextBlock { Text = description, Style = (Style)FindResource("SubText"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
        var item = new MenuItem { Header = header, IsChecked = selected };
        item.Click += (_, _) => _ = ChangeAsync(change);
        return item;
    }

    private TextBlock Glyph(string glyph) => new() { Text = glyph, Style = (Style)FindResource("Icon"), FontSize = 13 };

    // ---- Rows ----

    private void UpdateTraffic()
    {
        var samples = App.Live.Samples;
        var totals = new Dictionary<string, (long In, long Out)>();
        foreach (var sample in samples)
        {
            foreach (var app in sample.Apps)
            {
                var t = totals.GetValueOrDefault(app.Key);
                totals[app.Key] = (t.In + app.In, t.Out + app.Out);
            }
        }
        var last = samples.Count > 0 ? samples[^1].Apps.ToDictionary(a => a.Key) : [];
        var max = Math.Max(1, totals.Count == 0 ? 1 : totals.Values.Max(t => t.In + t.Out));
        foreach (var row in _rows.Values)
        {
            var (bytesIn, bytesOut) = totals.GetValueOrDefault(row.Key);
            row.In = bytesIn;
            row.Out = bytesOut;
            row.Fraction = (bytesIn + bytesOut) / (double)max;
            var rate = last.GetValueOrDefault(row.Key);
            row.InRate = rate?.In ?? 0;
            row.OutRate = rate?.Out ?? 0;
        }
    }

    private async Task RefreshHostsAsync()
    {
        var response = await App.Service.SendAsync(new Request { Op = Ops.Connections });
        if (response.Connections is not { } connections)
            return;
        var byApp = connections
            .GroupBy(c => c.AppKey)
            .ToDictionary(g => g.Key, g => g
                .GroupBy(c => c.Domain ?? c.Ip)
                .Select(h => (Name: h.Key, Country: h.First().Country, Bytes: h.Sum(c => c.In + c.Out)))
                .OrderByDescending(h => h.Bytes)
                .Select(h => (h.Name, h.Country))
                .ToList());
        foreach (var row in _rows.Values)
            row.SetHosts(byApp.GetValueOrDefault(row.Key) ?? []);
    }

    private void Rebuild()
    {
        foreach (var app in App.Live.Apps.Values)
        {
            if (!_rows.TryGetValue(app.Key, out var existing))
                _rows[app.Key] = new FirewallRowVm(app) { FirewallOn = _state?.Enabled ?? true };
            else if (!existing.Busy)
                existing.Mode = app.Mode;
        }
        UpdateTraffic();

        var search = SearchBox.Text.Trim();
        var matches = _rows.Values
            .Where(r => search.Length == 0
                        || r.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                        || (r.Path?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false)
                        || (r.Host?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false))
            .ToList();

        var desired = new List<object>();
        foreach (var group in new[] { AppsGroup, SystemGroup, UninstalledGroup })
        {
            var header = _groups[group];
            var members = matches.Where(r => r.Group == group).ToList();
            header.Count = members.Count;
            if (members.Count == 0)
                continue;
            desired.Add(header);
            if (!header.Expanded && search.Length == 0)
                continue;

            if (AppsList.IsMouseOver && !_searchChanged)
            {
                // Keep rows still under the pointer; only append newly seen apps.
                var shown = _visible.OfType<FirewallRowVm>().Where(r => r.Group == group).ToList();
                var shownSet = new HashSet<FirewallRowVm>(shown);
                desired.AddRange(shown.Where(members.Contains));
                desired.AddRange(members.Where(r => !shownSet.Contains(r)));
            }
            else
            {
                desired.AddRange(members
                    .OrderByDescending(r => r.InRate + r.OutRate)
                    .ThenByDescending(r => r.Total)
                    .ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase));
            }
        }
        _searchChanged = false;
        SyncOrder(_visible, desired);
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

    private void AppsList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is FrameworkElement { DataContext: FirewallGroupVm group })
        {
            group.Expanded = !group.Expanded;
            _searchChanged = true;
            Rebuild();
        }
    }

    // ---- Allowed / Blocked pills ----

    private void InPill_Click(object sender, RoutedEventArgs e) => ShowPillMenu(sender, incoming: true);

    private void OutPill_Click(object sender, RoutedEventArgs e) => ShowPillMenu(sender, incoming: false);

    private void ShowPillMenu(object sender, bool incoming)
    {
        if (sender is not Button { DataContext: FirewallRowVm row } button)
            return;
        var current = incoming ? row.InState : row.OutState;
        var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom, VerticalOffset = 4 };
        foreach (var (state, label) in new[] { ("Allowed", "Allowed"), ("Blocked", "Blocked"), ("Local", "Local network only") })
        {
            var item = new MenuItem { Header = label, IsChecked = state == current };
            item.Click += (_, _) => _ = SetStateAsync(row, incoming, state);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    /// <summary>Combines the chosen state for one direction with the other direction's state into an app mode.</summary>
    private static int Compose(string inState, string outState) => (inState, outState) switch
    {
        ("Local", _) or (_, "Local") => AppModes.LocalOnly,
        ("Blocked", "Blocked") => AppModes.Block,
        ("Blocked", _) => AppModes.BlockInbound,
        (_, "Blocked") => AppModes.BlockOutbound,
        _ => AppModes.Allow,
    };

    private async Task SetStateAsync(FirewallRowVm row, bool incoming, string state)
    {
        var inState = incoming ? state : row.InState;
        var outState = incoming ? row.OutState : state;
        // Local network only covers both directions; leaving it in one direction allows the other.
        if (row.Mode == AppModes.LocalOnly && state != "Local")
        {
            if (incoming)
                outState = "Allowed";
            else
                inState = "Allowed";
        }
        var mode = Compose(inState, outState);
        if (mode == row.Mode || row.Busy)
            return;

        row.Busy = true;
        try
        {
            var response = await App.Service.SendAsync(new Request { Op = Ops.SetAppMode, AppKey = row.Key, Mode = mode });
            if (!response.Ok)
            {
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
