using System.Net;
using System.Runtime.InteropServices;

namespace NetMonitor.Service.Capture;

/// <summary>
/// Remote address stored as two 64-bit halves (IPv4 as IPv4-mapped IPv6) to avoid allocations on the hot path.
/// Ports are in host byte order; <see cref="Protocol"/> is 6 (TCP) or 17 (UDP).
/// </summary>
internal readonly record struct FlowKey(int Pid, ulong AddrHi, ulong AddrLo, ushort RemotePort, ushort LocalPort, byte Protocol)
{
    public (ulong, ulong) Address => (AddrHi, AddrLo);
}

internal struct Counter
{
    public long In;
    public long Out;
}

/// <summary>Accumulates bytes per (process, remote address). Written from the ETW thread, drained once per second.</summary>
internal sealed unsafe class TrafficAggregator
{
    private readonly Lock _lock = new();
    private Dictionary<FlowKey, Counter> _current = new(256);

    public void AddV4(int pid, uint address, ushort remotePort, ushort localPort, byte protocol, uint size, bool receive)
    {
        if (address == 0 || (address & 0xFF) == 127)
            return;
        Add(new FlowKey(pid, 0, ((ulong)address << 32) | 0xFFFF0000UL, remotePort, localPort, protocol), size, receive);
    }

    public void AddV6(int pid, byte* address, ushort remotePort, ushort localPort, byte protocol, uint size, bool receive)
    {
        var hi = *(ulong*)address;
        var lo = *(ulong*)(address + 8);
        if (hi == 0)
        {
            if (lo == 0 || lo == 1UL << 56)
                return;
            if ((lo & 0xFFFFFFFFUL) == 0xFFFF0000UL && ((lo >> 32) & 0xFF) == 127)
                return;
        }
        Add(new FlowKey(pid, hi, lo, remotePort, localPort, protocol), size, receive);
    }

    private void Add(FlowKey key, uint size, bool receive)
    {
        lock (_lock)
        {
            ref var counter = ref CollectionsMarshal.GetValueRefOrAddDefault(_current, key, out _);
            if (receive)
                counter.In += size;
            else
                counter.Out += size;
        }
    }

    /// <summary>Returns the accumulated flows and installs <paramref name="empty"/> as the new buffer.</summary>
    public Dictionary<FlowKey, Counter> Swap(Dictionary<FlowKey, Counter> empty)
    {
        lock (_lock)
        {
            var result = _current;
            _current = empty;
            return result;
        }
    }

    public static IPAddress ToAddress(ulong hi, ulong lo)
    {
        Span<byte> bytes = stackalloc byte[16];
        MemoryMarshal.Write(bytes, in hi);
        MemoryMarshal.Write(bytes[8..], in lo);
        var address = new IPAddress(bytes);
        return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
    }
}
