using System.Globalization;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Windows;
using Microsoft.Win32;

namespace NetMonitor.App.Infrastructure;

public sealed record HomePlace(double Lat, double Lon, string CountryCode, string? City);

/// <summary>
/// Approximate own location, looked up from the public IP address (the lookup service sees that address, nothing else
/// is sent). Cached in the registry and refreshed every few hours or when the network changes. Opt-out in Settings.
/// </summary>
public static class HomeLocation
{
    private const string RegistryPath = @"Software\NetMonitor";
    private const string EnabledValue = "ShowLocation";
    private const string CacheValue = "HomeLocation";
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(6);

    private static readonly (string Url, string Lat, string Lon, string Country, string City)[] Providers =
    [
        ("https://ipwho.is/", "latitude", "longitude", "country_code", "city"),
        ("https://ipapi.co/json/", "latitude", "longitude", "country_code", "city"),
    ];

    private static int s_refreshing;
    private static System.Threading.Timer? s_networkDebounce;

    public static HomePlace? Current { get; private set; }
    public static bool Enabled { get; private set; } = true;

    /// <summary>Raised on the UI thread when <see cref="Current"/> changes.</summary>
    public static event Action? Changed;

    public static void Start()
    {
        var fresh = false;
        using (var key = Registry.CurrentUser.OpenSubKey(RegistryPath))
        {
            Enabled = key?.GetValue(EnabledValue) is not int enabled || enabled != 0;
            if (Enabled && key?.GetValue(CacheValue) is string cached && Parse(cached) is { } entry)
            {
                Current = entry.Place;
                fresh = DateTime.UtcNow - entry.Time < MaxAge;
            }
        }
        if (!fresh)
            _ = RefreshAsync();

        NetworkChange.NetworkAddressChanged += (_, _) =>
        {
            s_networkDebounce?.Dispose();
            s_networkDebounce = new System.Threading.Timer(_ => _ = RefreshAsync(), null, TimeSpan.FromSeconds(15), Timeout.InfiniteTimeSpan);
        };
    }

    public static void SetEnabled(bool enabled)
    {
        if (enabled == Enabled)
            return;
        Enabled = enabled;
        using (var key = Registry.CurrentUser.CreateSubKey(RegistryPath))
        {
            key.SetValue(EnabledValue, enabled ? 1 : 0, RegistryValueKind.DWord);
            if (!enabled)
                key.DeleteValue(CacheValue, throwOnMissingValue: false);
        }
        if (enabled)
            _ = RefreshAsync();
        else
            Publish(null);
    }

    public static async Task RefreshAsync()
    {
        if (!Enabled || Interlocked.Exchange(ref s_refreshing, 1) == 1)
            return;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("NetMonitor/1.0");
            foreach (var provider in Providers)
            {
                try
                {
                    using var doc = JsonDocument.Parse(await http.GetStringAsync(provider.Url).ConfigureAwait(false));
                    var root = doc.RootElement;
                    if (!root.TryGetProperty(provider.Lat, out var lat) || !root.TryGetProperty(provider.Lon, out var lon) ||
                        !root.TryGetProperty(provider.Country, out var country) || country.GetString() is not { Length: 2 } code)
                        continue;
                    var city = root.TryGetProperty(provider.City, out var c) ? c.GetString() : null;
                    var place = new HomePlace(lat.GetDouble(), lon.GetDouble(), code.ToUpperInvariant(), string.IsNullOrWhiteSpace(city) ? null : city);
                    if (!Enabled)
                        return;
                    using (var key = Registry.CurrentUser.CreateSubKey(RegistryPath))
                        key.SetValue(CacheValue, Format(place, DateTime.UtcNow));
                    Publish(place);
                    return;
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or FormatException)
                {
                }
            }
        }
        finally
        {
            Volatile.Write(ref s_refreshing, 0);
        }
    }

    private static void Publish(HomePlace? place)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            Current = place;
            Changed?.Invoke();
        });
    }

    private static string Format(HomePlace place, DateTime time) => string.Join('|',
        place.Lat.ToString("R", CultureInfo.InvariantCulture), place.Lon.ToString("R", CultureInfo.InvariantCulture),
        place.CountryCode, place.City ?? "", time.Ticks.ToString(CultureInfo.InvariantCulture));

    private static (HomePlace Place, DateTime Time)? Parse(string value)
    {
        var parts = value.Split('|');
        if (parts.Length != 5 ||
            !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var lat) ||
            !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var lon) ||
            !long.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks))
            return null;
        return (new HomePlace(lat, lon, parts[2], parts[3].Length == 0 ? null : parts[3]), new DateTime(ticks, DateTimeKind.Utc));
    }
}
