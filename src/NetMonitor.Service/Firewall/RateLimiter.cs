using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using NetMonitor.Service.Storage;

namespace NetMonitor.Service.Firewall;

/// <summary>
/// Per-app download and upload limits. WinDivert diverts TCP/UDP packets only while at least one limit is active;
/// packets of limited apps are queued and sent on at the chosen speed. All other packets pass straight through.
/// </summary>
internal sealed unsafe partial class RateLimiter : IDisposable
{
    private const int AddressSize = 80;
    private const int MaxPacket = 40 + 65535;
    private const int MaxQueuedBytes = 8 * 1024 * 1024;
    private static readonly IntPtr Invalid = new(-1);
    private static readonly Lock LoadLock = new();
    private static bool s_loaded;

    private sealed class Packet(byte[] data, byte[] address)
    {
        public readonly byte[] Data = data;
        public readonly byte[] Address = address;
    }

    private sealed class Bucket(string app, bool incoming, long bits)
    {
        public readonly string App = app;
        public readonly bool Incoming = incoming;
        public long Bits = bits;
        public double ReadyAt;
        public int QueuedBytes;
        public readonly Queue<Packet> Queue = new();
        public double BytesPerSecond => Bits / 8.0;
    }

    private readonly UsageStore _store;
    private readonly Lock _control = new();
    private readonly Lock _gate = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly Dictionary<(string App, bool Incoming), Bucket> _buckets = new();
    private Dictionary<int, int> _ports = new();
    private readonly Dictionary<int, (string? App, long Expires)> _pids = new();
    private IntPtr _network = Invalid, _flow = Invalid;
    private Thread? _networkThread, _flowThread, _schedulerThread;
    private volatile bool _running;
    private int _queuedBytes;
    private long _lastPortRefresh;
    private bool _enabled = true;
    private bool _active;

    public RateLimiter(UsageStore store)
    {
        _store = store;
        foreach (var (app, incoming, bits) in store.RateLimits())
            _buckets[(app, incoming)] = new Bucket(app, incoming, bits);
    }

    public (long In, long Out) Get(string app)
    {
        lock (_gate)
            return (_buckets.TryGetValue((app, true), out var i) ? i.Bits : 0,
                    _buckets.TryGetValue((app, false), out var o) ? o.Bits : 0);
    }

    /// <summary>Starts enforcing saved limits. Called when the service starts capturing traffic.</summary>
    public void Start(bool enabled)
    {
        lock (_control)
        {
            _active = true;
            _enabled = enabled;
            try
            {
                Apply();
            }
            catch (Exception ex)
            {
                Log.Error("Rate limits could not start", ex);
            }
        }
    }

    public void SetEnabled(bool enabled)
    {
        lock (_control)
        {
            _enabled = enabled;
            try
            {
                Apply();
            }
            catch (Exception ex)
            {
                Log.Error("Rate limits could not change with the firewall", ex);
            }
        }
    }

    /// <summary>Sets or removes (bits = 0) one limit. Throws if the limit can't be enforced; nothing is saved then.</summary>
    public void Set(string app, bool incoming, long bits)
    {
        lock (_control)
        {
            var key = (app, incoming);
            Bucket? previous;
            lock (_gate)
                _buckets.TryGetValue(key, out previous);

            if (bits > 0 && _active && _enabled)
                StartDriver();

            try
            {
                _store.SetRateLimit(app, incoming, bits);
            }
            catch
            {
                try { Apply(); } catch (Exception ex) { Log.Error("Rate limits failed", ex); }
                throw;
            }

            lock (_gate)
            {
                if (bits > 0)
                {
                    if (previous is not null)
                    {
                        previous.Bits = bits;
                        previous.ReadyAt = Now();
                    }
                    else
                        _buckets[key] = new Bucket(app, incoming, bits);
                }
                else if (_buckets.Remove(key, out var removed))
                    Drain(removed);
                _pids.Clear();
            }
            _wake.Set();
            try
            {
                Apply();
            }
            catch (Exception ex)
            {
                Log.Error("Rate limits failed", ex);
            }
        }
    }

    private void Apply()
    {
        bool wanted;
        lock (_gate)
            wanted = _active && _enabled && _buckets.Count > 0;
        if (wanted)
            StartDriver();
        else
            StopDriver();
    }

    private static void Load()
    {
        lock (LoadLock)
        {
            if (s_loaded)
                return;
            // Load only the copy installed next to the service.
            var path = Path.Combine(AppContext.BaseDirectory, "WinDivert.dll");
            if (!File.Exists(path))
                throw new FileNotFoundException("The rate limiting component (WinDivert.dll) is missing. Reinstall NetMonitor.", path);
            var library = NativeLibrary.Load(path);
            NativeLibrary.SetDllImportResolver(typeof(RateLimiter).Assembly,
                (string name, Assembly assembly, DllImportSearchPath? search) => name == "WinDivert.dll" ? library : IntPtr.Zero);
            s_loaded = true;
        }
    }

    private void StartDriver()
    {
        if (_running)
            return;
        Load();
        RefreshPorts(force: true);

        // Flow events: passive, tell which process opened or closed a connection.
        var flow = WinDivertOpen("true", 2, 0, 0x0001 | 0x0004);
        if (flow == Invalid)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows could not start the rate limiting driver: " +
                new Win32Exception(Marshal.GetLastWin32Error()).Message);
        var network = WinDivertOpen("!loopback and (tcp or udp)", 0, 0, 0);
        if (network == Invalid)
        {
            var error = Marshal.GetLastWin32Error();
            WinDivertClose(flow);
            throw new Win32Exception(error, "Windows could not start the rate limiting driver: " + new Win32Exception(error).Message);
        }
        WinDivertSetParam(network, 0, 8192);
        WinDivertSetParam(flow, 0, 8192);
        _flow = flow;
        _network = network;
        _running = true;
        timeBeginPeriod(1);
        _flowThread = new Thread(FlowLoop) { IsBackground = true, Name = "Rate limit flows" };
        _networkThread = new Thread(NetworkLoop) { IsBackground = true, Name = "Rate limit packets" };
        _schedulerThread = new Thread(SchedulerLoop) { IsBackground = true, Name = "Rate limit scheduler" };
        _flowThread.Start();
        _networkThread.Start();
        _schedulerThread.Start();
        RefreshPorts(force: true);
        Log.Info("Rate limiting started");
    }

    private void StopDriver()
    {
        if (!_running)
            return;
        _running = false;
        WinDivertShutdown(_network, 1);
        WinDivertShutdown(_flow, 1);
        _wake.Set();
        _networkThread?.Join();
        _flowThread?.Join();
        _schedulerThread?.Join();
        lock (_gate)
        {
            foreach (var bucket in _buckets.Values)
                Drain(bucket);
            WinDivertClose(_network);
            WinDivertClose(_flow);
            _network = _flow = Invalid;
            _ports.Clear();
            _pids.Clear();
        }
        timeEndPeriod(1);
        Log.Info("Rate limiting stopped");
    }

    private void FlowLoop()
    {
        var packet = new byte[MaxPacket];
        var address = new byte[AddressSize];
        fixed (byte* p = packet)
        fixed (byte* a = address)
        {
            while (true)
            {
                if (WinDivertRecv(_flow, p, (uint)packet.Length, out _, a) == 0)
                {
                    if (!_running)
                        break;
                    var error = Marshal.GetLastWin32Error();
                    if (error == 232) // no more data
                        break;
                    Log.Warn($"Rate limit flow reader stopped ({error})");
                    break;
                }
                var flags = BinaryPrimitives.ReadUInt32LittleEndian(address.AsSpan(8));
                var ev = (flags >> 8) & 0xFF;
                var pid = BinaryPrimitives.ReadInt32LittleEndian(address.AsSpan(32));
                var port = BinaryPrimitives.ReadUInt16LittleEndian(address.AsSpan(68));
                var protocol = address[72];
                var key = PortOwners.Key(protocol, port);
                lock (_gate)
                {
                    if (ev == 1)
                    {
                        _ports[key] = pid;
                        _pids.Remove(pid);
                    }
                    else if (ev == 2 && _ports.TryGetValue(key, out var owner) && owner == pid)
                        _ports.Remove(key);
                }
            }
        }
    }

    private void NetworkLoop()
    {
        var packet = new byte[MaxPacket];
        var address = new byte[AddressSize];
        fixed (byte* p = packet)
        fixed (byte* a = address)
        {
            while (true)
            {
                if (WinDivertRecv(_network, p, (uint)packet.Length, out var length, a) == 0)
                {
                    if (!_running)
                        break;
                    var error = Marshal.GetLastWin32Error();
                    Log.Warn($"Rate limit packet reader stopped ({error})");
                    break;
                }
                try
                {
                    Handle(packet, (int)length, address, p, a);
                }
                catch (Exception ex)
                {
                    Log.Error("Rate limiting a packet failed", ex);
                    WinDivertSend(_network, p, length, out _, a);
                }
            }
        }
    }

    private void Handle(byte[] packet, int length, byte[] address, byte* p, byte* a)
    {
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(address.AsSpan(8));
        var incoming = (flags & (1u << 17)) == 0;
        if (!TryPorts(packet.AsSpan(0, length), out var protocol, out var source, out var destination))
        {
            WinDivertSend(_network, p, (uint)length, out _, a);
            return;
        }
        var key = PortOwners.Key(protocol, incoming ? destination : source);

        lock (_gate)
        {
            Bucket? bucket = null;
            if (!_ports.TryGetValue(key, out var pid))
            {
                RefreshPorts(force: false);
                _ports.TryGetValue(key, out pid);
            }
            if (pid > 0 && AppOf(pid) is { } app)
                _buckets.TryGetValue((app, incoming), out bucket);

            if (bucket is null || !_running)
            {
                WinDivertSend(_network, p, (uint)length, out _, a);
                return;
            }

            var now = Now();
            if (bucket.Queue.Count == 0 && now >= bucket.ReadyAt)
            {
                WinDivertSend(_network, p, (uint)length, out _, a);
                bucket.ReadyAt = now + length / bucket.BytesPerSecond;
                return;
            }

            var limit = (int)Math.Clamp(bucket.BytesPerSecond, 128 * 1024, 2 * 1024 * 1024);
            if (bucket.QueuedBytes + length > limit || _queuedBytes + length > MaxQueuedBytes)
                return; // Queue full: drop, as a congested link would.
            bucket.Queue.Enqueue(new Packet(packet.AsSpan(0, length).ToArray(), (byte[])address.Clone()));
            bucket.QueuedBytes += length;
            _queuedBytes += length;
        }
        _wake.Set();
    }

    internal static bool TryPorts(ReadOnlySpan<byte> packet, out byte protocol, out ushort source, out ushort destination)
    {
        protocol = 0;
        source = destination = 0;
        if (packet.Length < 1)
            return false;
        int offset;
        var version = packet[0] >> 4;
        if (version == 4)
        {
            if (packet.Length < 20)
                return false;
            offset = (packet[0] & 0x0F) * 4;
            var fragment = BinaryPrimitives.ReadUInt16BigEndian(packet[6..]) & 0x1FFF;
            if (fragment != 0 || offset < 20)
                return false;
            protocol = packet[9];
        }
        else if (version == 6)
        {
            if (packet.Length < 40)
                return false;
            protocol = packet[6];
            offset = 40;
            for (var i = 0; i < 8 && protocol is 0 or 43 or 44 or 60; i++)
            {
                if (protocol == 44)
                {
                    if (packet.Length < offset + 8)
                        return false;
                    var fragment = BinaryPrimitives.ReadUInt16BigEndian(packet[(offset + 2)..]) >> 3;
                    if (fragment != 0)
                        return false;
                    protocol = packet[offset];
                    offset += 8;
                }
                else
                {
                    if (packet.Length < offset + 8)
                        return false;
                    var next = packet[offset];
                    var size = (packet[offset + 1] + 1) * 8;
                    protocol = next;
                    offset += size;
                }
            }
        }
        else
            return false;

        if (protocol is not (6 or 17) || packet.Length < offset + 4)
            return false;
        source = BinaryPrimitives.ReadUInt16BigEndian(packet[offset..]);
        destination = BinaryPrimitives.ReadUInt16BigEndian(packet[(offset + 2)..]);
        return true;
    }

    private string? AppOf(int pid)
    {
        var now = Environment.TickCount64;
        if (_pids.TryGetValue(pid, out var cached) && cached.Expires > now)
            return cached.App;
        if (_pids.Count > 4096)
            _pids.Clear();
        var app = pid <= 4 ? null : Native.GetProcessPath(pid)?.ToLowerInvariant();
        _pids[pid] = (app, now + 5000);
        return app;
    }

    private void RefreshPorts(bool force)
    {
        lock (_gate)
        {
            var now = Environment.TickCount64;
            if (!force && now - _lastPortRefresh < 50)
                return;
            _lastPortRefresh = now;
            _ports = PortOwners.Read();
        }
    }

    private void SchedulerLoop()
    {
        var lastRefresh = Environment.TickCount64;
        while (_running)
        {
            var wait = 250;
            try
            {
                if (Environment.TickCount64 - lastRefresh >= 2000)
                {
                    lastRefresh = Environment.TickCount64;
                    RefreshPorts(force: true);
                }
                lock (_gate)
                {
                    var now = Now();
                    foreach (var bucket in _buckets.Values)
                    {
                        while (bucket.Queue.Count > 0 && now >= bucket.ReadyAt)
                        {
                            var packet = bucket.Queue.Dequeue();
                            bucket.QueuedBytes -= packet.Data.Length;
                            _queuedBytes -= packet.Data.Length;
                            Send(packet);
                            // Don't release a large burst after a long pause.
                            if (now - bucket.ReadyAt > 0.1)
                                bucket.ReadyAt = now - 0.1;
                            bucket.ReadyAt += packet.Data.Length / bucket.BytesPerSecond;
                        }
                        if (bucket.Queue.Count > 0)
                        {
                            var ms = (int)Math.Ceiling((bucket.ReadyAt - now) * 1000);
                            wait = Math.Min(wait, Math.Max(1, ms));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error("Rate limit scheduler failed", ex);
            }
            if (_running)
                _wake.WaitOne(wait);
        }
    }

    private void Drain(Bucket bucket)
    {
        while (bucket.Queue.Count > 0)
        {
            var packet = bucket.Queue.Dequeue();
            _queuedBytes -= packet.Data.Length;
            if (_network != Invalid)
                Send(packet);
        }
        bucket.QueuedBytes = 0;
    }

    private void Send(Packet packet)
    {
        fixed (byte* p = packet.Data)
        fixed (byte* a = packet.Address)
            WinDivertSend(_network, p, (uint)packet.Data.Length, out _, a);
    }

    private static double Now() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    public void Dispose()
    {
        lock (_control)
        {
            _active = false;
            StopDriver();
        }
    }

    [LibraryImport("WinDivert.dll", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial IntPtr WinDivertOpen(string filter, int layer, short priority, ulong flags);

    [LibraryImport("WinDivert.dll", SetLastError = true)]
    private static partial int WinDivertRecv(IntPtr handle, byte* packet, uint packetLength, out uint receiveLength, byte* address);

    [LibraryImport("WinDivert.dll", SetLastError = true)]
    private static partial int WinDivertSend(IntPtr handle, byte* packet, uint packetLength, out uint sendLength, byte* address);

    [LibraryImport("WinDivert.dll", SetLastError = true)]
    private static partial int WinDivertShutdown(IntPtr handle, int how);

    [LibraryImport("WinDivert.dll", SetLastError = true)]
    private static partial int WinDivertClose(IntPtr handle);

    [LibraryImport("WinDivert.dll", SetLastError = true)]
    private static partial int WinDivertSetParam(IntPtr handle, int param, ulong value);

    [LibraryImport("winmm.dll")]
    private static partial uint timeBeginPeriod(uint period);

    [LibraryImport("winmm.dll")]
    private static partial uint timeEndPeriod(uint period);
}
