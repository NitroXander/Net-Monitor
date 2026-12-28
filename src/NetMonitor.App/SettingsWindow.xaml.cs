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
        _statusTimer.Tick += async (_, _) =>
        {
            await RefreshProtectionAsync();
            if (DataPlanPage.Visibility == Visibility.Visible && _settings is not null)
            {
                var response = await App.Service.SendAsync(new Request { Op = Ops.DataUsage });
                if (response.DataUsage is { } usage)
                {
                    _dataUsage = usage;
                    ShowDataPlan();
                }
            }
        };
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
        StartWithWindows.IsChecked = StartupEntry.Enabled;
        var updateFrequency = UpdateChecker.Frequency.ToString();
        UpdateFrequencyBox.SelectedItem = UpdateFrequencyBox.Items.Cast<ComboBoxItem>().First(i => (string)i.Tag == updateFrequency);
        ShowUpdates();
        UpdateChecker.Changed += ShowUpdates;
        Closed += (_, _) => UpdateChecker.Changed -= ShowUpdates;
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
            ["DataPlan"] = DataPlanPage, ["Service"] = ServicePage, ["Updates"] = UpdatesPage, [AboutPage] = AboutPanel,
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
                     DailyEnabled, MonthlyEnabled, DataWarning, DataResetDay, DataExcludeLan, BlockAds, BlockMalware, BlockedDomainsBox, CountryPicker, AddCountryButton,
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
        LoadDataPlan(_settings);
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
        _dataUsage = usage;
        ShowDataPlan();
        await RefreshNetworkUsageAsync();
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

    private DataUsageInfo? _dataUsage;
    private bool _loadingPlan;
    private int _dailyUnit = 1024, _monthlyUnit = 1024;

    private void LoadDataPlan(ServiceSettings settings)
    {
        _loadingPlan = true;
        try
        {
            Load(settings.DailyLimitMb, DailyEnabled, DailyLimit, DailyUnit, ref _dailyUnit);
            Load(settings.MonthlyLimitMb, MonthlyEnabled, MonthlyLimit, MonthlyUnit, ref _monthlyUnit);
            DataWarning.SelectedItem = DataWarning.Items.Cast<ComboBoxItem>()
                .FirstOrDefault(i => (string)i.Tag == settings.DataWarningPercent.ToString());
            if (DataWarning.SelectedItem is null)
            {
                var custom = new ComboBoxItem { Content = $"{settings.DataWarningPercent}% of the limit", Tag = settings.DataWarningPercent.ToString() };
                DataWarning.Items.Add(custom);
                DataWarning.SelectedItem = custom;
            }
            if (DataResetDay.Items.Count == 0)
            {
                for (var day = 1; day <= 28; day++)
                    DataResetDay.Items.Add(new ComboBoxItem { Content = day == 1 ? "Day 1 (calendar month)" : $"Day {day}", Tag = day });
            }
            DataResetDay.SelectedIndex = Math.Clamp(settings.DataResetDay, 1, 28) - 1;
            DataExcludeLan.IsChecked = settings.DataExcludeLan;
        }
        finally
        {
            _loadingPlan = false;
        }
        UpdatePlanInputs();

        static void Load(long mb, CheckBox enabled, TextBox box, ComboBox unit, ref int currentUnit)
        {
            currentUnit = mb > 0 && mb < 1024 ? 1 : 1024;
            unit.SelectedIndex = currentUnit == 1 ? 0 : 1;
            enabled.IsChecked = mb > 0;
            box.Text = mb <= 0 ? "" : (mb / (double)currentUnit).ToString("0.########", System.Globalization.CultureInfo.CurrentCulture);
        }
    }

    private void Plan_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingPlan || DailyLimit is null || MonthlyLimit is null || DailyUnit is null || MonthlyUnit is null ||
            DailyProgress is null || MonthlyProgress is null)
            return;
        UpdatePlanInputs();
        ShowDataPlan();
    }

    private void UpdatePlanInputs()
    {
        var connected = _settings is not null;
        DailyLimit.IsEnabled = DailyUnit.IsEnabled = connected && DailyEnabled.IsChecked == true;
        MonthlyLimit.IsEnabled = MonthlyUnit.IsEnabled = connected && MonthlyEnabled.IsChecked == true;
    }

    private void DailyUnit_Changed(object sender, SelectionChangedEventArgs e) => ChangeUnit(DailyLimit, DailyUnit, ref _dailyUnit);
    private void MonthlyUnit_Changed(object sender, SelectionChangedEventArgs e) => ChangeUnit(MonthlyLimit, MonthlyUnit, ref _monthlyUnit);

    private void ChangeUnit(TextBox box, ComboBox unit, ref int current)
    {
        if (unit?.SelectedItem is not ComboBoxItem { Tag: string tag } || box is null)
            return;
        var next = int.Parse(tag);
        if (!_loadingPlan && next != current && TryNumber(box.Text, out var value))
        {
            var converted = value * current / next;
            _loadingPlan = true;
            box.Text = converted.ToString("0.########", System.Globalization.CultureInfo.CurrentCulture);
            _loadingPlan = false;
        }
        current = next;
        if (!_loadingPlan)
            ShowDataPlan();
    }

    private static bool TryNumber(string text, out double value)
    {
        text = text.Trim();
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        const System.Globalization.NumberStyles style = System.Globalization.NumberStyles.AllowDecimalPoint | System.Globalization.NumberStyles.AllowLeadingSign;
        if (!double.TryParse(text, style, culture, out value) &&
            !double.TryParse(text, style, System.Globalization.CultureInfo.InvariantCulture, out value))
            return false;
        return double.IsFinite(value);
    }

    private static bool TryPlanLimit(CheckBox enabled, TextBox box, int unit, out long megabytes)
    {
        megabytes = 0;
        if (enabled.IsChecked != true)
            return true;
        if (!TryNumber(box.Text, out var value) || value <= 0 || value * unit > 100_000_000)
            return false;
        megabytes = (long)Math.Round(value * unit);
        return megabytes >= 1;
    }

    private void ShowDataPlan()
    {
        if (_dataUsage is not { } usage || DailyProgress is null || MonthlyProgress is null ||
            DailyRemaining is null || MonthlyRemaining is null || TodayUsage is null || MonthUsage is null)
            return;
        TryPlanLimit(DailyEnabled, DailyLimit, _dailyUnit, out var daily);
        TryPlanLimit(MonthlyEnabled, MonthlyLimit, _monthlyUnit, out var monthly);
        Show(usage.Today, daily, TodayUsage, DailyRemaining, DailyProgress);
        Show(usage.Month, monthly, MonthUsage, MonthlyRemaining, MonthlyProgress);
        DayResetText.Text = usage.DayResets > 0 ? "Resets at midnight" : "";
        MonthResetText.Text = usage.MonthResets > 0
            ? "Resets " + DateTimeOffset.FromUnixTimeSeconds(usage.MonthResets).ToLocalTime().ToString("d MMM")
            : "";

        static void Show(long used, long limitMb, TextBlock text, TextBlock remaining, ProgressBar progress)
        {
            if (limitMb <= 0)
            {
                text.Text = $"{ByteFormat.Size(used)} used";
                remaining.Text = "No limit";
                progress.Value = 0;
                progress.SetResourceReference(ForegroundProperty, "AccentBrush");
                return;
            }
            var limit = limitMb * 1024 * 1024;
            var percent = used * 100.0 / limit;
            text.Text = $"{ByteFormat.Size(used)} of {ByteFormat.Size(limit)} used ({Math.Min(999, percent):0.#}%)";
            remaining.Text = used >= limit ? $"{ByteFormat.Size(used - limit)} over limit" : $"{ByteFormat.Size(limit - used)} remaining";
            progress.Value = Math.Clamp(percent, 0, 100);
            progress.SetResourceReference(ForegroundProperty, percent >= 100 ? "DangerBrush" : percent >= 80 ? "InBrush" : "AccentBrush");
        }
    }

    private void TestDataNotification_Click(object sender, RoutedEventArgs e)
    {
        var percent = DataWarning.SelectedItem is ComboBoxItem { Tag: string tag } && int.Parse(tag) is > 0 and var p ? p : 80;
        App.Toasts.Show($"You have used {percent}% of today's data limit", "This is a test notification for your data plan.", null);
    }

    private async void Ok_Click(object sender, RoutedEventArgs e)
    {
        SaveError.Text = "";
        if (_settings is not null)
        {
            if (!TryPlanLimit(DailyEnabled, DailyLimit, _dailyUnit, out var daily) ||
                !TryPlanLimit(MonthlyEnabled, MonthlyLimit, _monthlyUnit, out var monthly))
            {
                SelectPage("DataPlan");
                SaveError.Text = "Enter a positive data limit of at least 1 MB, for example 500 MB or 1.5 GB.";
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
            if (DataWarning.SelectedItem is ComboBoxItem { Tag: string warning })
                _settings.DataWarningPercent = int.Parse(warning);
            if (DataResetDay.SelectedItem is ComboBoxItem { Tag: int resetDay })
                _settings.DataResetDay = resetDay;
            _settings.DataExcludeLan = DataExcludeLan.IsChecked == true;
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

        if (UpdateFrequencyBox.SelectedItem is ComboBoxItem { Tag: string updateTag } &&
            Enum.TryParse<UpdateFrequency>(updateTag, out var updateFrequency) && updateFrequency != UpdateChecker.Frequency)
        {
            if (UpdateChecker.SetFrequency(updateFrequency) is { } updateError)
            {
                SelectPage("Updates");
                SaveError.Text = updateError;
                return;
            }
        }
        if (StartupEntry.Enabled != (StartWithWindows.IsChecked == true))
            StartupEntry.Enabled = StartWithWindows.IsChecked == true;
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

    private void ShowUpdates()
    {
        UpdateCurrentVersion.Text = $"Current version: {UpdateChecker.CurrentVersionText}";
        var result = UpdateChecker.LastResult;
        var pending = UpdateInstaller.Pending;
        var status = UpdateChecker.IsChecking ? "Checking for updates…" : result?.Message ?? "";
        if (UpdateInstaller.IsDownloading)
            status = $"Downloading update… {UpdateInstaller.Progress:0}%";
        else if (pending is not null)
            status = $"NetMonitor {pending.Version} is downloaded and will be installed when NetMonitor restarts.";
        else if (result?.Status == UpdateStatus.Available && UpdateChecker.IsSkipped(result.Version))
            status += " You chose to skip this version.";
        UpdateStatusText.Text = status;
        UpdateStatusText.Visibility = UpdateStatusText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateLastCheck.Text = UpdateChecker.LastCheck is { } last
            ? $"Last successful check: {last.ToLocalTime():g}"
            : "Not checked yet.";
        CheckUpdatesButton.IsEnabled = !UpdateChecker.IsChecking;
        ViewUpdateButton.Visibility = !UpdateChecker.IsChecking && (result?.Status == UpdateStatus.Available || pending is not null)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        var result = await UpdateChecker.CheckAsync();
        if (IsVisible && UpdatesPage.Visibility == Visibility.Visible)
            UpdateChecker.MarkSeen(result);
        ShowUpdates();
    }

    private void ViewUpdate_Click(object sender, RoutedEventArgs e)
    {
        var result = UpdateChecker.LastResult;
        var pending = UpdateDialog.PendingResult();
        if (result is { Status: UpdateStatus.Available })
        {
            if (pending is not null && NetMonitor.Core.UpdatePackage.ParseVersion(pending.Version) >= NetMonitor.Core.UpdatePackage.ParseVersion(result.Version))
                result = pending;
            UpdateDialog.ShowUpdate(this, result);
        }
        else if (pending is not null)
            UpdateDialog.ShowUpdate(this, pending);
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
