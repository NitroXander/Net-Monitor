using System.Diagnostics;
using System.IO.Compression;
using System.Formats.Tar;
using System.Runtime.InteropServices;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NetMonitor.Core;

public sealed record UpdateRelease(string Version, string Tag, string? Notes, string DownloadUrl, string? Sha256,
    string? ChecksumsUrl, long Size, string AssetName);

/// <summary>Downloads and verifies the official Linux release package.</summary>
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

        var arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
        var debArch = arch == "arm64" ? "arm64" : "amd64";
        var name = IsDebianInstall
            ? $"netmonitor_{Format(version)}_{debArch}.deb"
            : $"NetMonitor-{Format(version)}-linux-{arch}.tar.gz";
        string? download = null, hash = null, sums = null;
        long size = 0;
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var assetName = Text(asset, "name");
                if (assetName != name && assetName != "SHA256SUMS-cross-platform.txt")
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
            throw new InvalidDataException("This release does not include a Linux update package for this architecture.");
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
        throw new InvalidDataException("The release checksum for the Linux package is missing.");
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

    public static bool IsDebianInstall
    {
        get
        {
            try
            {
                var path = "/var/lib/dpkg/status";
                if (!OperatingSystem.IsLinux() || !File.Exists(path)) return false;
                if (Path.GetFullPath(AppContext.BaseDirectory).TrimEnd('/') != "/opt/netmonitor") return false;
                var text = File.ReadAllText(path);
                foreach (var block in text.Split("\n\n"))
                    if (block.StartsWith("Package: netmonitor\n", StringComparison.Ordinal) ||
                        block.Contains("\nPackage: netmonitor\n", StringComparison.Ordinal))
                        return block.Contains("Status: install ok installed", StringComparison.Ordinal);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return false;
        }
    }

    /// <summary>Extracts a Linux tarball or Debian package, refusing links and paths outside the destination.</summary>
    public static void Extract(string packagePath, string destination, string version)
    {
        Directory.CreateDirectory(destination);
        var root = Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        using var file = File.OpenRead(packagePath);
        var magic = new byte[8];
        var read = file.Read(magic, 0, magic.Length);
        file.Position = 0;
        var debian = read == 8 && Encoding.ASCII.GetString(magic) == "!<arch>\n";
        var prefix = $"NetMonitor-{Format(ParseVersion(version) ?? throw new InvalidDataException("Invalid update version."))}-linux-";
        prefix += (RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64");

        Stream archive;
        if (debian)
        {
            file.Position = 8;
            Stream? data = null;
            var header = new byte[60];
            while (file.Position + 60 <= file.Length)
            {
                file.ReadExactly(header);
                var name = Encoding.ASCII.GetString(header, 0, 16).Trim().TrimEnd('/');
                var sizeText = Encoding.ASCII.GetString(header, 48, 10).Trim();
                if (!long.TryParse(sizeText, out var size) || size < 0 || file.Position + size > file.Length)
                    throw new InvalidDataException("The Debian update package is invalid.");
                if (name == "data.tar.gz")
                {
                    data = new LimitedStream(file, size);
                    break;
                }
                if (name.StartsWith("data.tar", StringComparison.Ordinal))
                    throw new InvalidDataException("The Debian update package uses an unsupported compression format.");
                file.Position += size + size % 2;
            }
            archive = data ?? throw new InvalidDataException("The Debian update package contains no files.");
        }
        else archive = file;

        using var gzip = new GZipStream(archive, CompressionMode.Decompress, leaveOpen: true);
        using var tar = new TarReader(gzip);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long total = 0;
        var count = 0;
        while (tar.GetNextEntry() is { } entry)
        {
            if (++count > 4000) throw new InvalidDataException("The update contains too many files.");
            var name = entry.Name.Replace('\\', '/');
            while (name.StartsWith("./", StringComparison.Ordinal)) name = name[2..];
            if (entry.EntryType is TarEntryType.GlobalExtendedAttributes or TarEntryType.ExtendedAttributes) continue;
            if (name is "" or "." or "./") continue;
            if (name.StartsWith('/') || name.Split('/').Any(p => p == ".."))
                throw new InvalidDataException("The update package contains an unsafe file path.");

            string relative;
            var folder = debian ? "opt/netmonitor" : prefix;
            if (name.TrimEnd('/') == folder) continue;
            if (!name.StartsWith(folder + "/", StringComparison.Ordinal))
            {
                if (debian) continue; // Desktop integration files are installed by dpkg.
                throw new InvalidDataException("The update package has an unexpected folder structure.");
            }
            relative = name[(folder.Length + 1)..];
            var isDirectory = entry.EntryType == TarEntryType.Directory;
            if (!isDirectory && entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile))
                throw new InvalidDataException("The update package contains an unsupported link or special file.");
            var parts = relative.TrimEnd('/').Split('/');
            foreach (var part in parts)
                if (part.Length == 0 || part is "." or "..")
                    throw new InvalidDataException("The update package contains an unsafe file path.");
            if (parts[0].StartsWith(StagingPrefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The update package contains a reserved file name.");
            var target = Path.GetFullPath(Path.Combine(root, Path.Combine(parts)));
            if (!target.StartsWith(root, StringComparison.Ordinal))
                throw new InvalidDataException("The update package contains an unsafe file path.");
            if (isDirectory)
            {
                Directory.CreateDirectory(target);
                continue;
            }
            if (!seen.Add(target)) throw new InvalidDataException("The update package contains duplicate files.");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (entry.DataStream is { } input)
                {
                    var buffer = new byte[81920];
                    int n;
                    while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        total += n;
                        if (total > MaxExtracted) throw new InvalidDataException("The extracted update is too large.");
                        output.Write(buffer, 0, n);
                    }
                }
            }
            if (OperatingSystem.IsLinux())
            {
                var executable = (entry.Mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
                File.SetUnixFileMode(target, executable
                    ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute
                    : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            }
        }

        foreach (var exe in new[] { "netmonitor", "netmonitor-service", "netmonitor.dll", "netmonitor-service.dll" })
            if (!File.Exists(Path.Combine(root, exe)))
                throw new InvalidDataException($"The update package is missing {exe}.");
        var versionFile = Path.Combine(root, "version.txt");
        if (!File.Exists(versionFile) || ParseVersion(File.ReadAllText(versionFile).Trim()) != ParseVersion(version))
            throw new InvalidDataException($"The update package does not match version {version}.");
        var machine = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 183 : 62;
        foreach (var exe in new[] { "netmonitor", "netmonitor-service" })
        {
            using var stream = File.OpenRead(Path.Combine(root, exe));
            var header = new byte[20];
            if (stream.Read(header, 0, 20) != 20 || header[0] != 0x7f || header[1] != (byte)'E' ||
                header[2] != (byte)'L' || header[3] != (byte)'F' ||
                System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(18)) != machine)
                throw new InvalidDataException($"{exe} is not a Linux executable for this architecture.");
        }
    }

    private sealed class LimitedStream(Stream inner, long length) : Stream
    {
        private long _remaining = length;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_remaining <= 0) return 0;
            var n = inner.Read(buffer, offset, (int)Math.Min(count, _remaining));
            _remaining -= n;
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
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
        string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.Ordinal);
}
