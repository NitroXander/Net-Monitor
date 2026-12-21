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
    /// <summary>Search text for <see cref="Ops.ConnectionHistory"/>.</summary>
    public string? Text { get; set; }
    public ServiceSettings? Settings { get; set; }
    public FirewallChange? Firewall { get; set; }
    /// <summary>Sent with every request: seconds since the user last touched mouse or keyboard (-1 = unknown).</summary>
    public int IdleSeconds { get; set; } = -1;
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
    public bool AlertDnsBypass { get; set; } = true;
    /// <summary>Block lists written to the hosts file.</summary>
    public bool BlockAds { get; set; }
    public bool BlockMalware { get; set; }
    public List<string> BlockedDomains { get; set; } = [];
    /// <summary>ISO country codes blocked in Windows Firewall for all apps.</summary>
    public List<string> BlockedCountries { get; set; } = [];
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
}

/// <summary>Traffic so far in the current day and month (local time), for the data limit display.</summary>
public sealed class DataUsageInfo
{
    public long Today { get; set; }
    public long Month { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(Request))]
[JsonSerializable(typeof(Response))]
public sealed partial class ProtocolJson : JsonSerializerContext;
