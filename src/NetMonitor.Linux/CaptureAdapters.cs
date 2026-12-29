using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using NetMonitor.Linux;
using NetMonitor.Service.Capture;

namespace NetMonitor.Service.Monitoring
{
    internal sealed record AppIdentity(string Key, string Name, string? Path);

    internal sealed class ProcessResolver
    {
        public static readonly AppIdentity SystemApp = new("system", "System", null);
        public static readonly AppIdentity UnknownApp = new("unknown", "Unknown", null);
        public AppIdentity Resolve(int pid) => LinuxPlatform.Resolve(pid);
    }
}

namespace NetMonitor.Service.Capture
{
    internal sealed class DnsClientTrace : IDisposable
    {
        private readonly ConcurrentDictionary<string, string> _domains = new();
        public ConcurrentQueue<(string Ip, string Domain)> Updates { get; } = new();

        public string? DomainOf(string ip) => _domains.TryGetValue(ip, out var domain) ? domain : null;

        public void Start() => LinuxPlatform.Dns = this;

        public void Record(byte[] dns)
        {
            foreach (var (ip, name) in Packets.ParseDns(dns))
            {
                if (_domains.Count > 20000) _domains.Clear();
                if (_domains.TryGetValue(ip, out var old) && old == name) continue;
                _domains[ip] = name;
                if (Updates.Count < 20000) Updates.Enqueue((ip, name));
            }
        }

        public void Dispose()
        {
            if (LinuxPlatform.Dns == this) LinuxPlatform.Dns = null;
        }
    }

    internal sealed unsafe class KernelNetworkTrace : IDisposable
    {
        private readonly NetMonitor.Linux.Capture _capture;
        private TrafficAggregator? _sink;
        private long _nextLookup;
        private readonly Dictionary<(int, IPAddress, int, IPAddress, int), (ProcessInfo Process, long Time)> _flows = [];

        public KernelNetworkTrace() => _capture = new NetMonitor.Linux.Capture(OnPacket);

        public void Start(TrafficAggregator sink)
        {
            _sink = sink;
            _capture.Start();
            if (!_capture.Running) throw new IOException(_capture.Status);
            LinuxPlatform.Trace = this;
        }

        public void Refresh() => _capture.RefreshInterfaces();

        private void OnPacket(PacketInfo packet, bool inbound, byte[]? dns)
        {
            if (dns is not null) LinuxPlatform.Dns?.Record(dns);
            var remote = inbound ? packet.Source : packet.Destination;
            if (IPAddress.IsLoopback(remote)) return;
            var local = inbound ? packet.Destination : packet.Source;
            var lp = inbound ? packet.DestinationPort : packet.SourcePort;
            var rp = inbound ? packet.SourcePort : packet.DestinationPort;

            ProcessInfo? process = null;
            if (packet.Protocol is 6 or 17)
            {
                var now = Environment.TickCount64;
                var flow = (packet.Protocol, local, lp, remote, rp);
                var starts = !inbound && FlowOwners.Opens(packet);
                if (FlowOwners.Get(packet.Protocol, local, lp, remote, rp)?.Owner is { } owner)
                {
                    process = owner;
                }
                else if (!starts && _flows.TryGetValue(flow, out var known) && now - known.Time < 60000)
                {
                    process = known.Process;
                    _flows[flow] = (process, now);
                }
                else
                {
                    if (lp != 0 && now >= _nextLookup)
                    {
                        process = LinuxPlatform.Scanner.Lookup(packet.Protocol, local, lp, remote, rp)?.Process;
                        // Throttle fallback lookups so unowned traffic cannot hold up capture.
                        if (process is null) _nextLookup = Environment.TickCount64 + 20;
                    }
                    if (process is not null)
                    {
                        if (_flows.Count > 10000)
                        {
                            foreach (var key in _flows.Where(p => now - p.Value.Time >= 60000).Select(p => p.Key).ToArray())
                                _flows.Remove(key);
                            if (_flows.Count > 20000)
                                _flows.Clear();
                        }
                        _flows[flow] = (process, now);
                    }
                }
            }
            var pid = LinuxPlatform.Remember(process);
            var sink = _sink;
            if (sink is null) return;
            var bytes = remote.GetAddressBytes();
            if (remote.AddressFamily == AddressFamily.InterNetwork)
                sink.AddV4(pid, BitConverter.ToUInt32(bytes), (ushort)rp, (ushort)lp, (byte)packet.Protocol, (uint)packet.Length, inbound);
            else
                fixed (byte* ptr = bytes)
                    sink.AddV6(pid, ptr, (ushort)rp, (ushort)lp, (byte)packet.Protocol, (uint)packet.Length, inbound);
        }

        public void Dispose()
        {
            _capture.Dispose();
            if (LinuxPlatform.Trace == this) LinuxPlatform.Trace = null;
        }
    }
}
