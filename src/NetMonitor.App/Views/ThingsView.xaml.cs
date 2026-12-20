using System.Net;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Controls;
using NetMonitor.App.Infrastructure;
using NetMonitor.Core;

namespace NetMonitor.App.Views;

public sealed record DeviceRow(string Ip, string Mac, string DisplayName);

public partial class ThingsView : UserControl, IPage
{
    private bool _loaded;

    public ThingsView() => InitializeComponent();

    public void Activate()
    {
        if (!_loaded)
            _ = LoadAsync(sweep: true);
    }

    public void Deactivate()
    {
    }

    private async Task LoadAsync(bool sweep)
    {
        RefreshButton.IsEnabled = ScanButton.IsEnabled = false;
        StatusText.Text = sweep ? "Scanning local network…" : "Loading…";
        try
        {
            var response = await App.Service.SendAsync(new Request { Op = Ops.Devices, Flag = sweep });
            if (!response.Ok)
            {
                StatusText.Text = string.IsNullOrWhiteSpace(response.Error)
                    ? "The service could not list devices. Details are in service.log in the data folder."
                    : response.Error;
                return;
            }
            var gateways = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up)
                .SelectMany(n => n.GetIPProperties().GatewayAddresses)
                .Select(g => g.Address.ToString())
                .ToHashSet();
            var devices = (response.Devices ?? [])
                .OrderBy(d => IPAddress.TryParse(d.Ip, out var ip) ? ip.GetAddressBytes().Aggregate(0L, (a, b) => a * 256 + b) : 0)
                .Select(d => new DeviceRow(d.Ip, d.Mac, d.Name ?? FallbackName(d, gateways)))
                .ToList();
            DevicesList.ItemsSource = devices;
            StatusText.Text = $"{devices.Count} device{(devices.Count == 1 ? "" : "s")}" + (sweep && devices.Count <= 1
                ? ". Nothing else answered on this network: other devices may be asleep, or the router may isolate Wi-Fi clients (common on guest and mesh networks)."
                : "");
            _loaded = true;
        }
        finally
        {
            RefreshButton.IsEnabled = ScanButton.IsEnabled = true;
        }
    }

    private static string FallbackName(DeviceInfo device, HashSet<string> gateways)
    {
        if (gateways.Contains(device.Ip))
            return "Router";
        // Locally administered MACs are the randomised "private Wi-Fi addresses" phones and laptops use.
        if (device.Mac.Length >= 2 && Convert.ToByte(device.Mac[..2], 16) is var first && (first & 0x02) != 0)
            return "Device with a private Wi-Fi address (phone, tablet or laptop)";
        return "Unknown device";
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = LoadAsync(sweep: false);

    private void Scan_Click(object sender, RoutedEventArgs e) => _ = LoadAsync(sweep: true);
}
