using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using NetMonitor.App.Controls;
using NetMonitor.App.Infrastructure;
using NetMonitor.Core;

namespace NetMonitor.App.Views;

public sealed class ConnectionRowVm : ObservableObject
{
    private ConnectionInfo _info;

    public ConnectionRowVm(string key, ConnectionInfo info)
    {
        Key = key;
        _info = info;
    }

    public string Key { get; }
    public ConnectionInfo Info => _info;
    public bool Live { get; init; }

    public string AppName => _info.AppName;
    public string? AppPath => _info.AppPath;
    public string HostText => _info.Domain ?? _info.Ip;
    public string EndpointText => $"{(_info.Domain is null ? "" : _info.Ip + "  ")}{_info.Protocol} {_info.RemotePort}";
    public string FlagText => _info.Flag is null ? "" : "  · " + _info.Flag;
    public string CountryText => _info.Country is { Length: 2 } code ? code : _info.Country == "LAN" ? "Local" : "";
    public string InText => _info.In == 0 ? "" : ByteFormat.Size(_info.In);
    public string OutText => _info.Out == 0 ? "" : ByteFormat.Size(_info.Out);
    public Visibility ActiveVisibility => Live && _info.Active ? Visibility.Visible : Visibility.Collapsed;

    public string TimeText
    {
        get
        {
            if (Live)
            {
                var ago = ByteFormat.UnixNow() - _info.Last;
                return _info.Active ? "now" : ago < 60 ? $"{ago} s ago" : $"{ago / 60} min ago";
            }
            var time = DateTimeOffset.FromUnixTimeSeconds(_info.Last).ToLocalTime();
            return time.Date == DateTime.Today ? time.ToString("t", CultureInfo.CurrentCulture) : time.ToString("d MMM, t", CultureInfo.CurrentCulture);
        }
    }

    public void Update(ConnectionInfo info)
    {
        _info = info;
        Raise(nameof(HostText));
        Raise(nameof(EndpointText));
        Raise(nameof(CountryText));
        Raise(nameof(InText));
        Raise(nameof(OutText));
        Raise(nameof(ActiveVisibility));
        Raise(nameof(TimeText));
    }
}

public partial class ConnectionsView : UserControl, IPage
{
    private const int MaxRows = 3000;

    private readonly ObservableCollection<ConnectionRowVm> _rows = new();
    private readonly Dictionary<string, ConnectionRowVm> _byKey = new();
    private readonly DispatcherTimer _liveTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private bool _live = true;
    private long _from;
    private long _to;
    private bool _busy;

    public ConnectionsView()
    {
        InitializeComponent();
        ConnectionsList.ItemsSource = _rows;
        _liveTimer.Tick += async (_, _) => await RefreshAsync();
        _searchTimer.Tick += async (_, _) =>
        {
            _searchTimer.Stop();
            await RefreshAsync(reorder: true);
        };
    }

    public void Activate()
    {
        if (_live)
            _liveTimer.Start();
        _ = RefreshAsync(reorder: true);
    }

    public void Deactivate()
    {
        _liveTimer.Stop();
        _searchTimer.Stop();
    }

    /// <summary>Shows open connections (<paramref name="live"/>) or closed connections that overlap [from, to].</summary>
    public void SetRange(long from, long to, bool live, string title)
    {
        if (live == _live && from == _from && to == _to)
            return;
        var modeChanged = live != _live;
        _live = live;
        _from = from;
        _to = to;
        RangeTitle.Text = title;
        TimeHeader.Text = live ? "Last activity" : "Ended";
        if (modeChanged)
        {
            _rows.Clear();
            _byKey.Clear();
        }
        if (!IsLoaded)
            return;
        if (live)
            _liveTimer.Start();
        else
            _liveTimer.Stop();
        _ = RefreshAsync(reorder: true);
    }

    private bool IsLive => _live;

    private bool _refreshAgain;

    private async Task RefreshAsync(bool reorder = false)
    {
        if (_busy)
        {
            if (reorder)
                _refreshAgain = true;
            return;
        }
        _busy = true;
        try
        {
            var search = SearchBox.Text.Trim();
            Response response;
            if (IsLive)
            {
                response = await App.Service.SendAsync(new Request { Op = Ops.Connections });
            }
            else
            {
                response = await App.Service.SendAsync(new Request { Op = Ops.ConnectionHistory, From = _from, To = _to, Text = search });
            }

            if (response.Connections is not { } connections)
            {
                Show([], response.Error ?? ServiceClient.NotRunningMessage, reorder);
                return;
            }
            var matches = connections.Where(c => Matches(c, search)).ToList();
            Show(matches, null, reorder);
        }
        finally
        {
            _busy = false;
            if (_refreshAgain)
            {
                _refreshAgain = false;
                _ = RefreshAsync(reorder: true);
            }
        }
    }

    private static bool Matches(ConnectionInfo c, string search)
    {
        if (search.Length == 0)
            return true;
        return c.AppName.Contains(search, StringComparison.OrdinalIgnoreCase)
               || (c.AppPath?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false)
               || (c.Domain?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false)
               || c.Ip.Contains(search, StringComparison.OrdinalIgnoreCase)
               || c.RemotePort.ToString(CultureInfo.InvariantCulture) == search
               || string.Equals(c.Country, search, StringComparison.OrdinalIgnoreCase)
               || (c.Country is { Length: 2 } code && WorldData.CountryName(code).Contains(search, StringComparison.OrdinalIgnoreCase))
               || (c.Flag?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private static string KeyOf(ConnectionInfo c, bool live) =>
        $"{c.AppKey}|{c.Ip}|{c.RemotePort}|{c.LocalPort}|{c.Protocol}" + (live ? "" : $"|{c.First}");

    private void Show(List<ConnectionInfo> connections, string? error, bool reorder)
    {
        var live = IsLive;
        var ordered = (live
                ? connections.OrderByDescending(c => c.Active).ThenByDescending(c => c.Last).ThenByDescending(c => c.In + c.Out)
                : connections.OrderByDescending(c => c.Last))
            .Take(MaxRows).ToList();

        var desired = new List<ConnectionRowVm>(ordered.Count);
        var seen = new HashSet<string>();
        foreach (var info in ordered)
        {
            var key = KeyOf(info, live);
            if (!seen.Add(key))
                continue;
            if (_byKey.TryGetValue(key, out var row))
                row.Update(info);
            else
                _byKey[key] = row = new ConnectionRowVm(key, info) { Live = live };
            desired.Add(row);
        }
        foreach (var stale in _byKey.Keys.Where(k => !seen.Contains(k)).ToList())
            _byKey.Remove(stale);

        // While the pointer is over the list, keep existing rows in place so they don't jump under the cursor.
        if (!reorder && ConnectionsList.IsMouseOver)
        {
            var existing = new HashSet<ConnectionRowVm>(_rows);
            desired = [.. _rows.Where(r => seen.Contains(r.Key)), .. desired.Where(r => !existing.Contains(r))];
        }
        SyncOrder(_rows, desired);

        var active = connections.Count(c => c.Active);
        SummaryText.Text = connections.Count == 0 ? "" : live
            ? $"{connections.Count:N0} connection{(connections.Count == 1 ? "" : "s")} in the last 2 minutes, {active:N0} active now"
            : $"{connections.Count:N0} closed connection{(connections.Count == 1 ? "" : "s")}{(connections.Count >= 5000 ? " (newest 5,000)" : "")}";
        EmptyText.Text = error ?? (SearchBox.Text.Length > 0 ? "No connections match your search."
            : live ? "No connections in the last 2 minutes." : "No closed connections in this period yet.\nConnections are saved here two minutes after they go quiet.");
        EmptyText.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateActionBar();
    }

    private static void SyncOrder<T>(ObservableCollection<T> target, IReadOnlyList<T> desired)
    {
        var wanted = new HashSet<T>(desired);
        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!wanted.Contains(target[i]))
                target.RemoveAt(i);
        }
        for (var i = 0; i < desired.Count; i++)
        {
            var current = target.IndexOf(desired[i]);
            if (current < 0)
                target.Insert(i, desired[i]);
            else if (current != i)
                target.Move(current, i);
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!IsLoaded)
            return;
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private void ConnectionsList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateActionBar();

    private void UpdateActionBar()
    {
        if (ConnectionsList.SelectedItem is not ConnectionRowVm row)
        {
            ActionBar.Visibility = Visibility.Collapsed;
            return;
        }
        var c = row.Info;
        ActionBar.Visibility = Visibility.Visible;
        SelectionTitle.Text = $"{c.AppName} → {c.Domain ?? c.Ip}";
        var country = c.Country is { Length: 2 } code ? WorldData.CountryName(code) : null;
        SelectionDetail.Text = string.Join("  ·  ", new[]
        {
            $"{c.Ip}:{c.RemotePort} ({c.Protocol}{(c.LocalPort > 0 ? $", local port {c.LocalPort}" : "")})",
            country,
            $"started {DateTimeOffset.FromUnixTimeSeconds(c.First).ToLocalTime():g}",
            c.Flag,
        }.Where(s => !string.IsNullOrEmpty(s)));
        BlockDomainButton.IsEnabled = c.Domain is not null;
        BlockDomainButton.ToolTip = c.Domain is null ? "No domain name is known for this address." : $"Add {c.Domain} to your blocked domains";
        BlockAppButton.IsEnabled = c.AppPath is not null && App.Live.GetApp(c.AppKey) is not { Mode: AppModes.Block };
    }

    private void HostDetails_Click(object sender, RoutedEventArgs e)
    {
        if (ConnectionsList.SelectedItem is ConnectionRowVm row)
            HostInfoWindow.Show(Window.GetWindow(this), row.Info.Domain, row.Info.Ip, row.Info.Country);
    }

    private async void BlockDomain_Click(object sender, RoutedEventArgs e)
    {
        if (ConnectionsList.SelectedItem is not ConnectionRowVm { Info.Domain: { } domain })
            return;
        var settings = (await App.Service.SendAsync(new Request { Op = Ops.GetSettings })).Settings;
        if (settings is null)
            return;
        if (!settings.BlockedDomains.Contains(domain, StringComparer.OrdinalIgnoreCase))
            settings.BlockedDomains.Add(domain);
        var response = await App.Service.SendAsync(new Request { Op = Ops.SetSettings, Settings = settings });
        App.Toasts.Show(response.Ok ? $"Blocked {domain}" : "Could not block the domain",
            response.Ok ? "Apps that look it up through Windows get no answer from now on. Manage blocked domains in Settings." : response.Error ?? "", null);
    }

    private async void BlockApp_Click(object sender, RoutedEventArgs e)
    {
        if (ConnectionsList.SelectedItem is not ConnectionRowVm row)
            return;
        var response = await App.Service.SendAsync(new Request { Op = Ops.SetAppMode, AppKey = row.Info.AppKey, Mode = AppModes.Block });
        if (!response.Ok)
        {
            MessageBox.Show(Window.GetWindow(this)!, response.Error, "NetMonitor", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (App.Live.GetApp(row.Info.AppKey) is { } app)
        {
            app.Mode = AppModes.Block;
            app.Blocked = true;
        }
        App.Toasts.Show($"Blocked {row.Info.AppName}", "It can no longer use the network. Change this on the Firewall Protect tab.", row.Info.AppPath);
        UpdateActionBar();
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (ConnectionsList.SelectedItem is not ConnectionRowVm row)
            return;
        var c = row.Info;
        var address = c.Ip.Contains(':') ? $"[{c.Ip}]:{c.RemotePort}" : $"{c.Ip}:{c.RemotePort}";
        try
        {
            Clipboard.SetText(c.Domain is null ? address : $"{c.Domain} ({address})");
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
        }
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            FileName = $"netmonitor-connections-{DateTime.Now:yyyy-MM-dd-HHmm}.csv",
            Filter = "CSV file (*.csv)|*.csv",
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;

        var csv = new StringBuilder("Start,End,App,Path,Domain,IP,Port,Local port,Protocol,Country,Bytes in,Bytes out,Note\r\n");
        foreach (var row in _rows)
        {
            var c = row.Info;
            csv.AppendJoin(',',
                Time(c.First), Time(c.Last), Field(c.AppName), Field(c.AppPath), Field(c.Domain), c.Ip, c.RemotePort, c.LocalPort,
                c.Protocol, Field(c.Country), c.In, c.Out, Field(c.Flag)).Append("\r\n");
        }
        try
        {
            File.WriteAllText(dialog.FileName, csv.ToString(), new UTF8Encoding(true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(Window.GetWindow(this)!, ex.Message, "NetMonitor", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        static string Time(long unix) => DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

        static string Field(string? value)
        {
            if (string.IsNullOrEmpty(value))
                return "";
            // Leading =, +, - or @ would be run as a formula by spreadsheet apps.
            if (value[0] is '=' or '+' or '-' or '@')
                value = "'" + value;
            return value.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? $"\"{value.Replace("\"", "\"\"")}\"" : value;
        }
    }
}
