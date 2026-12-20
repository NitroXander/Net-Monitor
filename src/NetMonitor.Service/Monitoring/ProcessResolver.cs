using System.Diagnostics;

namespace NetMonitor.Service.Monitoring;

internal sealed record AppIdentity(string Key, string Name, string? Path);

/// <summary>Maps process ids to applications. Only touched from the monitor tick thread.</summary>
internal sealed class ProcessResolver
{
    private const long CacheMillis = 30_000;

    public static readonly AppIdentity SystemApp = new("system", "System", null);
    public static readonly AppIdentity UnknownApp = new("unknown", "Unknown", null);

    private readonly Dictionary<int, (AppIdentity App, long Expires)> _byPid = new();
    private readonly Dictionary<string, AppIdentity> _byPath = new(StringComparer.OrdinalIgnoreCase);

    public AppIdentity Resolve(int pid)
    {
        var now = Environment.TickCount64;
        if (_byPid.TryGetValue(pid, out var entry) && entry.Expires > now)
            return entry.App;

        var app = Lookup(pid);
        _byPid[pid] = (app, now + CacheMillis);
        if (_byPid.Count > 4096)
            Prune(now);
        return app;
    }

    private AppIdentity Lookup(int pid)
    {
        if (pid <= 4)
            return SystemApp;

        var path = Native.GetProcessPath(pid);
        if (path is null)
            return UnknownApp;

        if (_byPath.TryGetValue(path, out var app))
            return app;

        app = new AppIdentity(path.ToLowerInvariant(), FriendlyName(path), path);
        _byPath[path] = app;
        return app;
    }

    private static string FriendlyName(string path)
    {
        try
        {
            var description = FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim();
            if (!string.IsNullOrEmpty(description))
                return description;
        }
        catch (Exception)
        {
        }
        return Path.GetFileNameWithoutExtension(path);
    }

    private void Prune(long now)
    {
        foreach (var (pid, entry) in _byPid)
        {
            if (entry.Expires <= now)
                _byPid.Remove(pid);
        }
    }
}
