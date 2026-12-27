using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using NetMonitor.App.Infrastructure;
using NetMonitor.App.Views;

namespace NetMonitor.App;

public partial class MainWindow : Window
{
    private const string ProjectUrl = "https://github.com/NitroXander/Net-Monitor";

    private readonly Dictionary<RadioButton, Func<UserControl>> _factories;
    private readonly Dictionary<RadioButton, UserControl> _pages = new();
    private IPage? _activePage;

    public MainWindow()
    {
        InitializeComponent();
        ThemeManager.ApplyWindowEffects(this);
        Icon = AppIcon.Image;
        LogoImage.Source = AppIcon.Image;

        _factories = new()
        {
            [NavTraffic] = () => new GraphView(),
            [NavProtect] = () => new FirewallView(),
            [NavLog] = () => new AlertsView(),
            [NavScanner] = () => new ThingsView(),
            [NavHardware] = () => new HardwareView(),
        };

        App.Live.Updated += OnLiveUpdated;
        AlertState.Changed += UpdateBadges;
        DeviceState.Changed += UpdateBadges;
        Closed += (_, _) =>
        {
            App.Live.Updated -= OnLiveUpdated;
            AlertState.Changed -= UpdateBadges;
            DeviceState.Changed -= UpdateBadges;
            _activePage?.Deactivate();
        };
        StateChanged += (_, _) =>
        {
            // A maximized WindowChrome window overhangs the screen by the resize border.
            Root.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
            MaximizeButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        };

        UpdateBadges();
        NavTraffic.IsChecked = true;
    }

    /// <summary>Switches to a tab by its position: 0 Traffic Monitor, 1 Protect, 2 Log Analysis, 3 Network Scanner, 4 Hardware.</summary>
    public void ShowTab(int index)
    {
        var tabs = new[] { NavTraffic, NavProtect, NavLog, NavScanner, NavHardware };
        tabs[Math.Clamp(index, 0, tabs.Length - 1)].IsChecked = true;
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton nav || _factories is null)
            return;

        _activePage?.Deactivate();
        if (!_pages.TryGetValue(nav, out var page))
            _pages[nav] = page = _factories[nav]();
        PageHost.Content = page;
        _activePage = page as IPage;
        _activePage?.Activate();
    }

    private void UpdateBadges()
    {
        AlertBadge.Visibility = AlertState.Unread > 0 ? Visibility.Visible : Visibility.Collapsed;
        AlertBadgeText.Text = AlertState.Unread > 99 ? "99+" : AlertState.Unread.ToString();
        DeviceCount.Text = DeviceState.Count > 0 ? DeviceState.Count.ToString() : "";
    }

    private void Menu_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = MenuButton,
            Placement = PlacementMode.Bottom,
            VerticalOffset = 6,
        };
        menu.Items.Add(Item("Hide NetMonitor", "\uE73F", Close));
        menu.Items.Add(Item("Show Mini Viewer", "\uE9D9", () => App.ShowMiniViewer()));
        var meter = Item("Show speed on taskbar", "\uEC27", () => TaskbarMeter.Enabled = !TaskbarMeter.IsShown);
        meter.IsChecked = TaskbarMeter.IsShown;
        menu.Items.Add(meter);
        menu.Items.Add(new Separator());

        var themes = Item("Themes", "\uE790", null);
        foreach (var (theme, label) in new[]
                 {
                     (AppTheme.Daylight, "Daylight"), (AppTheme.Light, "Light glass"), (AppTheme.Dark, "Dark"), (AppTheme.System, "Same as Windows"),
                 })
        {
            var item = new MenuItem { Header = label, IsChecked = ThemeManager.Selected == theme };
            item.Click += (_, _) => ThemeManager.Apply(theme);
            themes.Items.Add(item);
        }
        menu.Items.Add(themes);
        menu.Items.Add(Item("Settings", "\uE713", () => SettingsWindow.Show(this)));
        menu.Items.Add(Item("Check for updates", "\uE895", () => UpdateDialog.ShowCheck(this)));
        var snooze = Item(AlertState.Snoozed ? $"Snooze alerts (until {AlertState.SnoozedUntil:t})" : "Snooze alerts for 1 hour", "\uE708", () =>
            AlertState.SnoozedUntil = AlertState.Snoozed ? default : DateTime.Now.AddHours(1));
        snooze.IsChecked = AlertState.Snoozed;
        menu.Items.Add(snooze);
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Help and source code", "\uE897", () => Process.Start(new ProcessStartInfo(ProjectUrl) { UseShellExecute = true })));
        menu.Items.Add(Item("About", "\uE946", () => SettingsWindow.Show(this, SettingsWindow.AboutPage)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Exit", "\uE711", () => ((App)Application.Current).ExitApplication()));
        menu.IsOpen = true;
    }

    private static MenuItem Item(string header, string glyph, Action? click)
    {
        var item = new MenuItem
        {
            Header = header,
            Icon = new TextBlock { Text = glyph, Style = (Style)Application.Current.FindResource("Icon"), FontSize = 15 },
        };
        if (click is not null)
            item.Click += (_, _) => click();
        return item;
    }

    private void OnLiveUpdated()
    {
        var live = App.Live;
        if (!live.Connected)
        {
            BannerText.Text = ServiceClient.NotRunningMessage + " Install it as a Windows service (recommended) or run it once in a console window.";
            InstallButton.Visibility = Visibility.Visible;
            ConsoleButton.Visibility = Visibility.Visible;
            Banner.Visibility = Visibility.Visible;
        }
        else if (live.CaptureError is { } error)
        {
            BannerText.Text = "Network capture is unavailable: " + error;
            InstallButton.Visibility = Visibility.Collapsed;
            ConsoleButton.Visibility = Visibility.Collapsed;
            Banner.Visibility = Visibility.Visible;
        }
        else
        {
            Banner.Visibility = Visibility.Collapsed;
        }
    }

    private void InstallService_Click(object sender, RoutedEventArgs e)
    {
        if (ServiceControl.RunElevated("--install", wait: true) is { } error)
            MessageBox.Show(this, error, "NetMonitor", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void RunConsole_Click(object sender, RoutedEventArgs e)
    {
        if (ServiceControl.RunElevated("--console", wait: false) is { } error)
            MessageBox.Show(this, error, "NetMonitor", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
