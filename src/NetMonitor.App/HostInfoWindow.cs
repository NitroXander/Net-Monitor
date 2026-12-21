using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using NetMonitor.App.Controls;
using NetMonitor.App.Infrastructure;

namespace NetMonitor.App;

/// <summary>
/// Who an address belongs to: reverse DNS plus the registry record (network name, owner, abuse contact) from RDAP,
/// the structured successor to whois. Looked up only when the user asks.
/// </summary>
public sealed class HostInfoWindow : Window
{
    private static readonly HttpClient s_http = CreateClient();
    private readonly Grid _grid = new();
    private readonly TextBlock _status;
    private readonly string _ip;
    private readonly string? _domain;

    private static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("NetMonitor (open source)");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/rdap+json");
        return http;
    }

    private HostInfoWindow(string? domain, string ip, string? country)
    {
        _ip = ip;
        _domain = domain;
        Title = "Host details";
        Width = 520;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = new System.Windows.Media.FontFamily("Segoe UI");
        FontSize = 13;
        SetResourceReference(BackgroundProperty, "ToastBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        SourceInitialized += (_, _) => ThemeManager.ApplyTitleBar(this);

        _grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
        _grid.ColumnDefinitions.Add(new ColumnDefinition());
        AddRow("Host", domain ?? ip);
        if (domain is not null)
            AddRow("Address", ip);
        if (country is { Length: 2 } code)
            AddRow("Country", $"{WorldData.CountryName(code)} ({code})");

        _status = new TextBlock { Style = (Style)FindResource("SubText"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
        var open = new Button { Content = "Open record in browser", Margin = new Thickness(0, 0, 8, 0) };
        open.Click += (_, _) => Process.Start(new ProcessStartInfo($"https://rdap.org/ip/{_ip}") { UseShellExecute = true });
        var close = new Button { Content = "Close", MinWidth = 84, IsCancel = true, IsDefault = true };
        close.Click += (_, _) => Close();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(open);
        buttons.Children.Add(close);

        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(_grid);
        panel.Children.Add(_status);
        panel.Children.Add(buttons);
        Content = panel;

        if (!IPAddress.TryParse(ip, out var address) || IsPrivate(address))
        {
            open.IsEnabled = false;
            _status.Text = "A private address on your local network (or this PC); it isn't registered publicly.";
            Loaded += async (_, _) => await ReverseDnsAsync(address);
        }
        else
        {
            _status.Text = "Looking up\u2026 (sends only this address to rdap.org, which forwards to the regional internet registry)";
            Loaded += async (_, _) =>
            {
                await ReverseDnsAsync(address);
                await LookupAsync();
            };
        }
    }

    public static void Show(Window? owner, string? domain, string ip, string? country) =>
        new HostInfoWindow(domain, ip, country) { Owner = owner }.Show();

    private void AddRow(string label, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;
        var row = _grid.RowDefinitions.Count;
        _grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var name = new TextBlock { Text = label, Style = (Style)FindResource("SubText"), Margin = new Thickness(0, 3, 10, 3), VerticalAlignment = VerticalAlignment.Top };
        // A read-only TextBox so values can be selected and copied.
        var text = new TextBox
        {
            Text = value,
            IsReadOnly = true,
            BorderThickness = new Thickness(0),
            BorderBrush = System.Windows.Media.Brushes.Transparent,
            Background = System.Windows.Media.Brushes.Transparent,
            TextWrapping = TextWrapping.Wrap,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 3, 0, 3),
        };
        text.SetResourceReference(ForegroundProperty, "TextBrush");
        Grid.SetRow(name, row);
        Grid.SetRow(text, row);
        Grid.SetColumn(text, 1);
        _grid.Children.Add(name);
        _grid.Children.Add(text);
    }

    private async Task ReverseDnsAsync(IPAddress? address)
    {
        if (address is null)
            return;
        try
        {
            var entry = await Dns.GetHostEntryAsync(address);
            if (!string.IsNullOrEmpty(entry.HostName) && entry.HostName != _ip &&
                !string.Equals(entry.HostName, _domain, StringComparison.OrdinalIgnoreCase))
                AddRow("Reverse DNS", entry.HostName);
        }
        catch (SocketException)
        {
        }
    }

    private async Task LookupAsync()
    {
        try
        {
            using var response = await s_http.GetAsync($"https://rdap.org/ip/{_ip}");
            if (!response.IsSuccessStatusCode)
            {
                _status.Text = $"The registry didn't return a record ({(int)response.StatusCode}).";
                return;
            }
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            AddRow("Network", Join(Str(root, "name"), Str(root, "handle")));
            AddRow("Address range", Str(root, "startAddress") is { } start && Str(root, "endAddress") is { } end ? $"{start} \u2013 {end}" : null);
            AddRow("Owner", Entity(root, "registrant") ?? Entity(root, "administrative"));
            AddRow("Abuse contact", EntityEmail(root, "abuse"));
            AddRow("Registered", Event(root, "registration"));
            AddRow("Registry", Str(root, "port43"));
            _status.Text = "From the regional internet registry via rdap.org. The owner of an address range is often a hosting or cloud company rather than the website itself.";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _status.Text = "Couldn't reach rdap.org: " + ex.Message;
        }
    }

    private static string? Join(string? a, string? b) => a is null ? b : b is null || a == b ? a : $"{a} ({b})";

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string? Event(JsonElement root, string action)
    {
        if (!root.TryGetProperty("events", out var events) || events.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var e in events.EnumerateArray())
        {
            if (Str(e, "eventAction") == action && DateTimeOffset.TryParse(Str(e, "eventDate"), out var date))
                return date.ToLocalTime().ToString("d MMM yyyy");
        }
        return null;
    }

    /// <summary>Entities with the role, searched depth-first (registries nest contacts under the organisation).</summary>
    private static IEnumerable<JsonElement> Entities(JsonElement e, string role)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("entities", out var list) || list.ValueKind != JsonValueKind.Array)
            yield break;
        foreach (var entity in list.EnumerateArray())
        {
            if (entity.TryGetProperty("roles", out var roles) && roles.ValueKind == JsonValueKind.Array &&
                roles.EnumerateArray().Any(r => r.GetString() == role))
                yield return entity;
            foreach (var nested in Entities(entity, role))
                yield return nested;
        }
    }

    private static string? Entity(JsonElement root, string role) =>
        Entities(root, role).Select(e => VCard(e, "fn") ?? Str(e, "handle")).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));

    private static string? EntityEmail(JsonElement root, string role) =>
        Entities(root, role).Select(e => VCard(e, "email")).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));

    /// <summary>Reads a property from a jCard: ["vcard", [[name, params, type, value], ...]].</summary>
    private static string? VCard(JsonElement entity, string property)
    {
        if (!entity.TryGetProperty("vcardArray", out var card) || card.ValueKind != JsonValueKind.Array || card.GetArrayLength() < 2)
            return null;
        foreach (var item in card[1].EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Array && item.GetArrayLength() >= 4 && item[0].GetString() == property &&
                item[3].ValueKind == JsonValueKind.String)
                return item[3].GetString();
        }
        return null;
    }

    private static bool IsPrivate(IPAddress address)
    {
        if (IPAddress.IsLoopback(address))
            return true;
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6UniqueLocal || address.IsIPv6Multicast;
        var b = address.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) ||
               (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] is >= 64 and <= 127) || b[0] >= 224;
    }
}
