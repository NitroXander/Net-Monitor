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
    public ServiceSettings? Settings { get; set; }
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
