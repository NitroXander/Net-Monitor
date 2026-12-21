using System.IO;
using System.Windows;
using System.Windows.Controls;
using NetMonitor.App.Infrastructure;
using NetMonitor.Core;

namespace NetMonitor.App;

public sealed class BlockedRowVm(BlockedInfo info, string appName)
{
    public string TimeText { get; } = DateTimeOffset.FromUnixTimeSeconds(info.Time).LocalDateTime.ToString("g");
    public string? AppPath { get; } = info.AppPath;
    public string AppName { get; } = appName;
    public string DirectionText { get; } = info.Direction == "In" ? "In" : "Out";
    public string RemoteIp { get; } = info.RemoteIp;
    public string? Country { get; } = info.Country is { Length: 2 } code ? code : null;
    public Visibility CountryVisibility => Country is null ? Visibility.Collapsed : Visibility.Visible;
    public string PortText { get; } = info.Direction == "In"
        ? $"{info.Protocol} {info.LocalPort}"
        : $"{info.Protocol} {info.RemotePort}";
    public string PortTip { get; } = $"Local port {info.LocalPort}, remote port {info.RemotePort}";
    public int Count { get; } = info.Count;
}

/// <summary>Connection attempts the Windows firewall stopped, read by the service from the Security event log.</summary>
public partial class BlockedWindow : Window
{
    public BlockedWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => ThemeManager.ApplyTitleBar(this);
        ThemeManager.Changed += OnThemeChanged;
        Closed += (_, _) => ThemeManager.Changed -= OnThemeChanged;
        Loaded += async (_, _) => await RefreshAsync();
    }

    private void OnThemeChanged() => ThemeManager.ApplyTitleBar(this);

    private long PeriodSeconds => PeriodBox.SelectedItem is ComboBoxItem { Tag: string tag } && long.TryParse(tag, out var s) ? s : 86400;

    private async Task RefreshAsync()
    {
        var settings = (await App.Service.SendAsync(new Request { Op = Ops.GetSettings })).Settings;
        OffBanner.Visibility = settings is { LogBlocked: false } ? Visibility.Visible : Visibility.Collapsed;

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var response = await App.Service.SendAsync(new Request { Op = Ops.Blocked, From = now - PeriodSeconds, To = now + 60 });
        var rows = (response.Blocked ?? [])
            .Select(b => new BlockedRowVm(b, AppName(b.AppPath)))
            .ToList();
        RowsList.ItemsSource = rows;
        EmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var attempts = (response.Blocked ?? []).Sum(b => (long)b.Count);
        SummaryText.Text = response.Ok
            ? $"{attempts:N0} attempts stopped by the Windows firewall, including NetMonitor's rules."
            : response.Error ?? "The service isn't running.";
    }

    private static string AppName(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return "System";
        return App.Live.GetApp(path.ToLowerInvariant())?.Name ?? Path.GetFileNameWithoutExtension(path);
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async void PeriodBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded)
            await RefreshAsync();
    }

    private async void TurnOn_Click(object sender, RoutedEventArgs e)
    {
        if ((await App.Service.SendAsync(new Request { Op = Ops.GetSettings })).Settings is not { } settings)
            return;
        settings.LogBlocked = true;
        settings.VirusTotalApiKey = null;
        var response = await App.Service.SendAsync(new Request { Op = Ops.SetSettings, Settings = settings });
        if (!response.Ok)
            MessageBox.Show(this, response.Error, "NetMonitor", MessageBoxButton.OK, MessageBoxImage.Warning);
        await RefreshAsync();
    }
}
