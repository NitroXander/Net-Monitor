using System.Security.Cryptography;
using Microsoft.Win32;
using NetMonitor.Core;
using NetMonitor.Service.Storage;

namespace NetMonitor.Service.Monitoring;

/// <summary>
/// Polls the places programs use to start with Windows (Run keys, Startup folders) and the hosts file, and raises an
/// alert for every addition, removal or change. The last snapshot is kept on disk so changes made while the service
/// was stopped are reported too.
/// </summary>
internal sealed class SystemWatcher : IDisposable
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunOnceKey = @"Software\Microsoft\Windows\CurrentVersion\RunOnce";
    private const string Wow64RunKey = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";

    private static readonly string HostsPath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "etc", "hosts");

    private const string ProxyPrefix = "proxy|";
    private const string UserPrefix = "user|";
    private const string InternetSettingsKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";

    private readonly UsageStore _store;
    private readonly Func<bool> _enabled;
    private readonly Func<bool> _proxyEnabled;
    private readonly string _snapshotPath;
    private readonly Timer _timer;
    private Dictionary<string, string>? _last;
    private int _running;

    /// <param name="enabled">Alerts for startup entries and the hosts file.</param>
    /// <param name="proxyEnabled">Alerts for proxy setting changes.</param>
    public SystemWatcher(UsageStore store, string dataDirectory, Func<bool> enabled, Func<bool> proxyEnabled)
    {
        _store = store;
        _enabled = enabled;
        _proxyEnabled = proxyEnabled;
        _snapshotPath = Path.Combine(dataDirectory, "system-snapshot.txt");
        _timer = new Timer(_ => Poll(), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30));
    }

    private void Poll()
    {
        if (Interlocked.Exchange(ref _running, 1) == 1)
            return;
        try
        {
            var current = Snapshot();
            _last ??= LoadSnapshot();
            if (_last is not null)
                Compare(_last, current);
            if (_last is null || !SameEntries(_last, current))
                SaveSnapshot(current);
            _last = current;
        }
        catch (Exception ex)
        {
            Log.Error("Startup/hosts check failed", ex);
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    private void Compare(Dictionary<string, string> before, Dictionary<string, string> after)
    {
        // A user who signed in for the first time (or wasn't watched before) has their startup entries learned silently.
        bool NewUser(string key) =>
            key.StartsWith(@"HKU\", StringComparison.Ordinal) && key.IndexOf('\\', 4) is > 4 and var end &&
            !before.ContainsKey(UserPrefix + key[4..end]);

        foreach (var (key, value) in after)
        {
            // The hosts and proxy entries always exist; a new key only means the snapshot format changed or a user was added.
            if (!before.TryGetValue(key, out var old))
            {
                if (!key.StartsWith("hosts|", StringComparison.Ordinal) && !key.StartsWith(ProxyPrefix, StringComparison.Ordinal) &&
                    !key.StartsWith(UserPrefix, StringComparison.Ordinal) && !NewUser(key))
                    Report(key, value, added: true);
            }
            else if (old != value && !key.StartsWith(UserPrefix, StringComparison.Ordinal))
                Report(key, value, added: false);
        }
        if (!_enabled())
            return;
        foreach (var (key, value) in before)
        {
            // RunOnce entries delete themselves after running, so their removal is not news.
            if (!after.ContainsKey(key) && !key.StartsWith("hosts|", StringComparison.Ordinal) && !key.StartsWith(UserPrefix, StringComparison.Ordinal) &&
                !key.StartsWith(ProxyPrefix, StringComparison.Ordinal) && !key.Contains(@"\RunOnce|", StringComparison.OrdinalIgnoreCase))
                _store.AddAlert(AlertKinds.Startup, $"Removed from startup: {NameOf(key)}", $"{Where(key)}: {value}", null);
        }
    }

    private void Report(string key, string value, bool added)
    {
        if (key.StartsWith(ProxyPrefix, StringComparison.Ordinal))
        {
            if (_proxyEnabled())
            {
                _store.AddAlert(AlertKinds.Network, "Proxy settings changed",
                    $"{key[ProxyPrefix.Length..]}: {value}. A proxy can read or redirect your web traffic; it's harmless if you or your " +
                    "VPN or security software set it.", null);
            }
            return;
        }
        if (!_enabled())
            return;
        if (key.StartsWith("hosts|", StringComparison.Ordinal))
        {
            _store.AddAlert(AlertKinds.Hosts, "The hosts file was changed",
                $"{HostsPath} now has {value}. Programs can use it to redirect websites.", null);
            return;
        }
        var title = added ? $"Added to startup: {NameOf(key)}" : $"Startup entry changed: {NameOf(key)}";
        _store.AddAlert(AlertKinds.Startup, title, $"{Where(key)}: {value}", null);
    }

    private static string NameOf(string key) => key[(key.LastIndexOf('|') + 1)..];

    private static string Where(string key) => key[..key.LastIndexOf('|')].Replace('|', ' ');

    /// <summary>Entries keyed as "location|name" with the command line, file target or hosts summary as value.</summary>
    private static Dictionary<string, string> Snapshot()
    {
        var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var path in new[] { RunKey, RunOnceKey, Wow64RunKey })
            ReadValues(Registry.LocalMachine, path, $"HKLM\\{path}", entries);
        foreach (var sid in Registry.Users.GetSubKeyNames())
        {
            // Only real user profiles (local and domain accounts, or Microsoft Entra ID accounts): skip "_Classes" hives and built-in service accounts.
            if (!(sid.StartsWith("S-1-5-21-", StringComparison.Ordinal) || sid.StartsWith("S-1-12-1-", StringComparison.Ordinal)) ||
                sid.EndsWith("_Classes", StringComparison.Ordinal))
                continue;
            entries[$"{UserPrefix}{sid}"] = UserName(sid);
            foreach (var path in new[] { RunKey, RunOnceKey })
                ReadValues(Registry.Users, $"{sid}\\{path}", $"HKU\\{sid}\\{path}", entries);
            entries[$"{ProxyPrefix}Proxy for {UserName(sid)}"] = UserProxy(sid);
        }
        entries[$"{ProxyPrefix}System proxy (WinHTTP)"] = WinHttpProxy();

        foreach (var folder in StartupFolders())
        {
            if (!Directory.Exists(folder))
                continue;
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                if (Path.GetFileName(file).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase))
                    continue;
                var info = new FileInfo(file);
                entries[$"{folder}|{info.Name}"] = $"{info.FullName} ({info.Length} bytes, {info.LastWriteTimeUtc:u})";
            }
        }

        if (File.Exists(HostsPath))
        {
            // NetMonitor's own block-list section is left out so applying a block list isn't reported as a change.
            var text = Protection.ProtectionManager.WithoutSection(File.ReadAllText(HostsPath)).TrimEnd();
            var bytes = System.Text.Encoding.UTF8.GetBytes(text);
            var lines = text.Split('\n').Count(l => l.Trim() is { Length: > 0 } t && !t.StartsWith('#'));
            entries["hosts|contents"] = $"{lines} active entr{(lines == 1 ? "y" : "ies")} (sha256 {Convert.ToHexString(SHA256.HashData(bytes))[..16]})";
        }
        // Same normalisation as the file on disk, so a reloaded snapshot compares equal.
        return entries.ToDictionary(e => Clean(e.Key), e => Clean(e.Value), StringComparer.OrdinalIgnoreCase);
    }

    private static string UserProxy(string sid)
    {
        try
        {
            using var key = Registry.Users.OpenSubKey($"{sid}\\{InternetSettingsKey}");
            var enabled = key?.GetValue("ProxyEnable") is int on && on != 0;
            var server = key?.GetValue("ProxyServer") as string;
            var script = key?.GetValue("AutoConfigURL") as string;
            var parts = new List<string> { enabled && !string.IsNullOrEmpty(server) ? $"proxy {server}" : "no proxy" };
            if (!string.IsNullOrEmpty(script))
                parts.Add($"setup script {script}");
            return string.Join(", ", parts);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return "unknown";
        }
    }

    /// <summary>WinHTTP's proxy (netsh winhttp set proxy) is a binary blob; the readable part is the proxy server.</summary>
    private static string WinHttpProxy()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(InternetSettingsKey + @"\Connections");
            if (key?.GetValue("WinHttpSettings") is not byte[] blob || blob.Length < 16)
                return "no proxy";
            var length = BitConverter.ToInt32(blob, 12);
            if (length <= 0 || 16 + length > blob.Length)
                return "no proxy";
            return "proxy " + System.Text.Encoding.ASCII.GetString(blob, 16, length);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return "unknown";
        }
    }

    private static readonly Dictionary<string, string> s_userNames = new(StringComparer.OrdinalIgnoreCase);

    private static string UserName(string sid)
    {
        if (s_userNames.TryGetValue(sid, out var name))
            return name;
        try
        {
            name = new System.Security.Principal.SecurityIdentifier(sid).Translate(typeof(System.Security.Principal.NTAccount)).Value;
        }
        catch (Exception)
        {
            name = sid;
        }
        s_userNames[sid] = name;
        return name;
    }

    private static string Clean(string s) => s.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');

    private static void ReadValues(RegistryKey root, string path, string label, Dictionary<string, string> entries)
    {
        try
        {
            using var key = root.OpenSubKey(path);
            if (key is null)
                return;
            foreach (var name in key.GetValueNames())
                entries[$"{label}|{(name.Length == 0 ? "(Default)" : name)}"] = key.GetValue(name)?.ToString() ?? "";
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
        }
    }

    private static IEnumerable<string> StartupFolders()
    {
        yield return Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup);
        var users = Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments)) ?? @"C:\Users";
        string[] profiles;
        try
        {
            profiles = Directory.GetDirectories(users);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            yield break;
        }
        foreach (var profile in profiles)
            yield return Path.Combine(profile, @"AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup");
    }

    private Dictionary<string, string>? LoadSnapshot()
    {
        if (!File.Exists(_snapshotPath))
            return null;
        var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in File.ReadAllLines(_snapshotPath))
        {
            var tab = line.IndexOf('\t');
            if (tab > 0)
                entries[line[..tab]] = line[(tab + 1)..];
        }
        return entries;
    }

    private void SaveSnapshot(Dictionary<string, string> entries) =>
        File.WriteAllLines(_snapshotPath, entries.Select(e => $"{e.Key}\t{e.Value}"));

    private static bool SameEntries(Dictionary<string, string> a, Dictionary<string, string> b) =>
        a.Count == b.Count && a.All(e => b.TryGetValue(e.Key, out var v) && v == e.Value);

    public void Dispose() => _timer.Dispose();
}
