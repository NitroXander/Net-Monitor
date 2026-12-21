using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using NetMonitor.App.Controls;
using NetMonitor.App.Infrastructure;
using NetMonitor.Core;

namespace NetMonitor.App.Views;

public partial class SettingsView : UserControl, IPage
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "NetMonitor";

    private ServiceSettings? _settings;
    private bool _loading;
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(2) };

    public sealed record CountryItem(string Code, string Name);

    public SettingsView()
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
        ShowLocation.IsChecked = HomeLocation.Enabled;
        TransparencySlider.Value = ThemeManager.Transparency;
        TransparencyText.Text = $"{ThemeManager.Transparency}%";
        AboutText.Text = $"NetMonitor {typeof(App).Assembly.GetName().Version?.ToString(3)} — open-source network monitor and firewall.\n" +
                         $".NET {Environment.Version}, UI memory: {Environment.WorkingSet / 1048576} MB";
    }

    public async void Activate()
    {
        _loading = true;
        try
        {
            using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
                StartWithWindows.IsChecked = key?.GetValue(RunValue) is not null;

            var response = await App.Service.SendAsync(new Request { Op = Ops.GetSettings });
            _settings = response.Settings;
            var connected = _settings is not null;
            foreach (var control in new Control[]
                     {
                         AlertNewApp, AlertIdleUpload, AlertUnusual, AlertSystemChanges, AlertDnsBypass, AskToConnect, Retention,
                         DailyLimit, MonthlyLimit, SaveLimits, BlockAds, BlockMalware, BlockedDomainsBox, SaveDomainsButton,
                         CountryPicker, AddCountryButton,
                     })
                control.IsEnabled = connected;
            ServiceStatus.Text = connected
                ? "The NetMonitor service is running and recording network usage."
                : ServiceClient.NotRunningMessage + " Install it so monitoring runs in the background even when this window is closed.";
            if (_settings is null)
                return;

            AlertNewApp.IsChecked = _settings.AlertOnNewApp;
            AlertIdleUpload.IsChecked = _settings.AlertIdleUpload;
            AlertUnusual.IsChecked = _settings.AlertUnusualTraffic;
            AlertSystemChanges.IsChecked = _settings.AlertSystemChanges;
            AskToConnect.IsChecked = _settings.AskToConnect;
            AlertDnsBypass.IsChecked = _settings.AlertDnsBypass;
            BlockAds.IsChecked = _settings.BlockAds;
            BlockMalware.IsChecked = _settings.BlockMalware;
            BlockedDomainsBox.Text = string.Join(Environment.NewLine, _settings.BlockedDomains);
            ShowCountries();
            Retention.SelectedItem = Retention.Items.Cast<ComboBoxItem>()
                .OrderBy(i => Math.Abs(int.Parse((string)i.Tag) - _settings.RetentionDays))
                .First();
            DailyLimit.Text = FormatGb(_settings.DailyLimitMb);
            MonthlyLimit.Text = FormatGb(_settings.MonthlyLimitMb);
            LimitStatus.Text = "";
            await RefreshDataUsageAsync();
            await RefreshProtectionAsync();
            _statusTimer.Start();
        }
        finally
        {
            _loading = false;
        }
    }

    private void ShowCountries()
    {
        if (_settings is null)
            return;
        BlockedCountriesList.ItemsSource = _settings.BlockedCountries
            .Select(code => new CountryItem(code, WorldData.CountryName(code)))
            .OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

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

    private async void SaveDomains_Click(object sender, RoutedEventArgs e)
    {
        if (_settings is null)
            return;
        _settings.BlockedDomains = [.. BlockedDomainsBox.Text.Split(['\r', '\n', ',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
        await SaveServiceSettingsAsync();
        BlockedDomainsBox.Text = string.Join(Environment.NewLine, _settings.BlockedDomains);
        await RefreshProtectionAsync();
    }

    private async void AddCountry_Click(object sender, RoutedEventArgs e)
    {
        if (_settings is null || CountryPicker.SelectedItem is not CountryItem country || _settings.BlockedCountries.Contains(country.Code))
            return;
        _settings.BlockedCountries.Add(country.Code);
        await SaveServiceSettingsAsync();
        ShowCountries();
        await RefreshProtectionAsync();
    }

    private async void RemoveCountry_Click(object sender, RoutedEventArgs e)
    {
        if (_settings is null || sender is not Button { Tag: string code })
            return;
        _settings.BlockedCountries.Remove(code);
        await SaveServiceSettingsAsync();
        ShowCountries();
        await RefreshProtectionAsync();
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

    private async Task RefreshDataUsageAsync()
    {
        var response = await App.Service.SendAsync(new Request { Op = Ops.DataUsage });
        if (response.DataUsage is not { } usage || _settings is null)
            return;
        TodayUsage.Text = Describe("Today", usage.Today, _settings.DailyLimitMb);
        MonthUsage.Text = Describe("This month", usage.Month, _settings.MonthlyLimitMb);

        static string Describe(string label, long used, long limitMb) => limitMb > 0
            ? $"{label}: {ByteFormat.Size(used)} of {ByteFormat.Size(limitMb * 1024 * 1024)} ({Math.Min(999, used * 100 / (limitMb * 1024 * 1024))}%)"
            : $"{label}: {ByteFormat.Size(used)}";
    }

    private async void SaveLimits_Click(object sender, RoutedEventArgs e)
    {
        if (_settings is null)
            return;
        if (!TryParseGb(DailyLimit.Text, out var daily) || !TryParseGb(MonthlyLimit.Text, out var monthly))
        {
            LimitStatus.Text = "Enter a number of gigabytes, for example 2 or 1.5.";
            return;
        }
        _settings.DailyLimitMb = daily;
        _settings.MonthlyLimitMb = monthly;
        await SaveServiceSettingsAsync();
        LimitStatus.Text = "Saved.";
        await RefreshDataUsageAsync();
    }

    public void Deactivate() => _statusTimer.Stop();

    private async Task SaveServiceSettingsAsync()
    {
        if (_loading || _settings is null)
            return;
        _settings.AlertOnNewApp = AlertNewApp.IsChecked == true;
        _settings.AlertIdleUpload = AlertIdleUpload.IsChecked == true;
        _settings.AlertUnusualTraffic = AlertUnusual.IsChecked == true;
        _settings.AlertSystemChanges = AlertSystemChanges.IsChecked == true;
        _settings.AskToConnect = AskToConnect.IsChecked == true;
        _settings.AlertDnsBypass = AlertDnsBypass.IsChecked == true;
        _settings.BlockAds = BlockAds.IsChecked == true;
        _settings.BlockMalware = BlockMalware.IsChecked == true;
        if (Retention.SelectedItem is ComboBoxItem { Tag: string days })
            _settings.RetentionDays = int.Parse(days);
        var response = await App.Service.SendAsync(new Request { Op = Ops.SetSettings, Settings = _settings });
        if (response.Settings is { } saved)
            _settings = saved;
    }

    private void ServiceSetting_Changed(object sender, RoutedEventArgs e) => _ = SaveServiceSettingsAsync();

    private void Retention_SelectionChanged(object sender, SelectionChangedEventArgs e) => _ = SaveServiceSettingsAsync();

    private void ShowLocation_Click(object sender, RoutedEventArgs e) =>
        HomeLocation.SetEnabled(ShowLocation.IsChecked == true);

    private void StartWithWindows_Click(object sender, RoutedEventArgs e)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (StartWithWindows.IsChecked == true && Environment.ProcessPath is { } exe)
            key.SetValue(RunValue, $"\"{exe}\" --minimized");
        else
            key.DeleteValue(RunValue, throwOnMissingValue: false);
    }

    private void Theme_Checked(object sender, RoutedEventArgs e)
    {
        if (IsLoaded && sender is RadioButton { Tag: string tag } && Enum.TryParse<AppTheme>(tag, out var theme))
            ThemeManager.Apply(theme);
    }

    private void Transparency_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TransparencyText is null)
            return;
        var percent = (int)Math.Round(e.NewValue);
        TransparencyText.Text = $"{percent}%";
        if (IsLoaded)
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

    private void Install_Click(object sender, RoutedEventArgs e) => RunServiceCommand("--install");

    private void Uninstall_Click(object sender, RoutedEventArgs e) => RunServiceCommand("--uninstall");

    private void RunServiceCommand(string arguments)
    {
        if (ServiceControl.RunElevated(arguments, wait: true) is { } error)
            MessageBox.Show(Window.GetWindow(this)!, error, "NetMonitor", MessageBoxButton.OK, MessageBoxImage.Warning);
        Activate();
    }
}
