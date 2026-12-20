using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using NetMonitor.App.Infrastructure;
using NetMonitor.Core;

namespace NetMonitor.App.Views;

public partial class SettingsView : UserControl, IPage
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "NetMonitor";

    private ServiceSettings? _settings;
    private bool _loading;

    public SettingsView()
    {
        InitializeComponent();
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
            AlertNewApp.IsEnabled = Retention.IsEnabled = connected;
            ServiceStatus.Text = connected
                ? "The NetMonitor service is running and recording network usage."
                : ServiceClient.NotRunningMessage + " Install it so monitoring runs in the background even when this window is closed.";
            if (_settings is null)
                return;

            AlertNewApp.IsChecked = _settings.AlertOnNewApp;
            Retention.SelectedItem = Retention.Items.Cast<ComboBoxItem>()
                .OrderBy(i => Math.Abs(int.Parse((string)i.Tag) - _settings.RetentionDays))
                .First();
        }
        finally
        {
            _loading = false;
        }
    }

    public void Deactivate()
    {
    }

    private async Task SaveServiceSettingsAsync()
    {
        if (_loading || _settings is null)
            return;
        _settings.AlertOnNewApp = AlertNewApp.IsChecked == true;
        if (Retention.SelectedItem is ComboBoxItem { Tag: string days })
            _settings.RetentionDays = int.Parse(days);
        await App.Service.SendAsync(new Request { Op = Ops.SetSettings, Settings = _settings });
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
