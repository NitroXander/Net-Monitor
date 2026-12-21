using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using NetMonitor.App.Infrastructure;
using NetMonitor.Core;

namespace NetMonitor.App.Views;

public sealed record DeviceRow(string Ip, string Mac, string Name, string Description, string Glyph);

/// <summary>Network Scanner: devices on the local network, with an optional scan every 10 minutes.</summary>
public partial class ThingsView : UserControl, IPage
{
    private const string RegistryPath = @"Software\NetMonitor";
    private const string AutoScanValue = "AutoScan";
    private const string RouterGlyph = "\uE968";
    private const string ComputerGlyph = "\uE7F8";
    private const string PhoneGlyph = "\uE8EA";
    private const string DeviceGlyph = "\uE977";

    private readonly DispatcherTimer _autoScan = new() { Interval = TimeSpan.FromMinutes(10) };
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(30) };
    private List<DeviceRow> _devices = [];
    private bool _loaded;
    private bool _scanning;

    public ThingsView()
    {
        InitializeComponent();
        _autoScan.Tick += (_, _) => _ = LoadAsync(sweep: true);
        _clock.Tick += (_, _) => ShowScannedTime();
        AutoScanSwitch.IsChecked = LoadAutoScan();
        if (AutoScanSwitch.IsChecked == true)
            _autoScan.Start();
    }

    public void Activate()
    {
        _clock.Start();
        _ = ShowNetworkNameAsync();
        if (!_loaded)
            _ = LoadAsync(sweep: true);
        ShowScannedTime();
    }

    public void Deactivate() => _clock.Stop();

    private async Task LoadAsync(bool sweep)
    {
        if (_scanning)
            return;
        _scanning = true;
        ScanButton.IsEnabled = false;
        ScannedText.Text = sweep ? "Scanning…" : "Loading…";
        try
        {
            var response = await App.Service.SendAsync(new Request { Op = Ops.Devices, Flag = sweep });
            if (!response.Ok)
            {
                _devices = [];
                Render();
                EmptyText.Text = string.IsNullOrWhiteSpace(response.Error)
                    ? "The service could not list devices. Details are in service.log in the data folder."
                    : response.Error;
                return;
            }
            var (gateways, self) = LocalAddresses();
            var devices = (response.Devices ?? []).Where(d => !self.ContainsKey(d.Ip)).ToList();
            var rows = devices.Select(d => Describe(d, gateways)).ToList();
            rows.AddRange(self.Select(s => new DeviceRow(s.Key, s.Value, Environment.MachineName, "This computer", ComputerGlyph)));
            _devices = rows.OrderBy(r => SortKey(r.Ip)).ToList();
            _loaded = true;
            DeviceState.Set(_devices.Count);
            Render();
            if (sweep && devices.Count == 0)
                EmptyText.Text = "Nothing else answered on this network: other devices may be asleep, or the router may isolate Wi-Fi clients (common on guest and mesh networks).";
        }
        finally
        {
            _scanning = false;
            ScanButton.IsEnabled = true;
            ShowScannedTime();
        }
    }

    private void Render()
    {
        var text = SearchBox.Text.Trim();
        var shown = text.Length == 0 ? _devices : _devices.Where(d =>
            d.Name.Contains(text, StringComparison.OrdinalIgnoreCase) || d.Description.Contains(text, StringComparison.OrdinalIgnoreCase) ||
            d.Ip.Contains(text, StringComparison.OrdinalIgnoreCase) || d.Mac.Contains(text, StringComparison.OrdinalIgnoreCase)).ToList();
        DevicesList.ItemsSource = shown;
        EmptyText.Text = shown.Count > 0 ? "" : _devices.Count > 0 ? "No devices match your search." : "";
        CountText.Text = _devices.Count == 0 ? "" : $"{_devices.Count} device{(_devices.Count == 1 ? "" : "s")} on this network";
    }

    private void ShowScannedTime()
    {
        if (_scanning)
            return;
        if (DeviceState.ScannedAt is not { } at)
        {
            ScannedText.Text = "";
            return;
        }
        var minutes = (int)(DateTime.Now - at).TotalMinutes;
        ScannedText.Text = minutes < 1 ? "Scanned just now" : minutes == 1 ? "Scanned 1 minute ago" : $"Scanned {minutes} minutes ago";
    }

    private static DeviceRow Describe(DeviceInfo device, HashSet<string> gateways)
    {
        if (gateways.Contains(device.Ip))
            return new DeviceRow(device.Ip, device.Mac, device.Name ?? "Router", "Router (default gateway)", RouterGlyph);
        // Locally administered MACs are the randomised "private Wi-Fi addresses" phones and laptops use.
        if (device.Mac.Length >= 2 && byte.TryParse(device.Mac[..2], System.Globalization.NumberStyles.HexNumber, null, out var first) && (first & 0x02) != 0)
            return new DeviceRow(device.Ip, device.Mac, device.Name ?? "Private device", "Private Wi-Fi address (phone, tablet or laptop)", PhoneGlyph);
        return new DeviceRow(device.Ip, device.Mac, device.Name ?? "Unknown device", device.Name is null ? "No name was announced on the network" : "Network device", DeviceGlyph);
    }

    /// <summary>Default gateways, and this computer's IPv4 addresses (with their MAC) on networks that have a gateway.</summary>
    private static (HashSet<string> Gateways, Dictionary<string, string> Self) LocalAddresses()
    {
        var gateways = new HashSet<string>();
        var self = new Dictionary<string, string>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;
            var props = nic.GetIPProperties();
            var gws = props.GatewayAddresses.Where(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)).ToList();
            if (gws.Count == 0)
                continue;
            gateways.UnionWith(gws.Select(g => g.Address.ToString()));
            var mac = string.Join(":", nic.GetPhysicalAddress().GetAddressBytes().Select(b => b.ToString("x2")));
            foreach (var address in props.UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork))
                self[address.Address.ToString()] = mac;
        }
        return (gateways, self);
    }

    private static long SortKey(string ip) =>
        IPAddress.TryParse(ip, out var address) ? address.GetAddressBytes().Aggregate(0L, (a, b) => a * 256 + b) : long.MaxValue;

    private async Task ShowNetworkNameAsync()
    {
        var name = await Task.Run(WifiName) ?? ConnectedInterfaceName() ?? "Local network";
        NetworkName.Text = name;
    }

    private static string? WifiName()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("netsh", "wlan show interfaces")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (process is null)
                return null;
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(3000);
            var match = Regex.Match(output, @"^\s*SSID\s*:\s*(.+?)\s*$", RegexOptions.Multiline);
            return match.Success && match.Groups[1].Value.Length > 0 ? match.Groups[1].Value : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? ConnectedInterfaceName() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .FirstOrDefault(n => n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))?.Name;

    private static bool LoadAutoScan()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RegistryPath);
        return key?.GetValue(AutoScanValue) is int value && value != 0;
    }

    private void AutoScan_Click(object sender, RoutedEventArgs e)
    {
        var on = AutoScanSwitch.IsChecked == true;
        using (var key = Registry.CurrentUser.CreateSubKey(RegistryPath))
            key.SetValue(AutoScanValue, on ? 1 : 0, RegistryValueKind.DWord);
        if (on)
        {
            _autoScan.Start();
            _ = LoadAsync(sweep: true);
        }
        else
        {
            _autoScan.Stop();
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Render();
    }

    private void Scan_Click(object sender, RoutedEventArgs e) => _ = LoadAsync(sweep: true);
}
