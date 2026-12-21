using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using NetMonitor.App.Controls;
using NetMonitor.App.Infrastructure;
using NetMonitor.Core;

namespace NetMonitor.App;

/// <summary>Settings dialog: changes are applied with OK. Theme and transparency preview live and are reverted on Cancel.</summary>
public partial class SettingsWindow : Window
{
    public const string AboutPage = "About";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "NetMonitor";
    private const string ProjectUrl = "https://github.com/NitroXander/Net-Monitor";

    private static SettingsWindow? s_open;

    private readonly AppTheme _originalTheme = ThemeManager.Selected;
    private readonly int _originalTransparency = ThemeManager.Transparency;
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private ServiceSettings? _settings;
    private List<string> _countries = [];
    private bool _accepted;
    private bool _ready;

    public sealed record CountryItem(string Code, string Name);

    private SettingsWindow()
    {
        InitializeComponent();
        _statusTimer.Tick += async (_, _) => await RefreshProtectionAsync();
        CountryPicker.ItemsSource = WorldData.Countries
            .Where(c => c.Key.Length == 2)
            .Select(c => new CountryItem(c.Key, c.Value.Name))
            .OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        CountryPicker.DisplayMemberPath = nameof(CountryItem.Name);
        foreach (var button in ThemeButtons.Children.OfType<RadioButton>())
            button.IsChecked = (string)button.Tag == ThemeManager.Selected.ToString();
        TransparencySlider.Value = ThemeManager.Transparency;
        TransparencyText.Text = $"{ThemeManager.Transparency}%";
        ShowLocation.IsChecked = HomeLocation.Enabled;
        using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
            StartWithWindows.IsChecked = key?.GetValue(RunValue) is not null;
        AboutText.Text = $"NetMonitor {typeof(App).Assembly.GetName().Version?.ToString(3)}: an open-source network monitor and firewall for Windows.\n" +
                         $".NET {Environment.Version}, UI memory: {Environment.WorkingSet / 1048576} MB";
        ThemeManager.ApplyWindowEffects(this);
        Icon = AppIcon.Image;
        TitleIcon.Source = AppIcon.Image;
        StateChanged += (_, _) =>
        {
            // A maximized WindowChrome window overhangs the screen by the resize border.
            Root.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
            MaximizeButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        };
        ThemeManager.Changed += OnThemeChanged;
        Closed += (_, _) => ThemeManager.Changed -= OnThemeChanged;
        Loaded += async (_, _) =>
        {
            _ready = true;
            await LoadServiceSettingsAsync();
        };
    }

    private void OnThemeChanged() => ThemeManager.ApplyWindowEffects(this);

    // Settings has no taskbar button of its own, so minimizing takes the main window (and this one) down together.
    private void Minimize_Click(object sender, RoutedEventArgs e)
    {
        if (Owner is { } owner)
            owner.WindowState = WindowState.Minimized;
        else
            WindowState = WindowState.Minimized;
    }

    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    public static void Show(Window? owner, string? page = null)
    {
        if (s_open is null)
        {
            s_open = new SettingsWindow();
            if (owner is { IsVisible: true })
                s_open.Owner = owner;
            else
                s_open.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            s_open.Closed += (_, _) => s_open = null;
        }
        s_open.SelectPage(page ?? "General");
        s_open.Show();
        s_open.Activate();
    }

    private void SelectPage(string page) =>
        Nav.SelectedItem = Nav.Items.Cast<ListBoxItem>().FirstOrDefault(i => (string)i.Tag == page) ?? Nav.Items[0];

    private void Nav_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Nav.SelectedItem is not ListBoxItem { Tag: string page })
            return;
        var pages = new Dictionary<string, FrameworkElement>
        {
            ["General"] = GeneralPage, ["Appearance"] = AppearancePage, ["Alerts"] = AlertsPage, ["Protect"] = ProtectPage,
            ["DataPlan"] = DataPlanPage, ["Service"] = ServicePage, [AboutPage] = AboutPanel,
        };
        foreach (var (name, element) in pages)
            element.Visibility = name == page ? Visibility.Visible : Visibility.Collapsed;
        PageScroll.ScrollToTop();
    }

    private async Task LoadServiceSettingsAsync()
    {
        var response = await App.Service.SendAsync(new Request { Op = Ops.GetSettings });
        _settings = response.Settings;
        var connected = _settings is not null;
        foreach (var control in new Control[]
                 {
                     AlertNewApp, AlertIdleUpload, AlertUnusual, AlertSystemChanges, AlertDnsBypass, Retention,
                     DailyLimit, MonthlyLimit, BlockAds, BlockMalware, BlockedDomainsBox, CountryPicker, AddCountryButton,
                     AlertNewDevice, AlertNetworkChanges, AlertAppChanges, LogBlocked, VirusTotalKey, RemoveVirusTotalKey, VirusTotalAuto,
                     SetPasswordButton, RemovePasswordButton,
                 })
            control.IsEnabled = connected;
        ShowPassword();
        ServiceStatus.Text = connected
            ? "The NetMonitor service is running and recording network usage."
            : ServiceClient.NotRunningMessage + " Install it so monitoring runs in the background even when this window is closed.";
        if (_settings is null)
            return;

        AlertNewApp.IsChecked = _settings.AlertOnNewApp;
        AlertIdleUpload.IsChecked = _settings.AlertIdleUpload;
        AlertUnusual.IsChecked = _settings.AlertUnusualTraffic;
        AlertSystemChanges.IsChecked = _settings.AlertSystemChanges;
        AlertDnsBypass.IsChecked = _settings.AlertDnsBypass;
        AlertNewDevice.IsChecked = _settings.AlertNewDevice;
        AlertNetworkChanges.IsChecked = _settings.AlertNetworkChanges;
        AlertAppChanges.IsChecked = _settings.AlertAppChanges;
        LogBlocked.IsChecked = _settings.LogBlocked;
        VirusTotalAuto.IsChecked = _settings.VirusTotalAuto;
        ShowVirusTotalKey();
        BlockAds.IsChecked = _settings.BlockAds;
        BlockMalware.IsChecked = _settings.BlockMalware;
        BlockedDomainsBox.Text = string.Join(Environment.NewLine, _settings.BlockedDomains);
        _countries = [.. _settings.BlockedCountries];
        ShowCountries();
        Retention.SelectedItem = Retention.Items.Cast<ComboBoxItem>()
            .OrderBy(i => Math.Abs(int.Parse((string)i.Tag) - _settings.RetentionDays))
            .First();
        DailyLimit.Text = FormatGb(_settings.DailyLimitMb);
        MonthlyLimit.Text = FormatGb(_settings.MonthlyLimitMb);
        await RefreshDataUsageAsync();
        await RefreshProtectionAsync();
        _statusTimer.Start();
    }

    private void ShowCountries() =>
        BlockedCountriesList.ItemsSource = _countries
            .Select(code => new CountryItem(code, WorldData.CountryName(code)))
            .OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

    private async Task RefreshProtectionAsync()
    {
        var status = (await App.Service.SendAsync(new Request { Op = Ops.Protection })).Protection;
        if (status is null || _settings is null)
        {
            BlockStatus.Text = CountryStatus.Text = "";
            return;
        }
        var listsOn = _settings.BlockAds || _settings.BlockMalware || _settings.BlockedDomains.Count > 0;
        BlockStatus.Text = status.ListsBusy ? "Updating block list…"
            : status.ListsError is { } listsError ? listsError
            : listsOn && status.ListsUpdatedAt > 0 ? $"{status.BlockedDomains:N0} domains blocked."
            : "";
        CountryStatus.Text = status.CountriesBusy ? "Applying country rules…"
            : status.CountriesError is { } countryError ? countryError
            : _settings.BlockedCountries.Count > 0 ? $"{status.CountryRanges:N0} address ranges blocked."
            : "";
        CountryStatus.Margin = CountryStatus.Text.Length > 0 ? new Thickness(0, 0, 0, 4) : new Thickness(0);
    }

    private async Task RefreshDataUsageAsync()
    {
        var response = await App.Service.SendAsync(new Request { Op = Ops.DataUsage });
        if (response.DataUsage is not { } usage || _settings is null)
            return;
        TodayUsage.Text = Describe("Today", usage.Today, _settings.DailyLimitMb);
        MonthUsage.Text = Describe("This month", usage.Month, _settings.MonthlyLimitMb);
        await RefreshNetworkUsageAsync();

        static string Describe(string label, long used, long limitMb) => limitMb > 0
            ? $"{label}: {ByteFormat.Size(used)} of {ByteFormat.Size(limitMb * 1024 * 1024)} ({Math.Min(999, used * 100 / (limitMb * 1024 * 1024))}%)"
            : $"{label}: {ByteFormat.Size(used)}";
    }

    public sealed record NetworkUsageItem(string Name, string InText, string OutText, string TotalText, Visibility CurrentVisibility);

    private async Task RefreshNetworkUsageAsync()
    {
        var today = DateTime.Today;
        var from = (NetworkPeriod.SelectedItem as ComboBoxItem)?.Tag switch
        {
            "today" => today,
            "30" => today.AddDays(-29),
            "365" => new DateTime(today.Year, today.Month, 1).AddMonths(-11),
            _ => new DateTime(today.Year, today.Month, 1),
        };
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var response = await App.Service.SendAsync(new Request { Op = Ops.NetworkUsage, From = new DateTimeOffset(from).ToUnixTimeSeconds(), To = now + 60 });
        var current = (await App.Service.SendAsync(new Request { Op = Ops.Firewall })).Firewall?.Network;
        var rows = response.Usage ?? [];
        NetworkUsageList.ItemsSource = rows.Select(r => new NetworkUsageItem(r.Name, ByteFormat.Size(r.In), ByteFormat.Size(r.Out),
            ByteFormat.Size(r.In + r.Out), r.Name == current ? Visibility.Visible : Visibility.Collapsed)).ToList();
        NetworkUsageNote.Text = rows.Count == 0
            ? "No usage recorded per network yet. It starts counting from this version on."
            : "Networks are told apart by their router, so the same Wi-Fi name in two places counts separately.";
    }

    private async void NetworkPeriod_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_ready)
            await RefreshNetworkUsageAsync();
    }

    private void AddCountry_Click(object sender, RoutedEventArgs e)
    {
        if (CountryPicker.SelectedItem is not CountryItem country || _countries.Contains(country.Code))
            return;
        _countries.Add(country.Code);
        ShowCountries();
    }

    private void RemoveCountry_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string code })
        {
            _countries.Remove(code);
            ShowCountries();
        }
    }

    private static string FormatGb(long megabytes) =>
        megabytes <= 0 ? "" : (megabytes / 1024.0).ToString("0.##", System.Globalization.CultureInfo.CurrentCulture);

    private static bool TryParseGb(string text, out long megabytes)
    {
        megabytes = 0;
        if (string.IsNullOrWhiteSpace(text))
            return true;
        if (!double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.CurrentCulture, out var gb) || gb < 0 || gb > 100_000)
            return false;
        megabytes = (long)Math.Round(gb * 1024);
        return true;
    }

    private async void Ok_Click(object sender, RoutedEventArgs e)
    {
        SaveError.Text = "";
        if (_settings is not null)
        {
            if (!TryParseGb(DailyLimit.Text, out var daily) || !TryParseGb(MonthlyLimit.Text, out var monthly))
            {
                SelectPage("DataPlan");
                SaveError.Text = "Enter the data limits as a number of gigabytes, for example 2 or 1.5.";
                return;
            }
            _settings.AlertOnNewApp = AlertNewApp.IsChecked == true;
            _settings.AlertIdleUpload = AlertIdleUpload.IsChecked == true;
            _settings.AlertUnusualTraffic = AlertUnusual.IsChecked == true;
            _settings.AlertSystemChanges = AlertSystemChanges.IsChecked == true;
            _settings.AlertDnsBypass = AlertDnsBypass.IsChecked == true;
            _settings.AlertNewDevice = AlertNewDevice.IsChecked == true;
            _settings.AlertNetworkChanges = AlertNetworkChanges.IsChecked == true;
            _settings.AlertAppChanges = AlertAppChanges.IsChecked == true;
            _settings.LogBlocked = LogBlocked.IsChecked == true;
            _settings.VirusTotalAuto = VirusTotalAuto.IsChecked == true;
            // null keeps the key saved in the service; "" removes it.
            var typedKey = VirusTotalKey.Password.Trim();
            _settings.VirusTotalApiKey = typedKey.Length > 0 ? typedKey : _removeVirusTotalKey ? "" : null;
            _settings.BlockAds = BlockAds.IsChecked == true;
            _settings.BlockMalware = BlockMalware.IsChecked == true;
            _settings.BlockedDomains = [.. BlockedDomainsBox.Text.Split(['\r', '\n', ',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
            _settings.BlockedCountries = [.. _countries];
            _settings.DailyLimitMb = daily;
            _settings.MonthlyLimitMb = monthly;
            if (Retention.SelectedItem is ComboBoxItem { Tag: string days })
                _settings.RetentionDays = int.Parse(days);
            OkButton.IsEnabled = false;
            if ((await App.Service.SendAsync(new Request { Op = Ops.GetSettings })).Settings is { } current)
                _settings.AskToConnect = current.AskToConnect;
            var response = await App.Service.SendAsync(new Request { Op = Ops.SetSettings, Settings = _settings });
            OkButton.IsEnabled = true;
            if (!response.Ok)
            {
                SaveError.Text = string.IsNullOrWhiteSpace(response.Error) ? "The service could not save the settings." : response.Error;
                return;
            }
        }

        using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
        {
            if (StartWithWindows.IsChecked == true && Environment.ProcessPath is { } exe)
                key.SetValue(RunValue, $"\"{exe}\" --minimized");
            else
                key.DeleteValue(RunValue, throwOnMissingValue: false);
        }
        if (HomeLocation.Enabled != (ShowLocation.IsChecked == true))
            HomeLocation.SetEnabled(ShowLocation.IsChecked == true);
        _accepted = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _statusTimer.Stop();
        if (!_accepted)
        {
            if (ThemeManager.Selected != _originalTheme)
                ThemeManager.Apply(_originalTheme);
            ThemeManager.SetTransparency(_originalTransparency);
        }
        base.OnClosing(e);
    }

    private void Theme_Checked(object sender, RoutedEventArgs e)
    {
        if (_ready && sender is RadioButton { Tag: string tag } && Enum.TryParse<AppTheme>(tag, out var theme))
            ThemeManager.Apply(theme);
    }

    private void Transparency_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TransparencyText is null)
            return;
        var percent = (int)Math.Round(e.NewValue);
        TransparencyText.Text = $"{percent}%";
        if (_ready)
            ThemeManager.SetTransparency(percent);
    }

    private void TestNotification_Click(object sender, RoutedEventArgs e)
    {
        var apps = App.Live.Apps.Values.Where(a => a.Path is not null).ToList();
        var app = apps.Count > 0 ? apps[Random.Shared.Next(apps.Count)] : null;
        var path = app?.Path ?? Environment.ProcessPath;
        App.Toasts.Show($"{app?.Name ?? "NetMonitor"} accessed the network for the first time", path ?? "", path);
    }

    private void OpenDataFolder_Click(object sender, RoutedEventArgs e)
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NetMonitor");
        if (Directory.Exists(folder))
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
    }

    private void ShowPassword()
    {
        var set = _settings?.PasswordSet == true;
        PasswordStatus.Text = _settings is null ? "Needs the NetMonitor service."
            : set ? "A password is set. Changes need it." : "No password. Anyone signed in to this PC can change NetMonitor's settings and rules.";
        SetPasswordButton.Content = set ? "Change password" : "Set password";
        RemovePasswordButton.Visibility = set ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void SetPassword_Click(object sender, RoutedEventArgs e)
    {
        if (PasswordDialog.AskNew(this, _settings?.PasswordSet == true ? "Choose a new password." : "Choose a password for NetMonitor's settings.") is not { } password)
            return;
        await ChangePasswordAsync(password);
    }

    private async void RemovePassword_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Remove the password? Anyone signed in to this PC will be able to change NetMonitor's settings and rules.",
                "NetMonitor", MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK)
            await ChangePasswordAsync("");
    }

    /// <summary>Asks for the current password first if one is set (the service requires it).</summary>
    private async Task ChangePasswordAsync(string password)
    {
        var response = await App.Service.SendAsync(new Request { Op = Ops.SetPassword, Text = password });
        if (!response.Ok)
        {
            if (!response.Locked)
                MessageBox.Show(this, response.Error, "NetMonitor", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        ServiceClient.Password = password.Length > 0 ? password : null;
        if (_settings is not null && response.Settings is { } saved)
            _settings.PasswordSet = saved.PasswordSet;
        ShowPassword();
    }

    private bool _removeVirusTotalKey;

    private void ShowVirusTotalKey()
    {
        var saved = _settings?.VirusTotalKeySet == true && !_removeVirusTotalKey;
        VirusTotalKey.Password = "";
        RemoveVirusTotalKey.Visibility = saved ? Visibility.Visible : Visibility.Collapsed;
        VirusTotalStatus.Text = saved
            ? "A key is saved in the service (it is never shown again). Type a new one to replace it."
            : _removeVirusTotalKey ? "The key will be removed when you click OK." : "No key saved.";
    }

    private void RemoveVirusTotalKey_Click(object sender, RoutedEventArgs e)
    {
        _removeVirusTotalKey = true;
        ShowVirusTotalKey();
    }

    private void VirusTotalJoin_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("https://www.virustotal.com/gui/join-us") { UseShellExecute = true });

    private void Source_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo(ProjectUrl) { UseShellExecute = true });

    private void Install_Click(object sender, RoutedEventArgs e) => RunServiceCommand("--install");

    private void Uninstall_Click(object sender, RoutedEventArgs e) => RunServiceCommand("--uninstall");

    private async void RunServiceCommand(string arguments)
    {
        if (ServiceControl.RunElevated(arguments, wait: true) is { } error)
            MessageBox.Show(this, error, "NetMonitor", MessageBoxButton.OK, MessageBoxImage.Warning);
        await LoadServiceSettingsAsync();
    }
}
