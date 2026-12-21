using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using NetMonitor.Core;
using NetMonitor.Service.Storage;

namespace NetMonitor.Service.Monitoring;

/// <summary>
/// Hashes each app's executable and reads its Authenticode publisher, off the monitor thread. When a file changes,
/// an update signed by the same publisher is recorded quietly; anything else (signature gone, different publisher,
/// unsigned file modified) raises an alert.
/// </summary>
internal sealed partial class AppFileChecker : IDisposable
{
    private readonly UsageStore _store;
    private readonly Func<ServiceSettings> _settings;
    private readonly Channel<string> _queue = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentDictionary<string, byte> _queued = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Lock _checkLock = new();

    /// <summary>Raised after an app's file was checked (key, SHA-256).</summary>
    public event Action<string, string>? Checked;

    public AppFileChecker(UsageStore store, Func<ServiceSettings> settings)
    {
        _store = store;
        _settings = settings;
        _ = Task.Run(LoopAsync);
    }

    public void Enqueue(string key)
    {
        if (_queued.TryAdd(key, 0))
            _queue.Writer.TryWrite(key);
    }

    private async Task LoopAsync()
    {
        try
        {
            await foreach (var key in _queue.Reader.ReadAllAsync(_cts.Token))
            {
                _queued.TryRemove(key, out _);
                try
                {
                    if (Check(key) is { } sha)
                        Checked?.Invoke(key, sha);
                }
                catch (Exception ex)
                {
                    Log.Warn($"Checking the file of {key} failed: {ex.GetType().Name} {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Returns the file's SHA-256, hashing it again only when its size or time stamp changed.</summary>
    public string? Check(string key)
    {
        lock (_checkLock)
        {
            if (_store.App(key) is not { Path: { } path } app || !File.Exists(path))
                return null;
            var info = new FileInfo(path);
            var stamp = $"{info.Length}|{info.LastWriteTimeUtc.Ticks}";
            var (oldStamp, oldSha, oldSigner) = _store.AppFile(key);
            if (oldStamp == stamp && oldSha is not null)
                return oldSha;

            string sha;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16))
                sha = Convert.ToHexStringLower(SHA256.HashData(stream));
            var signer = Signer(path);
            _store.SetAppFile(key, stamp, sha, signer);
            if (oldSha is not null && oldSha != sha && _settings().AlertAppChanges && !IsWindowsFile(path) && !IsStoreApp(path))
                Report(app, path, oldSigner, signer);
            return sha;
        }
    }

    private void Report(AppInfo app, string path, string? oldSigner, string? signer)
    {
        (string Title, string Detail)? alert = (oldSigner, signer) switch
        {
            ({ } before, null) => ($"{app.Name} changed and is no longer signed",
                $"Its file was signed by {before} before. An unsigned replacement can mean the app was tampered with. {path}"),
            ({ } before, { } now) when before != now => ($"{app.Name} is now signed by {now}",
                $"Its file was signed by {before} before. If you didn't install a different version, check where the change came from. {path}"),
            (null, null) => ($"{app.Name} was modified",
                $"The unsigned file changed since NetMonitor last checked it. If you didn't update the app, check where the change came from. {path}"),
            _ => null,
        };
        if (alert is { } a)
            _store.AddAlert(AlertKinds.AppChanged, a.Title, a.Detail, app.Key);
    }

    /// <summary>Windows files are updated by Windows Update and are catalog-signed, which this check can't see.</summary>
    public static bool IsWindowsFile(string path) =>
        path.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>Store apps are catalog-signed too, and their folder can only be written by Windows' installer.</summary>
    private static bool IsStoreApp(string path) =>
        path.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase);

    /// <summary>Publisher (certificate common name) when the file has a valid embedded Authenticode signature.</summary>
    private static string? Signer(string path)
    {
        if (!HasValidSignature(path))
            return null;
        try
        {
#pragma warning disable SYSLIB0057
            using var cert = X509Certificate.CreateFromSignedFile(path);
#pragma warning restore SYSLIB0057
            var subject = cert.Subject;
            foreach (var part in subject.Split(", "))
            {
                if (part.StartsWith("CN=", StringComparison.Ordinal))
                    return part[3..].Trim('"');
            }
            return subject;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static unsafe bool HasValidSignature(string path)
    {
        fixed (char* file = path)
        {
            var fileInfo = new WinTrustFileInfo { Size = (uint)sizeof(WinTrustFileInfo), FilePath = file };
            var data = new WinTrustData
            {
                Size = (uint)sizeof(WinTrustData),
                UiChoice = 2, // WTD_UI_NONE
                RevocationChecks = 0, // WTD_REVOKE_NONE
                UnionChoice = 1, // WTD_CHOICE_FILE
                File = &fileInfo,
                ProviderFlags = 0x1000, // WTD_CACHE_ONLY_URL_RETRIEVAL: never go online
            };
            var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
            return WinVerifyTrust(IntPtr.Zero, &action, &data) == 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct WinTrustFileInfo
    {
        public uint Size;
        public char* FilePath;
        public IntPtr FileHandle;
        public Guid* KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct WinTrustData
    {
        public uint Size;
        public IntPtr PolicyCallbackData;
        public IntPtr SipClientData;
        public uint UiChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public WinTrustFileInfo* File;
        public uint StateAction;
        public IntPtr StateData;
        public IntPtr UrlReference;
        public uint ProviderFlags;
        public uint UiContext;
        public IntPtr SignatureSettings;
    }

    [LibraryImport("wintrust.dll")]
    private static unsafe partial int WinVerifyTrust(IntPtr window, Guid* action, WinTrustData* data);

    public void Dispose() => _cts.Cancel();
}
