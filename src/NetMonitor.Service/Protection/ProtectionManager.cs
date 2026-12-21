using System.Runtime.InteropServices;
using System.Text;
using NetMonitor.Core;
using NetMonitor.Service.Firewall;
using NetMonitor.Service.Geo;
using NetMonitor.Service.Storage;

namespace NetMonitor.Service.Protection;

/// <summary>
/// Domain block lists (written to a NetMonitor section of the hosts file, so they apply to every app that uses
/// Windows' DNS client) and country blocking (Windows Firewall rules built from the GeoIP ranges).
/// </summary>
internal sealed partial class ProtectionManager : IDisposable
{
    public const string SectionBegin = "# >>> NetMonitor block list (managed by NetMonitor; change it in NetMonitor Settings)";
    public const string SectionEnd = "# <<< NetMonitor block list";

    private const int RefreshAfterDays = 7;
    private const int NamesPerLine = 9;

    public static readonly string HostsPath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "etc", "hosts");

    private static readonly (string Name, string Url)[] AdSources = [("ads", "https://raw.githubusercontent.com/StevenBlack/hosts/master/hosts")];
    private static readonly (string Name, string Url)[] MalwareSources = [("malware", "https://urlhaus.abuse.ch/downloads/hostfile/")];
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "localhost", "localhost.localdomain", "local", "broadcasthost", "ip6-localhost", "ip6-loopback", "0.0.0.0",
    };

    private readonly string _dataDirectory;
    private readonly GeoIpDatabase _geo;
    private readonly UsageStore _store;
    private readonly Func<ServiceSettings> _settings;
    private readonly SemaphoreSlim _listsGate = new(1, 1);
    private readonly SemaphoreSlim _countriesGate = new(1, 1);
    private readonly Timer _refresh;
    private volatile bool _listsBusy;
    private volatile bool _countriesBusy;
    private string? _listsError;
    private string? _countriesError;
    private int _blockedDomains;
    private long _listsUpdatedAt;
    private int _countryRanges;

    public ProtectionManager(string dataDirectory, GeoIpDatabase geo, UsageStore store, Func<ServiceSettings> settings)
    {
        _dataDirectory = dataDirectory;
        _geo = geo;
        _store = store;
        _settings = settings;
        _refresh = new Timer(_ => { if (ListsEnabled(_settings())) ApplyLists(); }, null, TimeSpan.FromHours(6), TimeSpan.FromHours(6));
    }

    public ProtectionStatus Status => new()
    {
        BlockedDomains = _blockedDomains,
        ListsUpdatedAt = _listsUpdatedAt,
        ListsBusy = _listsBusy,
        ListsError = _listsError,
        CountriesBusy = _countriesBusy,
        CountryRanges = _countryRanges,
        CountriesError = _countriesError,
    };

    public void Start()
    {
        var settings = _settings();
        if (ListsEnabled(settings) || HostsHasSection())
            ApplyLists();
        ApplyCountries();
    }

    /// <summary>Re-applies whatever changed between two settings objects.</summary>
    public void OnSettingsChanged(ServiceSettings before, ServiceSettings after)
    {
        if (before.BlockAds != after.BlockAds || before.BlockMalware != after.BlockMalware ||
            !before.BlockedDomains.SequenceEqual(after.BlockedDomains))
            ApplyLists();
        if (!before.BlockedCountries.SequenceEqual(after.BlockedCountries))
            ApplyCountries();
    }

    private static bool ListsEnabled(ServiceSettings s) => s.BlockAds || s.BlockMalware || s.BlockedDomains.Count > 0;

    // ---- Domain block lists ------------------------------------------------------------------------------

    public void ApplyLists() => _ = Task.Run(async () =>
    {
        await _listsGate.WaitAsync();
        _listsBusy = true;
        try
        {
            var settings = _settings();
            var domains = new HashSet<string>(StringComparer.Ordinal);
            var errors = new List<string>();
            var sources = (settings.BlockAds ? AdSources : []).Concat(settings.BlockMalware ? MalwareSources : []);
            foreach (var (name, url) in sources)
            {
                var (text, error) = await LoadSourceAsync(name, url);
                if (error is not null)
                    errors.Add(error);
                if (text is not null)
                    ParseHosts(text, domains);
            }
            foreach (var domain in settings.BlockedDomains)
            {
                if (NormalizeDomain(domain) is { } clean)
                    domains.Add(clean);
            }

            WriteHosts(domains);
            _blockedDomains = domains.Count;
            _listsUpdatedAt = ByteFormat.UnixNow();
            _listsError = errors.Count == 0 ? null : string.Join(" ", errors);
            Log.Info($"Block list applied: {domains.Count:N0} domains");
        }
        catch (Exception ex)
        {
            _listsError = ex is UnauthorizedAccessException or IOException
                ? $"Could not update the hosts file: {ex.Message} Security software may be protecting it."
                : ex.Message;
            Log.Error("Applying block list failed", ex);
        }
        finally
        {
            _listsBusy = false;
            _listsGate.Release();
        }
    });

    /// <summary>Cached copy of a list, downloaded again when older than a week. A stale copy is used if the download fails.</summary>
    private async Task<(string? Text, string? Error)> LoadSourceAsync(string name, string url)
    {
        var cache = Path.Combine(_dataDirectory, $"blocklist-{name}.txt");
        if (File.Exists(cache) && File.GetLastWriteTimeUtc(cache) > DateTime.UtcNow.AddDays(-RefreshAfterDays))
            return (await File.ReadAllTextAsync(cache), null);
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("NetMonitor/1.0");
            var text = await http.GetStringAsync(url);
            await File.WriteAllTextAsync(cache, text);
            return (text, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            Log.Error($"Downloading the {name} block list failed", ex);
            var message = $"The {name} list could not be downloaded ({ex.Message}).";
            return File.Exists(cache) ? (await File.ReadAllTextAsync(cache), message + " Using the previous copy.") : (null, message);
        }
    }

    /// <summary>Reads "0.0.0.0 name" / "127.0.0.1 name" lines from a hosts-format list.</summary>
    private static void ParseHosts(string text, HashSet<string> domains)
    {
        foreach (var raw in text.AsSpan().EnumerateLines())
        {
            var line = raw;
            var hash = line.IndexOf('#');
            if (hash >= 0)
                line = line[..hash];
            line = line.Trim();
            if (line.Length == 0)
                continue;
            var parts = line.ToString().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || parts[0] is not ("0.0.0.0" or "127.0.0.1"))
                continue;
            for (var i = 1; i < parts.Length; i++)
            {
                if (NormalizeDomain(parts[i]) is { } clean)
                    domains.Add(clean);
            }
        }
    }

    /// <summary>Lower-cases a domain and strips a scheme, path or leading "*."; null when it isn't a usable host name.</summary>
    public static string? NormalizeDomain(string value)
    {
        var d = value.Trim().ToLowerInvariant();
        if (d.Contains("://", StringComparison.Ordinal))
            d = d[(d.IndexOf("://", StringComparison.Ordinal) + 3)..];
        var slash = d.IndexOfAny(['/', ':']);
        if (slash >= 0)
            d = d[..slash];
        if (d.StartsWith("*.", StringComparison.Ordinal))
            d = d[2..];
        d = d.Trim('.');
        if (d.Length is 0 or > 253 || !d.Contains('.') || ReservedNames.Contains(d))
            return null;
        foreach (var c in d)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_'))
                return null;
        }
        return d;
    }

    private static bool HostsHasSection() =>
        File.Exists(HostsPath) && File.ReadAllText(HostsPath).Contains(SectionBegin, StringComparison.Ordinal);

    /// <summary>The hosts file text without NetMonitor's section, so the change watcher ignores our own edits.</summary>
    public static string WithoutSection(string text)
    {
        var begin = text.IndexOf(SectionBegin, StringComparison.Ordinal);
        if (begin < 0)
            return text;
        var end = text.IndexOf(SectionEnd, begin, StringComparison.Ordinal);
        var after = end < 0 ? text.Length : end + SectionEnd.Length;
        while (after < text.Length && text[after] is '\r' or '\n')
            after++;
        return text[..begin] + text[after..];
    }

    public static void RemoveHostsSection()
    {
        if (HostsHasSection())
            WriteHosts([]);
    }

    private static void WriteHosts(HashSet<string> domains)
    {
        var original = File.Exists(HostsPath) ? File.ReadAllText(HostsPath) : "";
        var kept = WithoutSection(original).TrimEnd('\r', '\n');
        var text = new StringBuilder(kept.Length + domains.Count * 24);
        text.Append(kept);
        if (domains.Count > 0)
        {
            if (kept.Length > 0)
                text.Append("\r\n\r\n");
            text.Append(SectionBegin).Append("\r\n");
            var sorted = domains.Order(StringComparer.Ordinal).ToList();
            for (var i = 0; i < sorted.Count; i += NamesPerLine)
                text.Append("0.0.0.0 ").AppendJoin(' ', sorted.Skip(i).Take(NamesPerLine)).Append("\r\n");
            text.Append(SectionEnd);
        }
        text.Append("\r\n");

        var updated = text.ToString();
        if (updated == original)
            return;
        File.WriteAllText(HostsPath, updated, new UTF8Encoding(false));
        DnsFlushResolverCache();
    }

    [LibraryImport("dnsapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DnsFlushResolverCache();

    // ---- Country blocking --------------------------------------------------------------------------------

    public void ApplyCountries() => _ = Task.Run(async () =>
    {
        await _countriesGate.WaitAsync();
        _countriesBusy = true;
        try
        {
            var wanted = _settings().BlockedCountries.Select(c => c.ToUpperInvariant()).ToHashSet();
            var applied = (_store.GetState("countries.applied") ?? "")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries).ToHashSet();

            foreach (var country in applied.Except(wanted).ToList())
            {
                FirewallManager.SetCountryRules(country, []);
                applied.Remove(country);
                Log.Info($"Unblocked country {country}");
            }

            string? error = null;
            var total = 0;
            foreach (var country in wanted)
            {
                if (applied.Contains(country) && FirewallManager.HasCountryRules(country))
                {
                    total += _geo.Ranges(country)?.Count ?? 0;
                    continue;
                }
                var ranges = _geo.Ranges(country);
                if (ranges is null)
                {
                    error = "Country blocking needs the GeoIP database. Download it from the Map view on the Graph tab.";
                    continue;
                }
                if (ranges.Count == 0)
                {
                    error = $"No address ranges are known for '{country}'.";
                    continue;
                }
                FirewallManager.SetCountryRules(country, ranges);
                applied.Add(country);
                total += ranges.Count;
                Log.Info($"Blocked country {country} ({ranges.Count:N0} ranges)");
            }
            _store.SetState("countries.applied", string.Join('\n', applied));
            _countryRanges = total;
            _countriesError = error;
        }
        catch (Exception ex)
        {
            _countriesError = ex.Message;
            Log.Error("Applying country blocks failed", ex);
        }
        finally
        {
            _countriesBusy = false;
            _countriesGate.Release();
        }
    });

    public void Dispose() => _refresh.Dispose();
}
