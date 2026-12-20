using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using NetMonitor.App.Infrastructure;
using NetMonitor.Core;

namespace NetMonitor.App.Views;

public partial class UsageView : UserControl, IPage
{
    private readonly ObservableCollection<UsageRowVm> _apps = new();
    private readonly ObservableCollection<UsageRowVm> _hosts = new();
    private string _range = "Day";
    private bool _syncing;

    public UsageView()
    {
        InitializeComponent();
        AppsList.ItemsSource = _apps;
        HostsList.ItemsSource = _hosts;
    }

    public void Activate() => _ = RefreshAsync();

    public void Deactivate()
    {
    }

    private (long From, long To) Range()
    {
        var to = ByteFormat.UnixNow();
        var from = _range switch
        {
            "Week" => to - 7 * 86400L,
            "Month" => to - 30 * 86400L,
            _ => new DateTimeOffset(DateTime.Today).ToUnixTimeSeconds(),
        };
        return (from, to);
    }

    private async Task RefreshAsync()
    {
        var (from, to) = Range();
        var response = await App.Service.SendAsync(new Request { Op = Ops.AppUsage, From = from, To = to });
        if (response.Usage is not { } rows)
            return;

        long totalIn = rows.Sum(r => r.In), totalOut = rows.Sum(r => r.Out);
        InTotal.Text = ByteFormat.Size(totalIn);
        OutTotal.Text = ByteFormat.Size(totalOut);
        AllTotal.Text = ByteFormat.Size(totalIn + totalOut);

        var selected = (AppsList.SelectedItem as UsageRowVm)?.Key;
        _syncing = true;
        try
        {
            UsageRowVm.Sync(_apps, rows, r => r.Path);
            AppsList.SelectedItem = selected is null ? null : _apps.FirstOrDefault(a => a.Key == selected);
        }
        finally
        {
            _syncing = false;
        }
        await RefreshHostsAsync();
    }

    private async Task RefreshHostsAsync()
    {
        var (from, to) = Range();
        var app = AppsList.SelectedItem as UsageRowVm;
        HostsTitle.Text = app is null ? "Hosts" : $"Hosts used by {app.Name}";
        ShowAllButton.Visibility = app is null ? Visibility.Collapsed : Visibility.Visible;

        var response = await App.Service.SendAsync(new Request { Op = Ops.HostUsage, From = from, To = to, AppKey = app?.Key });
        if (response.Usage is { } rows)
            UsageRowVm.Sync(_hosts, rows, r => r.Name == r.Key ? null : r.Key);
    }

    private void Range_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string tag })
        {
            _range = tag;
            if (IsLoaded)
                _ = RefreshAsync();
        }
    }

    private void AppsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncing)
            _ = RefreshHostsAsync();
    }

    private void ShowAll_Click(object sender, RoutedEventArgs e) => AppsList.SelectedItem = null;
}
