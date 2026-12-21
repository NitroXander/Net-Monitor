using System.Windows;
using System.Windows.Controls;
using NetMonitor.App.Infrastructure;
using NetMonitor.App.Views;

namespace NetMonitor.App;

public partial class MainWindow : Window
{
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
            [NavGraph] = () => new GraphView(),
            [NavFirewall] = () => new FirewallView(),
            [NavConnections] = () => new ConnectionsView(),
            [NavUsage] = () => new UsageView(),
            [NavThings] = () => new ThingsView(),
            [NavAlerts] = () => new AlertsView(),
            [NavSettings] = () => new SettingsView(),
        };

        App.Live.Updated += OnLiveUpdated;
        Closed += (_, _) =>
        {
            App.Live.Updated -= OnLiveUpdated;
            _activePage?.Deactivate();
        };
        StateChanged += (_, _) =>
        {
            // A maximized WindowChrome window overhangs the screen by the resize border.
            Root.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
            MaximizeButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        };

        NavGraph.IsChecked = true;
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
