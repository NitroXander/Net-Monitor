using System.Text.Json.Serialization;

namespace NetMonitor.Core;

public static class Ipc
{
    public const string PipeName = "NetMonitor.Service.v1";
}

public static class Ops
{
    public const string Live = "live";
    public const string Apps = "apps";
    public const string Series = "series";
    public const string AppUsage = "appUsage";
    public const string HostUsage = "hostUsage";
    public const string Alerts = "alerts";
    public const string ClearAlerts = "clearAlerts";
    public const string SetBlocked = "setBlocked";
    public const string Devices = "devices";
    public const string GetSettings = "getSettings";
    public const string SetSettings = "setSettings";
    public const string GeoStatus = "geoStatus";
    public const string GeoDownload = "geoDownload";
    public const string Map = "map";
    public const string AppStarts = "appStarts";
    public const string DataUsage = "dataUsage";
    public const string Connections = "connections";
    public const string ConnectionHistory = "connectionHistory";
    public const string SetAppMode = "setAppMode";
    public const string Protection = "protection";
    public const string TrafficTypes = "trafficTypes";
    public const string Totals = "totals";
    public const string Firewall = "firewall";
    public const string SetFirewall = "setFirewall";
    /// <summary>Hides an app from history (<see cref="Request.Flag"/> on) and deletes what was recorded for it.</summary>
    public const string SetIncognito = "setIncognito";
    /// <summary>Looks up the app's file hash on VirusTotal now (needs an API key in settings).</summary>
    public const string CheckVirusTotal = "checkVirusTotal";
    /// <summary>Connections Windows Firewall blocked in [From, To] (needs <see cref="ServiceSettings.LogBlocked"/>).</summary>
    public const string Blocked = "blocked";
    /// <summary>Traffic per network (Wi-Fi or wired), by local day, for From..To.</summary>
    public const string NetworkUsage = "networkUsage";
    /// <summary>Sets the settings password to <see cref="Request.Text"/> ("" removes it); needs the current one in <see cref="Request.Password"/>.</summary>
    public const string SetPassword = "setPassword";
    /// <summary>Checks <see cref="Request.Password"/> without changing anything.</summary>
    public const string CheckPassword = "checkPassword";

    /// <summary>Sets an app's speed limit: <see cref="Request.Flag"/> = incoming, <see cref="Request.RateBits"/> = bits per second (0 removes it).</summary>
    public const string SetRateLimit = "setRateLimit";
    /// <summary>Installs an official newer release: <see cref="Request.Text"/> = release tag, <see cref="Request.Path"/> = downloaded zip.</summary>
    public const string ApplyUpdate = "applyUpdate";

    /// <summary>Operations that change protection or settings; refused without the password once one is set.</summary>
    public static bool NeedsPassword(string op) => op is SetSettings or SetFirewall or SetAppMode or SetBlocked or SetIncognito
        or ClearAlerts or SetPassword or SetRateLimit or ApplyUpdate;
}

/// <summary>Firewall treatment of one app (<see cref="AppInfo.Mode"/>).</summary>
public static class AppModes
{
    public const int Allow = 0;
    public const int Block = 1;
    public const int BlockInbound = 2;
    public const int LocalOnly = 3;
    public const int BlockOutbound = 4;
    public const int Max = BlockOutbound;
}

/// <summary>Firewall switch, mode and profiles shown at the top of the Protect tab.</summary>
public sealed class FirewallState
{
    /// <summary>When off, NetMonitor's app rules and Block All are lifted (the chosen modes are kept).</summary>
    public bool Enabled { get; set; } = true;
    public bool BlockAll { get; set; }
    public bool AskToConnect { get; set; }
    public List<string> Profiles { get; set; } = [];
    public string ActiveProfile { get; set; } = "";
    public bool Busy { get; set; }
    /// <summary>The network this PC is on now (Wi-Fi name or adapter name), if any.</summary>
    public string? Network { get; set; }
    /// <summary>Profile switched to automatically when this PC joins <see cref="Network"/>.</summary>
    public string? AutoProfile { get; set; }
}

/// <summary>One change to <see cref="FirewallState"/>; unset members stay as they are.</summary>
public sealed class FirewallChange
{
    public bool? Enabled { get; set; }
    public bool? BlockAll { get; set; }
    public bool? AskToConnect { get; set; }
    public string? SwitchProfile { get; set; }
    /// <summary>Creates a profile that starts with the current rules, and switches to it.</summary>
    public string? CreateProfile { get; set; }
    public string? DeleteProfile { get; set; }
    /// <summary>Profile to use automatically on the current network; "" stops switching for it.</summary>
    public string? AutoProfile { get; set; }
}

/// <summary>Bytes over a time range, with the part exchanged with the local network.</summary>
public sealed class TrafficTotals
{
    public long In { get; set; }
    public long Out { get; set; }
    public long LanIn { get; set; }
    public long LanOut { get; set; }
}

public sealed class Request
{
    public string Op { get; set; } = "";
    public long Since { get; set; }
    public long From { get; set; }
    public long To { get; set; }
    public int BucketSeconds { get; set; }
    public string? AppKey { get; set; }
    public string? Path { get; set; }
    public bool Flag { get; set; }
    public int Mode { get; set; }
    public long RateBits { get; set; }
    /// <summary>For <see cref="Ops.SetRateLimit"/>: firewall mode to apply together with the limit, if it changes.</summary>
    public int? LimitMode { get; set; }
    /// <summary>For <see cref="Ops.SetAppMode"/>: revert after this many seconds; -1 = until restart; 0 = permanent.</summary>
    public int Seconds { get; set; }
    /// <summary>Search text for <see cref="Ops.ConnectionHistory"/>.</summary>
    public string? Text { get; set; }
    public ServiceSettings? Settings { get; set; }
    public FirewallChange? Firewall { get; set; }
    /// <summary>Sent with every request: seconds since the user last touched mouse or keyboard (-1 = unknown).</summary>
    public int IdleSeconds { get; set; } = -1;
    /// <summary>The settings password, for operations in <see cref="Ops.NeedsPassword"/> when one is set.</summary>
    public string? Password { get; set; }
}

public sealed class Response
{
    public bool Ok { get; set; } = true;
    public string? Error { get; set; }
    public LiveData? Live { get; set; }
    public List<AppInfo>? Apps { get; set; }
    public List<SeriesPoint>? Series { get; set; }
    public List<UsageRow>? Usage { get; set; }
    public List<AlertInfo>? Alerts { get; set; }
    public List<DeviceInfo>? Devices { get; set; }
    public ServiceSettings? Settings { get; set; }
    public GeoInfo? Geo { get; set; }
    public List<MapRow>? Map { get; set; }
    public List<AppStart>? Starts { get; set; }
    public DataUsageInfo? DataUsage { get; set; }
    public List<ConnectionInfo>? Connections { get; set; }
    public ProtectionStatus? Protection { get; set; }
    public FirewallState? Firewall { get; set; }
    public TrafficTotals? Totals { get; set; }
    public List<BlockedInfo>? Blocked { get; set; }
    /// <summary>Refused because the settings password is missing or wrong.</summary>
    public bool Locked { get; set; }
    public string? UpdateStatusPath { get; set; }

    public static Response Fail(string error) => new() { Ok = false, Error = error };
}

public sealed class GeoInfo
{
    public bool Available { get; set; }
    public bool Downloading { get; set; }
    public long UpdatedAt { get; set; }
    public string? Error { get; set; }
}

/// <summary>Traffic between one app and one country over a time range.</summary>
public sealed class MapRow
{
    public string Country { get; set; } = "";
    public string AppKey { get; set; } = "";
    public long In { get; set; }
    public long Out { get; set; }
}

/// <summary>An app starting to use the network (first traffic after a quiet period).</summary>
public sealed class AppStart
{
    public long Time { get; set; }
    public string AppKey { get; set; } = "";
}

public sealed class AppInfo
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Path { get; set; }
    public long FirstSeen { get; set; }
    public bool Blocked { get; set; }
    public int Mode { get; set; }
    /// <summary>Unix time the temporary <see cref="Mode"/> ends; -1 = at restart; 0 = not temporary.</summary>
    public long TempUntil { get; set; }
    public bool Incognito { get; set; }
    /// <summary>Download limit in bits per second; 0 = unlimited.</summary>
    public long RateIn { get; set; }
    /// <summary>Upload limit in bits per second; 0 = unlimited.</summary>
    public long RateOut { get; set; }
    public string? Sha256 { get; set; }
    /// <summary>Publisher from the file's Authenticode signature, if signed.</summary>
    public string? Signer { get; set; }
    /// <summary>VirusTotal engines that flag the file; null = no result (see <see cref="VtNote"/>).</summary>
    public int? VtMalicious { get; set; }
    public int VtTotal { get; set; }
    public long VtCheckedAt { get; set; }
    /// <summary>Why there is no result: queued, not known to VirusTotal, or an error.</summary>
    public string? VtNote { get; set; }
}

/// <summary>A connection attempt Windows Firewall blocked (Windows audit event 5157).</summary>
public sealed class BlockedInfo
{
    public long Time { get; set; }
    public string? AppPath { get; set; }
    /// <summary>"In" or "Out".</summary>
    public string Direction { get; set; } = "";
    public string RemoteIp { get; set; } = "";
    public int RemotePort { get; set; }
    public int LocalPort { get; set; }
    public string Protocol { get; set; } = "";
    public string? Country { get; set; }
    /// <summary>Identical attempts within a minute are counted together.</summary>
    public int Count { get; set; }
}

/// <summary>One connection: an app talking to one remote address and port (TCP) or remote port (UDP).</summary>
public sealed class ConnectionInfo
{
    public string AppKey { get; set; } = "";
    public string AppName { get; set; } = "";
    public string? AppPath { get; set; }
    public string Ip { get; set; } = "";
    public string? Domain { get; set; }
    public string? Country { get; set; }
    public int RemotePort { get; set; }
    public int LocalPort { get; set; }
    public string Protocol { get; set; } = "";
    public long In { get; set; }
    public long Out { get; set; }
    public long First { get; set; }
    public long Last { get; set; }
    public bool Active { get; set; }
    /// <summary>Set when the connection looks like DNS that bypasses Windows (for example "Encrypted DNS").</summary>
    public string? Flag { get; set; }
}

/// <summary>State of the block lists and country rules, shown in Settings.</summary>
public sealed class ProtectionStatus
{
    public int BlockedDomains { get; set; }
    public long ListsUpdatedAt { get; set; }
    public bool ListsBusy { get; set; }
    public string? ListsError { get; set; }
    public bool CountriesBusy { get; set; }
    public int CountryRanges { get; set; }
    public string? CountriesError { get; set; }
}

public sealed class AppTraffic
{
    public string Key { get; set; } = "";
    public long In { get; set; }
    public long Out { get; set; }
}

public sealed class LiveSample
{
    public long Seq { get; set; }
    /// <summary>Unix time in seconds.</summary>
    public long Time { get; set; }
    public long In { get; set; }
    public long Out { get; set; }
    public List<AppTraffic> Apps { get; set; } = [];
}

public sealed class LiveData
{
    public List<LiveSample> Samples { get; set; } = [];
    public long SessionIn { get; set; }
    public long SessionOut { get; set; }
    public long StartedAt { get; set; }
    public string? CaptureError { get; set; }
}

public sealed class SeriesPoint
{
    public long Time { get; set; }
    public long In { get; set; }
    public long Out { get; set; }
}

public sealed class UsageRow
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Path { get; set; }
    public long In { get; set; }
    public long Out { get; set; }
    /// <summary>Two-letter country code for host rows (from the offline GeoIP database).</summary>
    public string? Country { get; set; }
}

public sealed class AlertInfo
{
    public long Id { get; set; }
    public long Time { get; set; }
    public string Kind { get; set; } = "";
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
    public string? AppKey { get; set; }
}

public sealed class DeviceInfo
{
    public string Ip { get; set; } = "";
    public string Mac { get; set; } = "";
    public string? Name { get; set; }
}

public sealed class ServiceSettings
{
    public bool AlertOnNewApp { get; set; } = true;
    public int RetentionDays { get; set; } = 90;
    /// <summary>Lockdown: block apps the first time they use the network until the user allows them.</summary>
    public bool AskToConnect { get; set; }
    public bool AlertIdleUpload { get; set; } = true;
    public bool AlertUnusualTraffic { get; set; } = true;
    public bool AlertSystemChanges { get; set; } = true;
    /// <summary>Data caps in megabytes; 0 = no limit.</summary>
    public long DailyLimitMb { get; set; }
    public long MonthlyLimitMb { get; set; }
    /// <summary>Percentage of a data limit at which a warning is sent; 0 = only alert at 100%.</summary>
    public int DataWarningPercent { get; set; } = 80;
    /// <summary>Day of the month on which the monthly data plan starts (1-28).</summary>
    public int DataResetDay { get; set; } = 1;
    /// <summary>Count only internet traffic toward data limits.</summary>
    public bool DataExcludeLan { get; set; }
    public bool AlertDnsBypass { get; set; } = true;
    /// <summary>Block lists written to the hosts file.</summary>
    public bool BlockAds { get; set; }
    public bool BlockMalware { get; set; }
    public List<string> BlockedDomains { get; set; } = [];
    /// <summary>ISO country codes blocked in Windows Firewall for all apps.</summary>
    public List<string> BlockedCountries { get; set; } = [];
    public bool AlertNewDevice { get; set; } = true;
    /// <summary>Router hardware address (ARP spoofing) and DNS server changes, and incoming Remote Desktop.</summary>
    public bool AlertNetworkChanges { get; set; } = true;
    /// <summary>An app's file changed and is no longer signed by the same publisher (or is unsigned).</summary>
    public bool AlertAppChanges { get; set; } = true;
    /// <summary>Records connections Windows Firewall blocks (turns on Windows' firewall auditing).</summary>
    public bool LogBlocked { get; set; }
    /// <summary>
    /// The user's own VirusTotal key. Never sent back to the UI (<see cref="VirusTotalKeySet"/> says whether one is saved);
    /// when saving, null keeps the stored key and "" removes it.
    /// </summary>
    public string? VirusTotalApiKey { get; set; }
    public bool VirusTotalKeySet { get; set; }
    /// <summary>Look up every new app's file hash automatically.</summary>
    public bool VirusTotalAuto { get; set; } = true;
    /// <summary>Changes need a password (set with <see cref="Ops.SetPassword"/>; read-only here).</summary>
    public bool PasswordSet { get; set; }
}

/// <summary>Kinds of <see cref="AlertInfo.Kind"/> the UI treats specially.</summary>
public static class AlertKinds
{
    public const string NewApp = "newApp";
    public const string AskToConnect = "askToConnect";
    public const string IdleUpload = "idleUpload";
    public const string Unusual = "unusual";
    public const string DataLimit = "dataLimit";
    public const string Startup = "startup";
    public const string Hosts = "hosts";
    public const string DnsBypass = "dnsBypass";
    public const string NewDevice = "newDevice";
    /// <summary>Router address or DNS server changes, proxy changes, incoming Remote Desktop.</summary>
    public const string Network = "network";
    public const string AppChanged = "appChanged";
    public const string VirusTotal = "virusTotal";
}

/// <summary>Traffic so far in the current day and month (local time), for the data limit display.</summary>
public sealed class DataUsageInfo
{
    public long Today { get; set; }
    public long Month { get; set; }
    public long DayResets { get; set; }
    public long MonthResets { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(Request))]
[JsonSerializable(typeof(Response))]
public sealed partial class ProtocolJson : JsonSerializerContext;
