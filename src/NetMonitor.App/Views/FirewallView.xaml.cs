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

/// <summary>One remote host in an app's expanded details on the Protect tab.</summary>
public sealed class HostDetailVm(UsageRow row, double fraction, bool active)
{
    private const double MaxBar = 120;

    public string Name { get; } = row.Name;
    public string Ip { get; } = row.Key.Split('\n')[0];
    public string Tip { get; } = (row.Name == row.Key ? row.Key : $"{row.Name}\n{row.Key}") + "\nRight-click for host details";
    public string? Country { get; } = row.Country;
    public Visibility CountryVisibility => string.IsNullOrEmpty(Country) ? Visibility.Collapsed : Visibility.Visible;
    public Visibility ActiveVisibility { get; } = active ? Visibility.Visible : Visibility.Collapsed;
    public string InText { get; } = ByteFormat.Size(row.In);
    public string OutText { get; } = ByteFormat.Size(row.Out);
    public double InBarWidth { get; } = row.In + row.Out == 0 ? 0 : Math.Max(2, fraction * MaxBar) * row.In / (row.In + row.Out);
    public double OutBarWidth { get; } = row.In + row.Out == 0 ? 0 : Math.Max(2, fraction * MaxBar) * row.Out / (row.In + row.Out);
}

public sealed class FirewallRowVm : ObservableObject
{
    private bool _expanded;
    private long _detailSeconds = 86400;
    private string _detailSummary = "Loading\u2026";
    private List<HostDetailVm> _details = [];

    public bool Expanded
    {
        get => _expanded;
        set
        {
            if (Set(ref _expanded, value))
                Raise(nameof(DetailsVisibility));
        }
    }

    public sealed record Period(long Seconds, string Label)
    {
        public override string ToString() => Label;
    }

    public static IReadOnlyList<Period> Periods { get; } =
    [
        new(3600, "Last hour"),
        new(86400, "Last 24 hours"),
        new(7 * 86400, "Last 7 days"),
        new(30 * 86400, "Last 30 days"),
    ];

    public Visibility DetailsVisibility => _expanded ? Visibility.Visible : Visibility.Collapsed;
    public long DetailSeconds { get => _detailSeconds; set => Set(ref _detailSeconds, value); }
    public string DetailSummary { get => _detailSummary; set => Set(ref _detailSummary, value); }
    public List<HostDetailVm> Details { get => _details; set => Set(ref _details, value); }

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
        Info = app;
    }

    /// <summary>Latest details from the service: temporary rule, incognito, file signer and VirusTotal result.</summary>
    public AppInfo Info
    {
        get;
        set
        {
            field = value;
            Raise(nameof(TempText));
            Raise(nameof(TempVisibility));
            Raise(nameof(VtText));
            Raise(nameof(VtTip));
            Raise(nameof(VtBrush));
            Raise(nameof(VtVisibility));
            Raise(nameof(IncognitoVisibility));
            RaiseLimits();
        }
    } = null!;

    public bool IsTemporary => Info.TempUntil != 0;

    public string TempText => Info.TempUntil switch
    {
        0 => "",
        < 0 => "Until restart",
        var until => (until - DateTimeOffset.UtcNow.ToUnixTimeSeconds()) switch
        {
            < 60 => "<1 min left",
            < 3600 and var s => $"{s / 60} min left",
            var s => $"{s / 3600} h {s % 3600 / 60} min left",
        },
    };

    public Visibility TempVisibility => IsTemporary ? Visibility.Visible : Visibility.Collapsed;
    public Visibility IncognitoVisibility => Info.Incognito ? Visibility.Visible : Visibility.Collapsed;

    public string VtText => Info.VtMalicious switch
    {
        { } bad when Info.VtTotal > 0 => $"VT {bad}/{Info.VtTotal}",
        _ => Info.VtNote is { } note && note.StartsWith("Checking", StringComparison.Ordinal) ? "VT \u2026" : Info.VtNote is null ? "" : "VT ?",
    };

    public string? VtTip
    {
        get
        {
            var lines = new List<string>();
            if (Info.VtMalicious is { } bad && Info.VtTotal > 0)
                lines.Add($"VirusTotal: {bad} of {Info.VtTotal} antivirus engines flag this file" +
                          (Info.VtCheckedAt > 0 ? $" (checked {DateTimeOffset.FromUnixTimeSeconds(Info.VtCheckedAt).LocalDateTime:g})" : ""));
            if (Info.VtNote is { } note)
                lines.Add(note);
            lines.Add(Info.Signer is { } signer ? $"Signed by {signer}" : Info.Sha256 is null ? "File not checked yet" : "Not signed");
            if (Info.Sha256 is { } sha)
                lines.Add("SHA-256 " + sha);
            return string.Join("\n", lines);
        }
    }

    public System.Windows.Media.Brush VtBrush => (System.Windows.Media.Brush)Application.Current.FindResource(Info.VtMalicious switch
    {
        null => "SubTextBrush",
        0 => "OkBrush",
        < 3 => "InBrush",
        _ => "DangerBrush",
    });

    public Visibility VtVisibility => VtText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public void RefreshTemp() => Raise(nameof(TempText));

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

    /// <summary>"Allowed", "Blocked", "Local" or "Limited" for each direction.</summary>
    public string InState => _mode switch
    {
        AppModes.Block or AppModes.BlockInbound => "Blocked",
        AppModes.LocalOnly => "Local",
        _ => Info.RateIn > 0 ? "Limited" : "Allowed",
    };
    public string OutState => _mode switch
    {
        AppModes.Block or AppModes.BlockOutbound => "Blocked",
        AppModes.LocalOnly => "Local",
        _ => Info.RateOut > 0 ? "Limited" : "Allowed",
    };
    public string InLimitText => Info.RateIn > 0 ? RateFormat.Format(Info.RateIn) : "";
    public string OutLimitText => Info.RateOut > 0 ? RateFormat.Format(Info.RateOut) : "";
    public string InTip => Info.RateIn > 0 ? $"Incoming connections: download limited to {InLimitText}" : "Incoming connections";
    public string OutTip => Info.RateOut > 0 ? $"Outgoing connections: upload limited to {OutLimitText}" : "Outgoing connections";

    public void SetLimit(bool incoming, long bits)
    {
        if (incoming)
            Info.RateIn = bits;
        else
            Info.RateOut = bits;
        if (App.Live.GetApp(Key) is { } live)
        {
            if (incoming)
                live.RateIn = bits;
            else
                live.RateOut = bits;
        }
        RaiseLimits();
    }

    private void RaiseLimits()
    {
        Raise(nameof(InState));
        Raise(nameof(OutState));
        Raise(nameof(InLimitText));
        Raise(nameof(OutLimitText));
        Raise(nameof(InTip));
        Raise(nameof(OutTip));
    }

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
    private Dictionary<string, HashSet<string>> _activeHosts = new();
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
        if (_tick % 10 == 0)
            _ = RefreshAppsAsync();
    }

    private async Task RefreshAppsAsync()
    {
        await App.Live.RefreshAppsAsync();
        Rebuild();
        foreach (var row in _rows.Values.Where(r => r.IsTemporary))
            row.RefreshTemp();
        foreach (var row in _rows.Values.Where(r => r.Expanded))
            await LoadDetailsAsync(row);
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
        if (_state.Network is { } network)
        {
            var active = _state.ActiveProfile;
            var automatic = _state.AutoProfile == active;
            var auto = new MenuItem
            {
                Header = $"Use \"{active}\" automatically on {network}",
                IsCheckable = true,
                IsChecked = automatic,
                ToolTip = automatic
                    ? "NetMonitor switches to this profile whenever the PC joins this network."
                    : _state.AutoProfile is { } other
                        ? $"This network currently switches to \"{other}\"."
                        : "Switch to this profile whenever the PC joins this network.",
            };
            auto.Click += (_, _) => _ = ChangeAsync(new FirewallChange { AutoProfile = automatic ? "" : active });
            menu.Items.Add(auto);
            menu.Items.Add(new Separator());
        }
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
        _activeHosts = connections
            .Where(c => c.Active)
            .GroupBy(c => c.AppKey)
            .ToDictionary(g => g.Key, g => g.Select(c => c.Ip).ToHashSet());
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
            {
                var row = new FirewallRowVm(app) { FirewallOn = _state?.Enabled ?? true };
                row.PropertyChanged += OnRowPropertyChanged;
                _rows[app.Key] = row;
            }
            else if (!existing.Busy)
            {
                existing.Mode = app.Mode;
                if (!ReferenceEquals(existing.Info, app))
                    existing.Info = app;
            }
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
        else if (e.OriginalSource is DependencyObject source && RowClicked(source) is { } row)
        {
            row.Expanded = !row.Expanded;
            if (row.Expanded)
                _ = LoadDetailsAsync(row);
        }
    }

    /// <summary>The row whose summary line was clicked, ignoring its pills and its open details panel.</summary>
    private static FirewallRowVm? RowClicked(DependencyObject source)
    {
        for (var node = source; node is not null and not ListBoxItem; node = System.Windows.Media.VisualTreeHelper.GetParent(node))
        {
            if (node is ButtonBase or ComboBox or Border { Tag: "details" })
                return null;
            if (node is not System.Windows.Media.Visual and not System.Windows.Media.Media3D.Visual3D)
                return null;
        }
        return (source as FrameworkElement)?.DataContext as FirewallRowVm
               ?? (source as FrameworkContentElement)?.DataContext as FirewallRowVm;
    }

    private void OnRowPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (sender is FirewallRowVm { Expanded: true } row && e.PropertyName == nameof(FirewallRowVm.DetailSeconds))
            _ = LoadDetailsAsync(row);
    }

    /// <summary>Fills an expanded row with every host the app exchanged data with in the chosen period.</summary>
    private async Task LoadDetailsAsync(FirewallRowVm row)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var seconds = row.DetailSeconds;
        var response = await App.Service.SendAsync(new Request { Op = Ops.HostUsage, From = now - seconds, To = now + 60, AppKey = row.Key });
        if (row.DetailSeconds != seconds)
            return;
        if (response.Usage is not { } rows)
        {
            row.DetailSummary = response.Error ?? "The service isn't running.";
            row.Details = [];
            return;
        }
        var connected = _activeHosts.GetValueOrDefault(row.Key) ?? [];
        // One line per name: a domain served from several addresses is merged; the tooltip lists the addresses.
        var hosts = rows
            .GroupBy(h => h.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Row: new UsageRow
            {
                Name = g.Key,
                Key = string.Join("\n", g.Select(h => h.Key).Take(8)) + (g.Count() > 8 ? $"\n+{g.Count() - 8} more" : ""),
                Country = g.First().Country,
                In = g.Sum(h => h.In),
                Out = g.Sum(h => h.Out),
            }, Active: g.Any(h => connected.Contains(h.Key))))
            .OrderByDescending(h => h.Row.In + h.Row.Out)
            .ToList();
        var max = Math.Max(1, hosts.Count == 0 ? 1 : hosts.Max(h => h.Row.In + h.Row.Out));
        row.Details = [.. hosts.Select(h => new HostDetailVm(h.Row, (h.Row.In + h.Row.Out) / (double)max, h.Active))];
        var totalIn = rows.Sum(h => h.In);
        var totalOut = rows.Sum(h => h.Out);
        row.DetailSummary = hosts.Count == 0
            ? "No traffic in this period" + (row.Info.Incognito ? " (incognito apps aren't recorded)" : "")
            : $"{hosts.Count} {(hosts.Count == 1 ? "host" : "hosts")} \u00b7 \u2193 {ByteFormat.Size(totalIn)} \u00b7 \u2191 {ByteFormat.Size(totalOut)}" +
              (rows.Count >= 500 ? " (top 500 addresses)" : "");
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
        var limit = new MenuItem
        {
            Header = current == "Limited" ? $"Rate limit: {(incoming ? row.InLimitText : row.OutLimitText)}\u2026" : "Rate limit\u2026",
            IsChecked = current == "Limited",
        };
        limit.Click += (_, _) => Dispatcher.BeginInvoke(() => _ = SetRateLimitAsync(row, incoming));
        menu.Items.Add(limit);
        menu.IsOpen = true;
    }

    private async Task SetRateLimitAsync(FirewallRowVm row, bool incoming)
    {
        if (row.Busy)
            return;
        var current = incoming ? row.Info.RateIn : row.Info.RateOut;
        if (RateLimitDialog.Ask(Window.GetWindow(this), row.Name, incoming, current) is not { } choice)
            return;

        row.Busy = true;
        try
        {
            bool[] directions = choice.Both ? [incoming, !incoming] : [incoming];
            foreach (var direction in directions)
            {
                // Lifting a block or local-only rule in this direction makes the limit take effect.
                var inState = row.InState;
                var outState = row.OutState;
                if (row.Mode == AppModes.LocalOnly)
                    inState = outState = "Allowed";
                else if (direction)
                    inState = "Allowed";
                else
                    outState = "Allowed";
                var mode = Compose(inState, outState);
                var response = await App.Service.SendAsync(new Request
                {
                    Op = Ops.SetRateLimit,
                    AppKey = row.Key,
                    Flag = direction,
                    RateBits = choice.Bits,
                    LimitMode = mode != row.Mode ? mode : null,
                });
                if (!response.Ok)
                {
                    MessageBox.Show(Window.GetWindow(this)!, response.Error, "NetMonitor", MessageBoxButton.OK, MessageBoxImage.Warning);
                    break;
                }
                row.Mode = mode;
                if (App.Live.GetApp(row.Key) is { } info)
                {
                    info.Mode = mode;
                    info.Blocked = mode == AppModes.Block;
                }
                row.SetLimit(direction, choice.Bits);
            }
        }
        finally
        {
            row.Busy = false;
        }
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
        var clearIn = (incoming || state == "Local" || row.Mode == AppModes.LocalOnly) && row.Info.RateIn > 0;
        var clearOut = (!incoming || state == "Local" || row.Mode == AppModes.LocalOnly) && row.Info.RateOut > 0;
        if ((mode == row.Mode && !clearIn && !clearOut) || row.Busy)
            return;

        row.Busy = true;
        try
        {
            if (mode != row.Mode)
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
            foreach (var direction in new[] { true, false })
            {
                if (!(direction ? clearIn : clearOut))
                    continue;
                var cleared = await App.Service.SendAsync(new Request { Op = Ops.SetRateLimit, AppKey = row.Key, Flag = direction, RateBits = 0 });
                if (!cleared.Ok)
                {
                    MessageBox.Show(Window.GetWindow(this)!, cleared.Error, "NetMonitor", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                row.SetLimit(direction, 0);
            }
        }
        finally
        {
            row.Busy = false;
        }
    }

    // ---- Row menu: temporary rules, VirusTotal, incognito ----

    private void AppsList_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is FrameworkElement { DataContext: HostDetailVm host })
        {
            e.Handled = true;
            var hostMenu = new ContextMenu { PlacementTarget = AppsList, Placement = PlacementMode.MousePoint };
            var details = new MenuItem { Header = "Host details\u2026", Icon = Glyph("\uE946") };
            details.Click += (_, _) => HostInfoWindow.Show(Window.GetWindow(this), host.Name == host.Ip ? null : host.Name, host.Ip, host.Country);
            var copy = new MenuItem { Header = host.Name == host.Ip ? "Copy address" : "Copy name", Icon = Glyph("\uE8C8") };
            copy.Click += (_, _) => Clipboard.SetText(host.Name);
            hostMenu.Items.Add(details);
            hostMenu.Items.Add(copy);
            hostMenu.IsOpen = true;
            return;
        }
        if (e.OriginalSource is not FrameworkElement { DataContext: FirewallRowVm row })
            return;
        e.Handled = true;
        var menu = new ContextMenu { PlacementTarget = AppsList, Placement = PlacementMode.MousePoint };
        var canChange = row.CanChange;

        void AddTemp(string header, int mode, int seconds)
        {
            var item = new MenuItem { Header = header, IsEnabled = canChange };
            item.Click += (_, _) => _ = SetModeAsync(row, mode, seconds);
            menu.Items.Add(item);
        }

        if (row.Mode != AppModes.Block)
        {
            AddTemp("Block for 1 hour", AppModes.Block, 3600);
            AddTemp("Block for 8 hours", AppModes.Block, 8 * 3600);
            AddTemp("Block until restart", AppModes.Block, -1);
        }
        if (row.Mode != AppModes.Allow)
        {
            AddTemp("Allow for 1 hour", AppModes.Allow, 3600);
            AddTemp("Allow for 8 hours", AppModes.Allow, 8 * 3600);
            AddTemp("Allow until restart", AppModes.Allow, -1);
        }
        if (row.IsTemporary)
        {
            var keep = new MenuItem { Header = "Keep this rule permanently", IsEnabled = canChange };
            keep.Click += (_, _) => _ = SetModeAsync(row, row.Mode, 0);
            menu.Items.Add(keep);
        }
        menu.Items.Add(new Separator());

        var vt = new MenuItem { Header = "Check with VirusTotal", Icon = Glyph("\uE721"), IsEnabled = row.Path is not null && File.Exists(row.Path) };
        vt.Click += async (_, _) =>
        {
            await App.Service.SendAsync(new Request { Op = Ops.CheckVirusTotal, AppKey = row.Key });
            await RefreshAppsAsync();
        };
        menu.Items.Add(vt);

        var incognito = new MenuItem
        {
            Header = row.Info.Incognito ? "Show in history again" : "Hide from history (incognito)\u2026",
            Icon = Glyph("\uE727"),
        };
        incognito.Click += async (_, _) =>
        {
            var on = !row.Info.Incognito;
            if (on && MessageBox.Show(Window.GetWindow(this)!,
                    $"Stop recording {row.Name}'s network history?\n\nIts past usage and connections are deleted, and from now on its traffic only " +
                    "counts toward the totals. The firewall still applies to it.",
                    "NetMonitor", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
                return;
            await App.Service.SendAsync(new Request { Op = Ops.SetIncognito, AppKey = row.Key, Flag = on });
            await RefreshAppsAsync();
        };
        menu.Items.Add(incognito);

        if (row.Path is { } path && File.Exists(path))
        {
            var open = new MenuItem { Header = "Open file location", Icon = Glyph("\uE838") };
            open.Click += (_, _) => System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{path}\"");
            menu.Items.Add(open);
        }
        menu.IsOpen = true;
    }

    private async Task SetModeAsync(FirewallRowVm row, int mode, int seconds)
    {
        if (row.Busy)
            return;
        row.Busy = true;
        try
        {
            var response = await App.Service.SendAsync(new Request { Op = Ops.SetAppMode, AppKey = row.Key, Mode = mode, Seconds = seconds });
            if (!response.Ok)
            {
                MessageBox.Show(Window.GetWindow(this)!, response.Error, "NetMonitor", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            row.Mode = mode;
        }
        finally
        {
            row.Busy = false;
        }
        await RefreshAppsAsync();
    }

    private void Blocked_Click(object sender, RoutedEventArgs e) =>
        new BlockedWindow { Owner = Window.GetWindow(this) }.Show();

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _searchChanged = true;
        if (IsLoaded)
            Rebuild();
    }
}
