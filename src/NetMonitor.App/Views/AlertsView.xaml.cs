using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using NetMonitor.App.Infrastructure;
using NetMonitor.Core;

namespace NetMonitor.App.Views;

public sealed record AlertDayVm(string Title);

public sealed record AlertCardVm(long Id, string Title, string Detail, string? Path, string KindLabel, string When, string Glyph, Brush Color, bool Unread)
{
    public Visibility IconVisibility => Path is null ? Visibility.Collapsed : Visibility.Visible;
}

/// <summary>Log Analysis: alerts as cards grouped by day, unread ones highlighted, filterable by type.</summary>
public partial class AlertsView : UserControl, IPage
{
    private static readonly Dictionary<string, (string Label, string Glyph, Color Color)> Kinds = new()
    {
        [AlertKinds.NewApp] = ("First network access", "\uE774", Color.FromRgb(0x2F, 0xB3, 0x6B)),
        [AlertKinds.AskToConnect] = ("Ask to connect", "\uE72E", Color.FromRgb(0xF2, 0x9D, 0x38)),
        [AlertKinds.IdleUpload] = ("Upload while away", "\uE823", Color.FromRgb(0x5B, 0x93, 0xE8)),
        [AlertKinds.Unusual] = ("Unusual traffic", "\uE9D9", Color.FromRgb(0x9B, 0x6B, 0xE8)),
        [AlertKinds.DataLimit] = ("Data plan", "\uE9F5", Color.FromRgb(0xE5, 0x48, 0x4D)),
        [AlertKinds.Startup] = ("Startup programs", "\uE7E8", Color.FromRgb(0x13, 0xA8, 0xA8)),
        [AlertKinds.Hosts] = ("Hosts file", "\uE8A5", Color.FromRgb(0xE5, 0x48, 0x4D)),
        [AlertKinds.DnsBypass] = ("Encrypted DNS", "\uE72E", Color.FromRgb(0xF2, 0x9D, 0x38)),
        [AlertKinds.NewDevice] = ("New device", "\uE772", Color.FromRgb(0x13, 0xA8, 0xA8)),
        [AlertKinds.Network] = ("Network security", "\uE83D", Color.FromRgb(0xE5, 0x48, 0x4D)),
        [AlertKinds.AppChanged] = ("App file changed", "\uE7BA", Color.FromRgb(0xF2, 0x9D, 0x38)),
        [AlertKinds.VirusTotal] = ("VirusTotal", "\uE721", Color.FromRgb(0xE5, 0x48, 0x4D)),
    };

    private static readonly HashSet<string> AppKinds =
        [AlertKinds.NewApp, AlertKinds.AskToConnect, AlertKinds.IdleUpload, AlertKinds.Unusual, AlertKinds.DnsBypass, AlertKinds.AppChanged, AlertKinds.VirusTotal];

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(10) };
    private List<AlertInfo> _alerts = [];

    public AlertsView()
    {
        InitializeComponent();
        _timer.Tick += async (_, _) => await RefreshAsync();
    }

    public void Activate()
    {
        _timer.Start();
        AlertState.Changed += Render;
        _ = RefreshAsync();
    }

    public void Deactivate()
    {
        _timer.Stop();
        AlertState.Changed -= Render;
    }

    private async Task RefreshAsync()
    {
        var response = await App.Service.SendAsync(new Request { Op = Ops.Alerts });
        if (response.Alerts is not { } alerts)
            return;
        _alerts = alerts;
        Render();
    }

    private void Render()
    {
        var filter = (KindFilter.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        var shown = _alerts.Where(a => filter.Length == 0 || a.Kind == filter || (filter == "system" && a.Kind is AlertKinds.Startup or AlertKinds.Hosts)).ToList();

        var items = new List<object>();
        DateTime? day = null;
        foreach (var alert in shown.OrderByDescending(a => a.Time))
        {
            var time = DateTimeOffset.FromUnixTimeSeconds(alert.Time).ToLocalTime().DateTime;
            if (day != time.Date)
            {
                day = time.Date;
                items.Add(new AlertDayVm(DayTitle(time.Date)));
            }
            var (label, glyph, color) = Kinds.GetValueOrDefault(alert.Kind, ("Alert", "\uEA8F", Color.FromRgb(0x7C, 0x87, 0x9A)));
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            items.Add(new AlertCardVm(alert.Id, alert.Title, alert.Detail, AppKinds.Contains(alert.Kind) ? alert.AppKey : null, label,
                time.ToString("t", CultureInfo.CurrentCulture), glyph, brush, alert.Id > AlertState.LastReadId));
        }
        AlertsList.ItemsSource = items;
        EmptyText.Visibility = shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Text = _alerts.Count == 0
            ? "No alerts yet. You'll be notified when an app uses the network for the first time."
            : "No alerts of this type.";
        var unread = _alerts.Count(a => a.Id > AlertState.LastReadId);
        SummaryText.Text = _alerts.Count == 0 ? "" : unread > 0 ? $"{unread} unread of {_alerts.Count}" : $"{_alerts.Count} alerts";
        MarkReadButton.IsEnabled = unread > 0;
    }

    private static string DayTitle(DateTime date) =>
        date == DateTime.Today ? "Today"
        : date == DateTime.Today.AddDays(-1) ? "Yesterday"
        : date.ToString(date.Year == DateTime.Today.Year ? "dddd, d MMMM" : "d MMMM yyyy", CultureInfo.CurrentCulture);

    private void MarkRead_Click(object sender, RoutedEventArgs e)
    {
        if (_alerts.Count > 0)
            AlertState.MarkAllRead(_alerts.Max(a => a.Id));
    }

    private void KindFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded)
            Render();
    }

    private async void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(Window.GetWindow(this)!, "Delete all alerts?", "NetMonitor", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;
        if (_alerts.Count > 0)
            AlertState.MarkAllRead(_alerts.Max(a => a.Id));
        await App.Service.SendAsync(new Request { Op = Ops.ClearAlerts });
        await RefreshAsync();
    }
}
