using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using NetMonitor.Core;
using NetMonitor.Service;
using NetMonitor.Service.Capture;
using NetMonitor.Service.Firewall;
using NetMonitor.Service.Monitoring;
using NetMonitor.Service.Storage;

namespace NetMonitor.Linux;

/// <summary>Connects the shared monitoring runtime to Linux capture and nftables.</summary>
internal static class LinuxPlatform
{
    public static readonly ProcessScanner Scanner = new();
    public static Firewall? Firewall { get; private set; }
    public static UsageStore? Store { get; private set; }
    public static string DataDirectory { get; private set; } = "/var/lib/netmonitor";
    public static string HostsPath { get; set; } = "/etc/hosts";
    public static bool DisableFirewall { get; set; }
    public static KernelNetworkTrace? Trace { get; set; }
    public static DnsClientTrace? Dns { get; set; }
    public static BlockedLog? Blocked { get; set; }

    private static readonly ConcurrentDictionary<int, (AppIdentity App, long Time)> Identities = new();
    private static long _lastIntegrity;

    public static void Attach(UsageStore store, string directory)
    {
        Store = store;
        DataDirectory = directory;
        Firewall?.Dispose();
        Firewall = new Firewall(Scanner, DisableFirewall);
        Firewall.Blocked = OnBlocked;
        Firewall.NewApp = OnNewApp;
    }

    public static void Shutdown()
    {
        Firewall?.Dispose();
        Firewall = null;
    }

    /// <summary>Core networking services are never blocked automatically by Ask to Connect.</summary>
    public static bool IsSystemPath(string path)
    {
        if (path == Environment.ProcessPath) return true;
        var name = Path.GetFileName(path);
        if (path.StartsWith("/usr/lib/systemd/", StringComparison.Ordinal) ||
            path.StartsWith("/lib/systemd/", StringComparison.Ordinal))
            return true;
        return (path.StartsWith("/usr/", StringComparison.Ordinal) || path.StartsWith("/sbin/", StringComparison.Ordinal) ||
                path.StartsWith("/bin/", StringComparison.Ordinal)) &&
               name is "systemd" or "systemd-resolved" or "systemd-networkd" or "systemd-timesyncd" or
                   "NetworkManager" or "dhclient" or "dhcpcd" or "wpa_supplicant" or "iwd" or "sshd" or "chronyd" or "ntpd";
    }

    public static AppIdentity Identity(ProcessInfo p)
    {
        var desktop = DesktopNames.Get(p.Key);
        return new AppIdentity(p.Key, desktop ?? p.Name, p.Key.StartsWith('/') ? p.Key : null);
    }

    public static int Remember(ProcessInfo? process)
    {
        if (process is null) return -1;
        var now = Environment.TickCount64;
        if (!Identities.TryGetValue(process.Pid, out var old) || old.App.Key != process.Key || now - old.Time > 10000)
            Identities[process.Pid] = (Identity(process), now);
        return process.Pid;
    }

    public static AppIdentity Resolve(int pid)
    {
        if (Identities.TryGetValue(pid, out var known)) return known.App;
        if (Scanner.Current.Processes.TryGetValue(pid, out var p)) return Identity(p);
        return ProcessResolver.UnknownApp;
    }

    public static void RestoreFirewall()
    {
        if (Store is null || Firewall is null) return;
        var policy = new Policy();
        var enabled = Store.GetState("firewall.enabled") != "0";
        policy.Enabled = enabled;
        policy.BlockAll = enabled && Store.GetState("firewall.blockAll") == "1";
        foreach (var app in Store.Apps())
        {
            policy.Known.Add(app.Key);
            if (enabled && app.Path is { } path && app.Mode != AppModes.Allow)
                SetMode(policy, path, app.Mode);
        }
        foreach (var (app, incoming, bits) in Store.RateLimits())
        {
            var path = Store.AppPath(app) ?? app;
            var rule = Rule(policy, path);
            if (incoming) rule.DownloadLimit = bits; else rule.UploadLimit = bits;
        }
        policy.RatesEnabled = enabled;
        policy.AskToConnect = enabled && Store.LoadSettings().AskToConnect;
        try { Firewall.Apply(policy, force: true); }
        catch (Exception ex)
        {
            Log.Error("Could not restore firewall", ex);
            Store.AddAlert(AlertKinds.Network, "Could not apply firewall rules", ex.Message, null);
        }
    }

    public static NetMonitor.Shared.AppRule Rule(Policy p, string path)
    {
        if (!p.Rules.TryGetValue(path, out var rule))
            p.Rules[path] = rule = new NetMonitor.Shared.AppRule { App = path };
        return rule;
    }

    public static void SetMode(Policy p, string path, int mode)
    {
        var r = Rule(p, path);
        r.Inbound = NetMonitor.Shared.Modes.Allow;
        r.Outbound = NetMonitor.Shared.Modes.Allow;
        switch (mode)
        {
            case AppModes.Block:
                r.Inbound = r.Outbound = NetMonitor.Shared.Modes.Block;
                break;
            case AppModes.BlockInbound:
                r.Inbound = NetMonitor.Shared.Modes.Block;
                break;
            case AppModes.BlockOutbound:
                r.Outbound = NetMonitor.Shared.Modes.Block;
                break;
            case AppModes.LocalOnly:
                r.Inbound = r.Outbound = NetMonitor.Shared.Modes.Local;
                break;
        }
    }

    public static void Change(Action<Policy> change)
    {
        var fw = Firewall ?? throw new InvalidOperationException("The firewall is not initialized.");
        fw.Change(change);
    }

    public static void SettingsChanged(ServiceSettings settings)
    {
        Change(p =>
        {
            p.Enabled = Store?.GetState("firewall.enabled") != "0";
            p.AskToConnect = p.Enabled && settings.AskToConnect;
            if (Store is not null)
                foreach (var app in Store.Apps()) p.Known.Add(app.Key);
        });
    }

    private static void OnNewApp(ProcessInfo process)
    {
        // The firewall thread must not wait for the database.
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                var store = Store;
                if (store is null) return;
                lock (NewAppGate)
                {
                    if (store.App(process.Key) is not null) return;
                    var identity = Identity(process);
                    store.InsertApp(identity, ByteFormat.UnixNow());
                    var settings = store.LoadSettings();
                    var block = settings.AskToConnect && store.GetState("firewall.enabled") != "0" && !IsSystemPath(process.Key);
                    if (block)
                    {
                        store.SetBlocked(process.Key, true);
                        store.AddAlert(AlertKinds.AskToConnect, $"{identity.Name} wants to use the network",
                            $"It was blocked until you allow it. {process.Key}", process.Key);
                    }
                    else if (settings.AlertOnNewApp)
                        store.AddAlert(AlertKinds.NewApp, $"{identity.Name} accessed the network for the first time", process.Key, process.Key);
                    Change(p =>
                    {
                        p.Known.Add(process.Key);
                        if (block) SetMode(p, process.Key, AppModes.Block);
                    });
                }
            }
            catch (Exception ex) { Log.Error("Could not record new application", ex); }
        });
    }

    private static readonly object NewAppGate = new();

    private static void OnBlocked(string app, PacketInfo packet, bool inbound, string reason)
    {
        Blocked?.Record(app, packet, inbound);
    }

    public static void Tick()
    {
        Trace?.Refresh();
        var now = Environment.TickCount64;
        if (Identities.Count > 2048)
        {
            foreach (var (pid, value) in Identities)
                if (now - value.Time > 60000) Identities.TryRemove(pid, out _);
        }
        try
        {
            var store = Store;
            var fw = Firewall;
            if (store is not null && fw is not null)
            {
                var policy = fw.CurrentPolicy;
                var enabled = store.GetState("firewall.enabled") != "0";
                var ask = enabled && store.LoadSettings().AskToConnect;
                if (policy.Enabled != enabled || policy.AskToConnect != ask || ask)
                {
                    var ids = ask ? store.LoadAppIds() : null;
                    if (policy.Enabled != enabled || policy.AskToConnect != ask ||
                        (ids is not null && (ids.Count != policy.Known.Count || ids.Keys.Any(k => !policy.Known.Contains(k)))))
                    {
                        fw.Change(p =>
                        {
                            p.Enabled = enabled;
                            p.AskToConnect = ask;
                            if (ids is not null) p.Known = new HashSet<string>(ids.Keys, StringComparer.Ordinal);
                        });
                    }
                }
                if (now - _lastIntegrity > 15000)
                {
                    _lastIntegrity = now;
                    fw.CheckIntegrity();
                }
            }
        }
        catch (Exception ex) { Log.Error("Firewall synchronization failed", ex); }
    }
}

internal static class DesktopNames
{
    private static readonly object Gate = new();
    private static Dictionary<string, string>? _names;
    private static long _loaded;

    public static string? Get(string path)
    {
        lock (Gate)
        {
            if (_names is null || Environment.TickCount64 - _loaded > 300000)
            {
                _loaded = Environment.TickCount64;
                var names = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var dir in new[] { "/usr/share/applications", "/usr/local/share/applications", "/var/lib/snapd/desktop/applications", "/var/lib/flatpak/exports/share/applications" })
                {
                    try
                    {
                        if (!Directory.Exists(dir)) continue;
                        foreach (var file in Directory.EnumerateFiles(dir, "*.desktop"))
                        {
                            try
                            {
                                string? name = null, exec = null;
                                var entry = false;
                                foreach (var line in File.ReadLines(file))
                                {
                                    if (line.StartsWith('[')) entry = line == "[Desktop Entry]";
                                    else if (entry && line.StartsWith("Name=", StringComparison.Ordinal)) name ??= line[5..];
                                    else if (entry && line.StartsWith("Exec=", StringComparison.Ordinal)) exec ??= line[5..];
                                }
                                if (name is null || exec is null) continue;
                                var parts = exec.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                                var i = 0;
                                if (parts.Length > 0 && Path.GetFileName(parts[0]) == "env")
                                {
                                    i = 1;
                                    while (i < parts.Length && parts[i].Contains('=')) i++;
                                }
                                if (i >= parts.Length) continue;
                                var command = parts[i].Trim('"');
                                if (command.StartsWith('/')) names.TryAdd(command, name);
                                else
                                    foreach (var bin in new[] { "/usr/bin", "/bin", "/usr/local/bin", "/snap/bin" })
                                        names.TryAdd(bin + "/" + command, name);
                            }
                            catch (IOException) { }
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                _names = names;
            }
            return _names.GetValueOrDefault(path);
        }
    }
}
