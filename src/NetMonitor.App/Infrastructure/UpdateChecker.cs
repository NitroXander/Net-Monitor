using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Threading;
using Microsoft.Win32;

namespace NetMonitor.App.Infrastructure;

public enum UpdateFrequency { Daily, Weekly, Monthly, Never }

public enum UpdateStatus { Available, UpToDate, NoRelease, Failed }

public sealed record UpdateResult(UpdateStatus Status, string Message, string? Version = null, string? Url = null, string? Notes = null,
    NetMonitor.Core.UpdateRelease? Release = null);

/// <summary>Checks GitHub releases for a newer version of NetMonitor.</summary>
public static partial class UpdateChecker
{
    public const string ReleasesUrl = "https://github.com/NitroXander/Net-Monitor/releases";
    private const string ApiUrl = "https://api.github.com/repos/NitroXander/Net-Monitor/releases/latest";
    private const string RegistryPath = @"Software\NetMonitor";

    private static readonly DispatcherTimer Timer = new() { Interval = TimeSpan.FromSeconds(10) };
    private static Task<UpdateResult>? s_running;
    private static DateTimeOffset? s_retryAfter;
    private static UpdateResult? s_pendingNotification;
    private static bool s_started;

    public static event Action? Changed;
    public static UpdateResult? LastResult { get; private set; }
    public static bool IsChecking => s_running is { IsCompleted: false };

    public static Version CurrentVersion
    {
        get
        {
            var v = typeof(UpdateChecker).Assembly.GetName().Version ?? new Version(0, 0, 0);
            return Normalize(v);
        }
    }

    public static string CurrentVersionText => CurrentVersion.ToString(3);

    public static UpdateFrequency Frequency
    {
        get
        {
            var value = Read("UpdateCheckFrequency") as string;
            return Enum.TryParse<UpdateFrequency>(value, out var frequency) && Enum.IsDefined(frequency) && !int.TryParse(value, out _)
                ? frequency
                : UpdateFrequency.Daily;
        }
    }

    public static DateTimeOffset? LastCheck =>
        Read("UpdateLastCheck") is long ticks && ticks > 0 && ticks <= DateTimeOffset.MaxValue.UtcTicks
            ? new DateTimeOffset(ticks, TimeSpan.Zero)
            : null;

    public static void Start()
    {
        if (s_started)
            return;
        s_started = true;
        Timer.Tick += async (_, _) =>
        {
            Timer.Interval = TimeSpan.FromMinutes(1);
            await CheckIfDueAsync();
        };
        Timer.Start();
    }

    public static void Stop()
    {
        Timer.Stop();
        s_started = false;
    }

    public static string? SetFrequency(UpdateFrequency frequency)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryPath);
            key.SetValue("UpdateCheckFrequency", frequency.ToString(), RegistryValueKind.String);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        {
            return "Could not save the update checking setting: " + ex.Message;
        }
        if (frequency == UpdateFrequency.Never)
            s_pendingNotification = null;
        s_retryAfter = null;
        Changed?.Invoke();
        if (s_started)
            _ = CheckIfDueAsync();
        return null;
    }

    internal static bool IsDue(UpdateFrequency frequency, DateTimeOffset? last, DateTimeOffset now)
    {
        if (frequency == UpdateFrequency.Never)
            return false;
        if (last is not { } previous || previous > now)
            return true;
        var next = frequency switch
        {
            UpdateFrequency.Weekly => previous.AddDays(7),
            UpdateFrequency.Monthly => previous.AddMonths(1),
            _ => previous.AddDays(1),
        };
        return now >= next;
    }

    private static async Task CheckIfDueAsync()
    {
        try
        {
            if (!s_started || Frequency == UpdateFrequency.Never)
                return;
            ShowPendingNotification();
            var now = DateTimeOffset.UtcNow;
            if (IsChecking || !IsDue(Frequency, LastCheck, now))
                return;
            if (s_retryAfter is { } retry && now < retry && retry - now <= TimeSpan.FromHours(1))
                return;

            var result = await CheckAsync();
            if (!s_started || Frequency == UpdateFrequency.Never)
                return;
            if (result.Status == UpdateStatus.Available)
            {
                if (Read("UpdateNotifiedVersion") as string != result.Version && !IsSkipped(result.Version) &&
                    UpdateInstaller.Pending?.Version != result.Version)
                    s_pendingNotification = result;
                ShowPendingNotification();
            }
            else if (result.Status is UpdateStatus.UpToDate or UpdateStatus.NoRelease)
                s_pendingNotification = null;
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }
    }

    private static void ShowPendingNotification()
    {
        if (s_pendingNotification is not { } update || AlertState.Snoozed || Frequency == UpdateFrequency.Never)
            return;
        s_pendingNotification = null;
        if (IsSkipped(update.Version))
            return;
        Write("UpdateNotifiedVersion", update.Version ?? "", RegistryValueKind.String);
        var notes = Summary(update.Notes);
        var detail = $"You are using version {CurrentVersionText}.\n\nWhat's new:\n{notes}";
        App.Toasts.ShowDetailed($"NetMonitor {update.Version} is available", detail, () => UpdateDialog.ShowUpdate(null, update),
            new ToastAction("Download update", () => UpdateDialog.ShowUpdate(null, update, download: true), Primary: true),
            new ToastAction("Skip version", () => UpdateInstaller.Skip(update)));
    }

    internal static string Summary(string? notes)
    {
        if (string.IsNullOrWhiteSpace(notes))
            return "No release notes were provided.";
        var lines = new List<string>();
        foreach (var raw in notes.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
                continue;
            line = Regex.Replace(line, @"!\[[^\]]*\]\([^)]*\)", "");
            line = Regex.Replace(line, @"\[([^\]]+)\]\([^)]*\)", "$1");
            line = Regex.Replace(line, @"^#{1,6}\s*", "");
            line = Regex.Replace(line, @"^[-*+]\s+", "• ");
            line = line.Replace("**", "").Replace("`", "").Trim();
            if (line.Length > 0)
                lines.Add(line);
        }
        var text = string.Join("\n", lines.Take(5));
        if (text.Length > 360)
        {
            var cut = text.LastIndexOfAny([' ', '\n'], 357);
            text = text[..(cut > 200 ? cut : 357)].TrimEnd() + "…";
        }
        else if (lines.Count > 5)
            text += "\n…";
        return text.Length > 0 ? text : "No release notes were provided.";
    }

    internal static string PlainNotes(string notes)
    {
        var output = new List<string>();
        foreach (var raw in notes.Replace("\r", "").Trim().Split('\n'))
        {
            var line = raw;
            line = Regex.Replace(line, @"!\[[^\]]*\]\([^)]*\)", "");
            line = Regex.Replace(line, @"\[([^\]]+)\]\([^)]*\)", "$1");
            line = Regex.Replace(line, @"^\s*#{1,6}\s*", "");
            line = Regex.Replace(line, @"^(\s*)[-*+]\s+", "$1• ");
            line = line.Replace("**", "").Replace("`", "");
            output.Add(line);
        }
        return string.Join("\n", output);
    }

    public static bool IsSkipped(string? version) =>
        version is not null && Read("UpdateSkippedVersion") as string == version;

    internal static string? SetSkipped(string? version)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryPath);
            if (version is null)
                key.DeleteValue("UpdateSkippedVersion", throwOnMissingValue: false);
            else
                key.SetValue("UpdateSkippedVersion", version, RegistryValueKind.String);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        {
            return "Could not save the skipped version: " + ex.Message;
        }
        if (version is not null && s_pendingNotification?.Version == version)
            s_pendingNotification = null;
        return null;
    }

    internal static void NotifyChanged() => Changed?.Invoke();

    /// <summary>Checks now. A check already in progress is reused.</summary>
    public static Task<UpdateResult> CheckAsync()
    {
        if (s_running is { IsCompleted: false } running)
            return running;
        s_running = RunCheckAsync();
        Changed?.Invoke();
        return s_running;
    }

    private static async Task<UpdateResult> RunCheckAsync()
    {
        await Task.Yield();
        UpdateResult result;
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 2 * 1024 * 1024 };
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("NetMonitor", CurrentVersionText));
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            using var response = await client.GetAsync(ApiUrl);
            if (response.StatusCode == HttpStatusCode.NotFound)
                result = new UpdateResult(UpdateStatus.NoRelease, "No published release was found on GitHub.");
            else if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                result = new UpdateResult(UpdateStatus.Failed, "GitHub is limiting requests right now. Try again later.");
            else
            {
                response.EnsureSuccessStatusCode();
                var json = await response.Content.ReadAsStringAsync();
                result = ParseRelease(json, CurrentVersion);
            }
        }
        catch (TaskCanceledException)
        {
            result = new UpdateResult(UpdateStatus.Failed, "GitHub did not respond in time. Check your internet connection and try again.");
        }
        catch (HttpRequestException)
        {
            result = new UpdateResult(UpdateStatus.Failed, "Could not connect to GitHub. Check your internet connection and try again.");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException)
        {
            result = new UpdateResult(UpdateStatus.Failed, "GitHub returned an unexpected response. Try again later.");
        }

        if (result.Status == UpdateStatus.Failed)
            s_retryAfter = DateTimeOffset.UtcNow.AddHours(1);
        else
        {
            s_retryAfter = null;
            Write("UpdateLastCheck", DateTimeOffset.UtcNow.UtcTicks, RegistryValueKind.QWord);
        }
        LastResult = result;
        s_running = null;
        Changed?.Invoke();
        return result;
    }

    [GeneratedRegex(@"^[vV]?(\d{1,5}(?:\.\d{1,5}){1,3})$")]
    private static partial Regex VersionPattern();

    internal static Version? ParseVersion(string? tag)
    {
        if (tag is null)
            return null;
        var match = VersionPattern().Match(tag.Trim());
        return match.Success && Version.TryParse(match.Groups[1].Value, out var version) ? Normalize(version) : null;
    }

    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));

    internal static UpdateResult ParseRelease(string json, Version current)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException("Expected a release object.");
        if (Flag(root, "draft") || Flag(root, "prerelease"))
            return new UpdateResult(UpdateStatus.UpToDate, $"NetMonitor {Format(current)} is up to date.");

        var tag = Text(root, "tag_name");
        if (ParseVersion(tag) is not { } latest)
            return new UpdateResult(UpdateStatus.Failed, "The latest GitHub release has an unrecognized version number.");
        if (latest <= Normalize(current))
            return new UpdateResult(UpdateStatus.UpToDate, $"NetMonitor {Format(current)} is up to date.");

        var version = Format(latest);
        NetMonitor.Core.UpdateRelease? release = null;
        try
        {
            release = NetMonitor.Core.UpdatePackage.Parse(json);
        }
        catch (InvalidDataException)
        {
            // The release can still be shown; downloading reports the reason.
        }
        return new UpdateResult(UpdateStatus.Available, $"NetMonitor {version} is available.", version,
            $"{ReleasesUrl}/tag/{Uri.EscapeDataString(tag!.Trim())}", Text(root, "body"), release);
    }

    private static string Format(Version v) => v.Revision > 0 ? v.ToString(4) : v.ToString(3);

    private static bool Flag(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public static void OpenRelease(string? url = null)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url ?? ReleasesUrl) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            System.Windows.MessageBox.Show("Could not open the browser. Visit " + (url ?? ReleasesUrl), "NetMonitor",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
        }
    }

    internal static void MarkSeen(UpdateResult result)
    {
        if (result.Status != UpdateStatus.Available)
            return;
        if (s_pendingNotification?.Version == result.Version)
            s_pendingNotification = null;
        Write("UpdateNotifiedVersion", result.Version ?? "", RegistryValueKind.String);
    }

    private static object? Read(string name)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryPath);
            return key?.GetValue(name);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        {
            return null;
        }
    }

    private static void Write(string name, object value, RegistryValueKind kind)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryPath);
            key.SetValue(name, value, kind);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        {
            Debug.WriteLine(ex);
        }
    }
}
