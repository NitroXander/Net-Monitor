using System.Collections.Concurrent;
using System.Net;

namespace NetMonitor.Linux;

/// <summary>Remembers which application owns each connection and which side opened it.</summary>
internal static class FlowOwners
{
    private const long Lifetime = 120000;
    private const long MissLifetime = 1000;

    private readonly record struct Key(int Protocol, IPAddress Local, int LocalPort, IPAddress Remote, int RemotePort);

    internal sealed class Flow(ProcessInfo? owner, bool accepted, long now)
    {
        public readonly ProcessInfo? Owner = owner;
        /// <summary>True when the remote side opened the connection.</summary>
        public readonly bool Accepted = accepted;
        public long Created = now;
        public long Seen = now;
    }

    private static readonly ConcurrentDictionary<Key, Flow> Flows = new();
    private static long _lastCleanup;

    public static bool Opens(PacketInfo packet) => packet.Protocol == 6 && (packet.TcpFlags & 0x12) == 0x02;

    public static Flow? Get(int protocol, IPAddress local, int localPort, IPAddress remote, int remotePort)
    {
        if (!Flows.TryGetValue(new Key(protocol, local, localPort, remote, remotePort), out var flow)) return null;
        var now = Environment.TickCount64;
        if (now - flow.Seen > (flow.Owner is null ? MissLifetime : Lifetime)) return null;
        if (flow.Owner is not null) flow.Seen = now;
        return flow;
    }

    /// <summary>Resolves the connection a queued packet belongs to while that packet is held.</summary>
    public static Flow Resolve(ProcessScanner scanner, PacketInfo packet, bool inbound)
    {
        var local = inbound ? packet.Destination : packet.Source;
        var remote = inbound ? packet.Source : packet.Destination;
        var lp = inbound ? packet.DestinationPort : packet.SourcePort;
        var rp = inbound ? packet.SourcePort : packet.DestinationPort;
        var key = new Key(packet.Protocol, local, lp, remote, rp);
        var opens = Opens(packet);
        var now = Environment.TickCount64;

        var known = Get(packet.Protocol, local, lp, remote, rp);
        // UDP ports are reused quickly, so check who owns them again after a pause.
        if (known is not null && !opens && (packet.Protocol != 17 || now - known.Created < 5000))
            return known;

        var socket = scanner.Lookup(packet.Protocol, local, lp, remote, rp);
        bool accepted;
        if (opens) accepted = inbound;
        else if (known?.Owner is not null) accepted = known.Accepted;
        else if (packet.Protocol == 6 && (packet.TcpFlags & 0x12) == 0x12) accepted = !inbound;
        else if (packet.Protocol == 6) accepted = socket is not null && scanner.IsListening(lp);
        else accepted = inbound;

        var flow = new Flow(socket?.Process ?? (opens ? null : known?.Owner), accepted, now);
        Flows[key] = flow;
        Cleanup(now);
        return flow;
    }

    private static void Cleanup(long now)
    {
        if (now - Interlocked.Read(ref _lastCleanup) < 5000) return;
        Interlocked.Exchange(ref _lastCleanup, now);
        foreach (var pair in Flows)
            if (now - pair.Value.Seen > (pair.Value.Owner is null ? MissLifetime : Lifetime))
                Flows.TryRemove(pair);
        if (Flows.Count > 50000) Flows.Clear();
    }
}
