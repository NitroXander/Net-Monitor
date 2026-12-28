using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NetMonitor.Shared
{
    public static class Modes
    {
        public const string Allow = "allow";
        public const string Block = "block";
        public const string Local = "local";
        public static bool Valid(string? mode) => mode is Allow or Block or Local;
        public static string Label(string mode) => mode switch
        {
            Block => "Blocked",
            Local => "Local network only",
            _ => "Allowed"
        };
    }

    public sealed class AppRule
    {
        public string App { get; set; } = "";
        public string Inbound { get; set; } = Modes.Allow;
        public string Outbound { get; set; } = Modes.Allow;
        public long DownloadLimit { get; set; }
        public long UploadLimit { get; set; }
        public long ExpiresAt { get; set; }
        [JsonIgnore]
        public bool IsDefault => Inbound == Modes.Allow && Outbound == Modes.Allow && DownloadLimit == 0 && UploadLimit == 0;
    }

    public sealed class MonitorSettings
    {
        public bool FirewallEnabled { get; set; } = true;
        public bool BlockAll { get; set; }
        public bool AskToConnect { get; set; }
        public int RetentionDays { get; set; } = 30;
        public long DailyLimit { get; set; }
        public long MonthlyLimit { get; set; }
        public int WarningPercent { get; set; } = 80;
        public int BillingDay { get; set; } = 1;
        public bool ExcludeLocal { get; set; } = true;
        public bool NotifyNewApps { get; set; } = true;
        public bool NotifyUnusualTraffic { get; set; } = true;
        public bool NotifyDataPlan { get; set; } = true;
        public List<string> HiddenApps { get; set; } = [];
    }

    public sealed class Request
    {
        public string Op { get; set; } = "";
        public long From { get; set; }
        public long To { get; set; }
        public string? App { get; set; }
        public string? Text { get; set; }
        public bool Flag { get; set; }
        public AppRule? Rule { get; set; }
        public MonitorSettings? Settings { get; set; }
    }

    public sealed class Response
    {
        public bool Ok { get; set; } = true;
        public string? Error { get; set; }
        public Snapshot? Data { get; set; }
    }

    public sealed class Snapshot
    {
        public bool CanManage { get; set; }
        public string CaptureStatus { get; set; } = "";
        public string FirewallStatus { get; set; } = "";
        public double DownloadRate { get; set; }
        public double UploadRate { get; set; }
        public long In { get; set; }
        public long Out { get; set; }
        public long LocalIn { get; set; }
        public long LocalOut { get; set; }
        public long Today { get; set; }
        public long Month { get; set; }
        public long MonthResets { get; set; }
        public List<Point> Series { get; set; } = [];
        public List<AppUsage> Apps { get; set; } = [];
        public List<Usage> Hosts { get; set; } = [];
        public List<Usage> Types { get; set; } = [];
        public List<Usage> Countries { get; set; } = [];
        public List<Connection> Connections { get; set; } = [];
        public List<Alert> Alerts { get; set; } = [];
        public List<Metric> Hardware { get; set; } = [];
        public MonitorSettings Settings { get; set; } = new();
        public NetMonitor.Core.GeoInfo Geo { get; set; } = new();
    }

    public sealed class Point
    {
        public long Time { get; set; }
        public long In { get; set; }
        public long Out { get; set; }
    }

    public sealed class AppUsage
    {
        public string Key { get; set; } = "";
        public string Name { get; set; } = "";
        public long In { get; set; }
        public long Out { get; set; }
        public double DownloadRate { get; set; }
        public double UploadRate { get; set; }
        public bool Running { get; set; }
        public AppRule Rule { get; set; } = new();
    }

    public sealed class Usage
    {
        public string Key { get; set; } = "";
        public string Name { get; set; } = "";
        public long In { get; set; }
        public long Out { get; set; }
        public int Count { get; set; }
    }

    public sealed class Connection
    {
        public string App { get; set; } = "";
        public string AppName { get; set; } = "";
        public int Pid { get; set; }
        public string Protocol { get; set; } = "";
        public string Local { get; set; } = "";
        public int LocalPort { get; set; }
        public string Remote { get; set; } = "";
        public int RemotePort { get; set; }
        public string State { get; set; } = "";
        public string Host { get; set; } = "";
        public string Country { get; set; } = "";
        public long FirstSeen { get; set; }
        public long LastSeen { get; set; }
        public long In { get; set; }
        public long Out { get; set; }
    }

    public sealed class Alert
    {
        public long Id { get; set; }
        public long Time { get; set; }
        public string Kind { get; set; } = "";
        public string Message { get; set; } = "";
        public bool Read { get; set; }
    }

    public sealed class Metric
    {
        public string Name { get; set; } = "";
        public string Value { get; set; } = "";
        public double Percent { get; set; } = -1;
    }

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
    [JsonSerializable(typeof(Request))]
    [JsonSerializable(typeof(Response))]
    [JsonSerializable(typeof(SavedState))]
    public sealed partial class JsonContext : JsonSerializerContext;

    public sealed class SavedState
    {
        public MonitorSettings Settings { get; set; } = new();
        public List<AppRule> Rules { get; set; } = [];
        public Dictionary<string, string> Apps { get; set; } = [];
        public Dictionary<string, string> Notified { get; set; } = [];
        public string HostsHash { get; set; } = "";
    }

    public static class Wire
    {
        public const string DefaultSocket = "/run/netmonitor/netmonitor.sock";
        public const int MaxRequest = 256 * 1024;
        public const int MaxResponse = 32 * 1024 * 1024;

        public static async Task<string?> ReadLineAsync(Stream stream, int max, CancellationToken ct)
        {
            using var ms = new MemoryStream();
            var buffer = new byte[8192];
            // Each connection carries exactly one request and one response.
            while (true)
            {
                var n = await stream.ReadAsync(buffer, ct);
                if (n == 0)
                {
                    if (ms.Length == 0) return null;
                    throw new IOException("Connection closed before the message ended.");
                }
                var end = Array.IndexOf(buffer, (byte)'\n', 0, n);
                var count = end >= 0 ? end : n;
                if (ms.Length + count > max) throw new IOException("IPC message is too large.");
                ms.Write(buffer, 0, count);
                if (end >= 0) return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            }
        }

        public static async Task WriteAsync(Stream stream, string text, CancellationToken ct)
        {
            var bytes = Encoding.UTF8.GetBytes(text + "\n");
            await stream.WriteAsync(bytes, ct);
            await stream.FlushAsync(ct);
        }

        public static async Task<Snapshot> SendAsync(string path, Request request, CancellationToken ct = default)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), timeout.Token);
            await using var stream = new NetworkStream(socket, ownsSocket: false);
            await WriteAsync(stream, JsonSerializer.Serialize(request, JsonContext.Default.Request), timeout.Token);
            var line = await ReadLineAsync(stream, MaxResponse, timeout.Token) ?? throw new IOException("The service closed the connection.");
            var response = JsonSerializer.Deserialize(line, JsonContext.Default.Response) ?? throw new IOException("Invalid service response.");
            if (!response.Ok) throw new InvalidOperationException(response.Error ?? "The service refused the request.");
            return response.Data ?? new Snapshot();
        }
    }

    public static class NetUtil
    {
        public static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        public static IPAddress Normalize(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;

        public static readonly string[] LocalV4 =
        [
            "10.0.0.0/8", "127.0.0.0/8", "169.254.0.0/16", "172.16.0.0/12",
            "192.168.0.0/16", "224.0.0.0/4", "255.255.255.255/32"
        ];
        public static readonly string[] LocalV6 = ["::1/128", "fe80::/10", "fc00::/7", "ff00::/8"];

        public static bool IsLocal(IPAddress ip)
        {
            ip = Normalize(ip);
            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                var b = ip.GetAddressBytes();
                return b[0] == 10 || b[0] == 127 || (b[0] == 169 && b[1] == 254)
                    || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                    || (b[0] == 192 && b[1] == 168) || b[0] >= 224;
            }
            var v = ip.GetAddressBytes();
            return IPAddress.IPv6Loopback.Equals(ip) || ip.IsIPv6LinkLocal || ip.IsIPv6Multicast || (v[0] & 0xfe) == 0xfc;
        }

        public static DateTime MonthStart(DateTime now, int day)
        {
            day = Math.Clamp(day, 1, 28);
            var start = new DateTime(now.Year, now.Month, day);
            return now.Date < start ? start.AddMonths(-1) : start;
        }

        public static long Unix(DateTime local) => new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Local)).ToUnixTimeSeconds();

        public static string Time(long unix) => unix <= 0 ? "" :
            DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    }

    public sealed class UpdateResult
    {
        public bool Available { get; set; }
        public bool Success { get; set; }
        public string Message { get; set; } = "";
        public string? Url { get; set; }
        public string? Version { get; set; }
    }

    public static class Updates
    {
        public const string Releases = "https://github.com/NitroXander/Net-Monitor/releases";
        private static readonly HttpClient Http = Create();

        private static HttpClient Create()
        {
            var c = new HttpClient { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 2 * 1024 * 1024 };
            c.DefaultRequestHeaders.UserAgent.ParseAdd("NetMonitor-CrossPlatform/1.0");
            c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            return c;
        }

        public static bool IsDue(string frequency, DateTimeOffset? last, DateTimeOffset now)
        {
            if (frequency == "never") return false;
            if (last is null) return true;
            if (last > now) return true;
            var next = frequency switch
            {
                "weekly" => last.Value.AddDays(7),
                "monthly" => last.Value.AddMonths(1),
                _ => last.Value.AddDays(1)
            };
            return now >= next;
        }

        public static Version? ParseVersion(string? tag)
        {
            if (string.IsNullOrWhiteSpace(tag)) return null;
            tag = tag.Trim();
            if (tag[0] is 'v' or 'V') tag = tag[1..];
            var plus = tag.IndexOf('+');
            if (plus >= 0) tag = tag[..plus];
            if (!System.Text.RegularExpressions.Regex.IsMatch(tag, @"^\d{1,5}(\.\d{1,5}){1,3}$")) return null;
            if (!System.Version.TryParse(tag, out var v)) return null;
            return new Version(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));
        }

        public static UpdateResult Parse(string json, string current)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if ((root.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True) ||
                (root.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.True))
                return new() { Success = true, Message = "No newer stable release is available." };
            var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() : null;
            var latest = ParseVersion(tag);
            var mine = ParseVersion(current);
            if (latest is null || mine is null)
                return new() { Message = "The release version could not be read." };
            if (latest > mine)
                return new()
                {
                    Success = true, Available = true, Version = tag,
                    Message = $"NetMonitor {tag} is available.",
                    Url = $"{Releases}/tag/{Uri.EscapeDataString(tag!.Trim())}"
                };
            return new() { Success = true, Message = $"NetMonitor {current} is up to date." };
        }

        public static async Task<UpdateResult> CheckAsync(string current)
        {
            try
            {
                using var r = await Http.GetAsync("https://api.github.com/repos/NitroXander/Net-Monitor/releases/latest");
                if (r.StatusCode == HttpStatusCode.NotFound)
                    return new() { Success = true, Message = "No published release was found on GitHub." };
                if (r.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                    return new() { Message = "GitHub is limiting requests. Try again later." };
                r.EnsureSuccessStatusCode();
                return Parse(await r.Content.ReadAsStringAsync(), current);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
            {
                return new() { Message = "Could not check for updates: " + ex.Message };
            }
        }
    }
}
