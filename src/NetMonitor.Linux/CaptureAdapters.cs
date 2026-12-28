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
                var socket = LinuxPlatform.Scanner.Current.Find(packet.Protocol, local, lp, remote, rp);
                process = socket?.Process;
                var cached = FlowOwners.Get(packet.Protocol, local, lp, remote, rp);
                if (cached is not null)
                {
                    // A cached socket table can refer to an earlier connection on the same port.
                    var newConnection = !inbound && packet.Protocol == 6 && (packet.TcpFlags & 0x12) == 0x02;
                    if (!newConnection || process is null)
                        process = cached;
                }
                if (process is null)
                {
                    socket = LinuxPlatform.Scanner.Refresh(maxAgeMs: 20).Find(packet.Protocol, local, lp, remote, rp);
                    process = socket?.Process;
                    if (process is not null)
                        FlowOwners.Set(packet.Protocol, local, lp, remote, rp, process);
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
