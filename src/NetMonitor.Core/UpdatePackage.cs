using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NetMonitor.Core;

public sealed record UpdateRelease(string Version, string Tag, string? Notes, string DownloadUrl, string? Sha256,
    string? ChecksumsUrl, long Size, string AssetName);

/// <summary>Downloads and verifies the official Windows release package.</summary>
public static partial class UpdatePackage
{
    public const string Repository = "https://github.com/NitroXander/Net-Monitor";
    public const string Api = "https://api.github.com/repos/NitroXander/Net-Monitor/releases";
    public const string StagingPrefix = ".netmonitor-update-";
    private const long MaxDownload = 300L * 1024 * 1024;
    private const long MaxExtracted = 1024L * 1024 * 1024;

    [GeneratedRegex(@"^[vV]?(\d{1,5}(?:\.\d{1,5}){1,3})$")]
    private static partial Regex VersionPattern();

    [GeneratedRegex("^[a-fA-F0-9]{64}$")]
    private static partial Regex HashPattern();

    public static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));

    public static Version? ParseVersion(string? tag)
    {
        if (tag is null)
            return null;
        var match = VersionPattern().Match(tag.Trim());
        return match.Success && Version.TryParse(match.Groups[1].Value, out var version) ? Normalize(version) : null;
    }

    public static string Format(Version v) => v.Revision > 0 ? v.ToString(4) : v.ToString(3);

    public static Version CurrentVersion =>
        Normalize(typeof(UpdatePackage).Assembly.GetName().Version ?? new Version(0, 0, 0));

    public static HttpClient CreateClient(TimeSpan timeout)
    {
        var client = new HttpClient { Timeout = timeout, MaxResponseContentBufferSize = 2 * 1024 * 1024 };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("NetMonitor", Format(CurrentVersion)));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool Flag(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    public static UpdateRelease Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException("Expected a release object.");
        if (Flag(root, "draft") || Flag(root, "prerelease"))
            throw new InvalidDataException("This release is not a stable published release.");
        var tag = Text(root, "tag_name");
        if (ParseVersion(tag) is not { } version || tag != tag!.Trim())
            throw new InvalidDataException("The release has an unrecognized version number.");

        var name = $"NetMonitor-{Format(version)}-win-x64.zip";
        string? download = null, hash = null, sums = null;
        long size = 0;
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var assetName = Text(asset, "name");
                if (assetName != name && assetName != "SHA256SUMS.txt")
                    continue;
                var url = Text(asset, "browser_download_url");
                var expected = $"{Repository}/releases/download/{Uri.EscapeDataString(tag!)}/{assetName}";
                if (!string.Equals(url, expected, StringComparison.Ordinal))
                    throw new InvalidDataException("The update download address is not an official NetMonitor release.");
                if (assetName == name)
                {
                    download = url;
                    var digest = Text(asset, "digest");
                    if (digest is not null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                    {
                        hash = digest[7..];
                        if (!HashPattern().IsMatch(hash))
                            throw new InvalidDataException("The release has an invalid checksum.");
                    }
                    if (asset.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out var n))
                        size = n;
                }
                else
                    sums = url;
            }
        }
        if (download is null)
            throw new InvalidDataException("This release does not include a Windows update package.");
        if (size < 0 || size > MaxDownload)
            throw new InvalidDataException("The update package is too large.");
        return new UpdateRelease(Format(version), tag!, Text(root, "body"), download, hash, sums, size, name);
    }

    public static async Task<UpdateRelease> GetReleaseAsync(string tag, CancellationToken cancel)
    {
        if (ParseVersion(tag) is null || tag != tag.Trim())
            throw new InvalidDataException("Invalid update version.");
        using var client = CreateClient(TimeSpan.FromSeconds(30));
        var json = await client.GetStringAsync($"{Api}/tags/{Uri.EscapeDataString(tag)}", cancel);
        var release = Parse(json);
        if (!string.Equals(release.Tag, tag, StringComparison.Ordinal))
            throw new InvalidDataException("GitHub returned a different release.");
        return release;
    }

    public static async Task<string> ExpectedHashAsync(UpdateRelease release, CancellationToken cancel)
    {
        if (release.Sha256 is { } hash)
            return hash;
        if (release.ChecksumsUrl is null)
            throw new InvalidDataException("This release has no checksum, so the update cannot be verified.");
        using var client = CreateClient(TimeSpan.FromSeconds(30));
        var text = await client.GetStringAsync(release.ChecksumsUrl, cancel);
        foreach (var line in text.TrimStart('\uFEFF').Split('\n'))
        {
            var parts = line.Trim().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && parts[1].TrimStart('*') == release.AssetName && HashPattern().IsMatch(parts[0]))
                return parts[0];
        }
        throw new InvalidDataException("The release checksum for the Windows package is missing.");
    }

    public static async Task DownloadAsync(UpdateRelease release, string destination, IProgress<double>? progress, CancellationToken cancel)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        var token = timeout.Token;
        var hash = await ExpectedHashAsync(release, token);
        var partial = destination + ".partial";
        try
        {
            using var client = CreateClient(Timeout.InfiniteTimeSpan);
            using var response = await client.GetAsync(release.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            if (response.RequestMessage?.RequestUri is { } final && final.Scheme != Uri.UriSchemeHttps)
                throw new InvalidDataException("The update download was redirected to an insecure address.");
            var total = response.Content.Headers.ContentLength ?? release.Size;
            await using (var input = await response.Content.ReadAsStreamAsync(token))
            await using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                await CopyLimitedAsync(input, output, total, progress, token);
            }
            await VerifyAsync(partial, hash, token);
            File.Move(partial, destination, overwrite: true);
            progress?.Report(100);
        }
        finally
        {
            TryDeleteFile(partial);
        }
    }

    public static async Task CopyLimitedAsync(Stream input, Stream output, long total, IProgress<double>? progress, CancellationToken cancel)
    {
        var buffer = new byte[81920];
        long received = 0;
        var last = -1;
        int read;
        while ((read = await input.ReadAsync(buffer, cancel)) > 0)
        {
            received += read;
            if (received > MaxDownload)
                throw new InvalidDataException("The update package is too large.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancel);
            if (progress is not null && total > 0)
            {
                var percent = (int)Math.Clamp(received * 100 / total, 0, 99);
                if (percent != last)
                {
                    last = percent;
                    progress.Report(percent);
                }
            }
        }
    }

    public static async Task VerifyAsync(string path, string expected, CancellationToken cancel = default)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancel));
        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The downloaded update failed its integrity check. Download it again.");
    }

    /// <summary>Extracts the release into an empty folder, refusing paths outside it.</summary>
    public static void Extract(string zipPath, string destination, string version)
    {
        Directory.CreateDirectory(destination);
        var root = Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        using var zip = ZipFile.OpenRead(zipPath);
        if (zip.Entries.Count > 2000)
            throw new InvalidDataException("The update contains too many files.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            var name = entry.FullName.Replace('\\', '/');
            if (name is "NetMonitor/" or "NetMonitor")
                continue;
            if (!name.StartsWith("NetMonitor/", StringComparison.Ordinal))
                throw new InvalidDataException("The update package has an unexpected folder structure.");
            var relative = name["NetMonitor/".Length..];
            var isDirectory = relative.EndsWith('/');
            var parts = relative.TrimEnd('/').Split('/');
            foreach (var part in parts)
            {
                if (part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ') ||
                    part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || part.Contains(':'))
                    throw new InvalidDataException("The update package contains an unsafe file path.");
            }
            if (parts[0].StartsWith(StagingPrefix, StringComparison.OrdinalIgnoreCase) ||
                parts[0].StartsWith("unins", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The update package contains a reserved file name.");

            var target = Path.GetFullPath(Path.Combine(root, Path.Combine(parts)));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The update package contains an unsafe file path.");
            if (isDirectory)
            {
                Directory.CreateDirectory(target);
                continue;
            }
            if (!seen.Add(target))
                throw new InvalidDataException("The update package contains duplicate files.");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var input = entry.Open();
            using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var buffer = new byte[81920];
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total > MaxExtracted)
                    throw new InvalidDataException("The extracted update is too large.");
                output.Write(buffer, 0, read);
            }
        }

        var expected = ParseVersion(version) ?? throw new InvalidDataException("Invalid update version.");
        foreach (var exe in new[] { "NetMonitor.exe", "NetMonitor.Service.exe" })
        {
            var path = Path.Combine(root, exe);
            if (!File.Exists(path))
                throw new InvalidDataException($"The update package is missing {exe}.");
            var info = FileVersionInfo.GetVersionInfo(path);
            var actual = new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
            if (actual != expected)
                throw new InvalidDataException($"{exe} in the update package does not match version {version}.");
        }
        if (!File.Exists(Path.Combine(root, "NetMonitor.dll")))
            throw new InvalidDataException("The update package is missing NetMonitor.dll.");
    }

    public static void TryDeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static void TryDeleteDirectory(string path)
    {
        try
        {
            if (!Directory.Exists(path))
                return;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                return;
            Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static bool SameDirectory(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
}
