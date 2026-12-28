using System.Collections.Concurrent;
using System.Net;

namespace NetMonitor.Linux;

/// <summary>Remembers which application opened a connection, including connections that close quickly.</summary>
internal static class FlowOwners
{
    private readonly record struct Key(int Protocol, IPAddress Local, int LocalPort, IPAddress Remote, int RemotePort);
    private readonly record struct Entry(ProcessInfo Process, long Time);
    private static readonly ConcurrentDictionary<Key, Entry> Entries = new();
    private static long _lastCleanup;

    public static void Set(int protocol, IPAddress local, int localPort, IPAddress remote, int remotePort, ProcessInfo process)
    {
        var now = Environment.TickCount64;
        Entries[new Key(protocol, local, localPort, remote, remotePort)] = new Entry(process, now);
        if (Entries.Count > 20000 && now - Interlocked.Read(ref _lastCleanup) > 1000)
        {
            Interlocked.Exchange(ref _lastCleanup, now);
            foreach (var pair in Entries)
                if (now - pair.Value.Time > 30000)
                    Entries.TryRemove(pair.Key, out _);
            if (Entries.Count > 40000)
                Entries.Clear();
        }
    }

    public static ProcessInfo? Get(int protocol, IPAddress local, int localPort, IPAddress remote, int remotePort)
    {
        var key = new Key(protocol, local, localPort, remote, remotePort);
        if (!Entries.TryGetValue(key, out var entry))
            return null;
        var now = Environment.TickCount64;
        if (now - entry.Time > 120000)
        {
            Entries.TryRemove(key, out _);
            return null;
        }
        if (now - entry.Time > 10000)
            Entries[key] = entry with { Time = now };
        return entry.Process;
    }
}
