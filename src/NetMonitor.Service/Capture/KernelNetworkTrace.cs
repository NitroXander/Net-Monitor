using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using static NetMonitor.Service.Capture.EtwNative;

namespace NetMonitor.Service.Capture;

/// <summary>
/// Private kernel "system logger" ETW session that receives TCP/UDP send/receive events
/// with the owning process id. Requires administrator rights and Windows 8 or later.
/// </summary>
internal sealed unsafe class KernelNetworkTrace : IDisposable
{
    private const string SessionName = "NetMonitor-Kernel-Network";
    private const int PropertiesBufferSize = 1024;

    private static readonly Guid SessionGuid = new("6f1c2b0e-3d57-4c55-9a43-0b6c1d3e8a21");
    private static readonly Guid TcpIpProvider = new("9a280ac0-c8e0-11d1-84e2-00c04fb998a2");
    private static readonly Guid UdpIpProvider = new("bf3a50c5-a9c9-4988-a005-2df0b7c80f80");

    private static TrafficAggregator? s_sink;

    private ulong _traceHandle = INVALID_PROCESSTRACE_HANDLE;
    private IntPtr _loggerName;
    private Thread? _thread;

    public void Start(TrafficAggregator sink)
    {
        if (sizeof(EVENT_TRACE_LOGFILEW) != 448 || sizeof(EVENT_TRACE_PROPERTIES) != 120 || sizeof(EVENT_RECORD) != 112)
            throw new PlatformNotSupportedException("Unexpected ETW structure layout (64-bit Windows required).");

        s_sink = sink;
        StopSession();

        var props = AllocProperties(forStart: true);
        try
        {
            var err = StartTrace(out _, SessionName, props);
            if (err == ERROR_ALREADY_EXISTS)
            {
                StopSession();
                FillProperties(props, forStart: true);
                err = StartTrace(out _, SessionName, props);
            }
            if (err != 0)
                throw new Win32Exception(err, $"Could not start kernel network trace (error {err}).");
        }
        finally
        {
            NativeMemory.Free(props);
        }

        _loggerName = Marshal.StringToHGlobalUni(SessionName);
        var logfile = new EVENT_TRACE_LOGFILEW
        {
            LoggerName = _loggerName,
            ProcessTraceMode = PROCESS_TRACE_MODE_REAL_TIME | PROCESS_TRACE_MODE_EVENT_RECORD,
            EventRecordCallback = (IntPtr)(delegate* unmanaged<EVENT_RECORD*, void>)&OnEvent,
        };
        _traceHandle = OpenTrace(&logfile);
        if (_traceHandle == INVALID_PROCESSTRACE_HANDLE)
        {
            var err = Marshal.GetLastPInvokeError();
            StopSession();
            throw new Win32Exception(err, $"Could not open kernel network trace (error {err}).");
        }

        _thread = new Thread(ProcessLoop) { IsBackground = true, Name = "ETW network" };
        _thread.Start();
    }

    private void ProcessLoop()
    {
        var handle = _traceHandle;
        var err = ProcessTrace(&handle, 1, IntPtr.Zero, IntPtr.Zero);
        if (err != 0)
            Log.Warn($"ProcessTrace exited with error {err}");
    }

    [UnmanagedCallersOnly]
    private static void OnEvent(EVENT_RECORD* record)
    {
        try
        {
            var sink = s_sink;
            if (sink is null)
                return;

            ref var header = ref record->EventHeader;
            if (header.EventDescriptor.Version < 1)
                return;
            if (header.ProviderId != TcpIpProvider && header.ProviderId != UdpIpProvider)
                return;

            bool receive, ipv6;
            switch (header.EventDescriptor.Opcode)
            {
                case 10: receive = false; ipv6 = false; break;
                case 11: receive = true; ipv6 = false; break;
                case 26: receive = false; ipv6 = true; break;
                case 27: receive = true; ipv6 = true; break;
                default: return;
            }

            // Payload layout (TcpIp/UdpIp v2): uint32 PID, uint32 size, daddr, saddr (4 or 16 bytes each),
            // dport, sport (uint16, network byte order). For TCP daddr/dport are always the remote end; for UDP
            // they are the packet's destination, so on receive the remote end is saddr/sport.
            var data = (byte*)record->UserData;
            if (record->UserDataLength < (ipv6 ? 44 : 20))
                return;

            var pid = *(int*)data;
            var size = *(uint*)(data + 4);
            var protocol = header.ProviderId == TcpIpProvider ? (byte)6 : (byte)17;
            var swap = protocol == 17 && receive;
            var addrSize = ipv6 ? 16 : 4;
            var remoteAddr = data + 8 + (swap ? addrSize : 0);
            var portOffset = 8 + 2 * addrSize;
            var dport = BinaryPrimitives.ReverseEndianness(*(ushort*)(data + portOffset));
            var sport = BinaryPrimitives.ReverseEndianness(*(ushort*)(data + portOffset + 2));
            var (remotePort, localPort) = swap ? (sport, dport) : (dport, sport);
            if (ipv6)
                sink.AddV6(pid, remoteAddr, remotePort, localPort, protocol, size, receive);
            else
                sink.AddV4(pid, *(uint*)remoteAddr, remotePort, localPort, protocol, size, receive);
        }
        catch
        {
            // Never let an exception escape into native ETW code.
        }
    }

    private static EVENT_TRACE_PROPERTIES* AllocProperties(bool forStart)
    {
        var props = (EVENT_TRACE_PROPERTIES*)NativeMemory.AllocZeroed(PropertiesBufferSize);
        FillProperties(props, forStart);
        return props;
    }

    private static void FillProperties(EVENT_TRACE_PROPERTIES* props, bool forStart)
    {
        NativeMemory.Clear(props, PropertiesBufferSize);
        props->Wnode.BufferSize = PropertiesBufferSize;
        props->Wnode.Flags = WNODE_FLAG_TRACED_GUID;
        props->LoggerNameOffset = (uint)sizeof(EVENT_TRACE_PROPERTIES);
        if (!forStart)
            return;

        props->Wnode.Guid = SessionGuid;
        props->Wnode.ClientContext = 1;
        props->LogFileMode = EVENT_TRACE_REAL_TIME_MODE | EVENT_TRACE_SYSTEM_LOGGER_MODE;
        props->EnableFlags = EVENT_TRACE_FLAG_NETWORK_TCPIP;
        props->FlushTimer = 1;
        props->BufferSize = 64;
        props->MinimumBuffers = 4;
        props->MaximumBuffers = 32;
    }

    private static void StopSession()
    {
        var props = AllocProperties(forStart: false);
        try
        {
            ControlTrace(0, SessionName, props, EVENT_TRACE_CONTROL_STOP);
        }
        finally
        {
            NativeMemory.Free(props);
        }
    }

    public void Dispose()
    {
        StopSession();
        if (_traceHandle != INVALID_PROCESSTRACE_HANDLE)
        {
            CloseTrace(_traceHandle);
            _traceHandle = INVALID_PROCESSTRACE_HANDLE;
        }
        _thread?.Join(TimeSpan.FromSeconds(3));
        if (_loggerName != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_loggerName);
            _loggerName = IntPtr.Zero;
        }
        s_sink = null;
    }
}
