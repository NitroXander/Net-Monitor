using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NetMonitor.App.Infrastructure;
using NetMonitor.Core;

namespace NetMonitor.App.Views;

public sealed record AlertRow(string Title, string Detail, string? Path, string When);

public partial class AlertsView : UserControl, IPage
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(10) };

    public AlertsView()
    {
        InitializeComponent();
        _timer.Tick += async (_, _) => await RefreshAsync();
    }

    public void Activate()
    {
        _timer.Start();
        _ = RefreshAsync();
    }

    public void Deactivate() => _timer.Stop();

    private async Task RefreshAsync()
    {
        var response = await App.Service.SendAsync(new Request { Op = Ops.Alerts });
        if (response.Alerts is not { } alerts)
            return;

        AlertsList.ItemsSource = alerts.Select(a => new AlertRow(
            a.Title,
            a.Detail,
            a.Kind is AlertKinds.NewApp or AlertKinds.AskToConnect or AlertKinds.IdleUpload or AlertKinds.Unusual or AlertKinds.DnsBypass ? a.AppKey : null,
            DateTimeOffset.FromUnixTimeSeconds(a.Time).ToLocalTime().ToString("g"))).ToList();
        EmptyText.Visibility = alerts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SummaryText.Text = alerts.Count == 0 ? "" : $"{alerts.Count} alert{(alerts.Count == 1 ? "" : "s")}";
    }

    private async void Clear_Click(object sender, RoutedEventArgs e)
    {
        await App.Service.SendAsync(new Request { Op = Ops.ClearAlerts });
        await RefreshAsync();
    }
}
