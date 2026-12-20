using System.Collections.Concurrent;
using System.ComponentModel;
using System.Net;
using System.Runtime.InteropServices;
using static NetMonitor.Service.Capture.EtwNative;

namespace NetMonitor.Service.Capture;

/// <summary>
/// Real-time ETW session on the Microsoft-Windows-DNS-Client provider. Every completed lookup maps the answered
/// addresses to the name that was asked for, so traffic to an IP can be shown as the domain the app wanted.
/// Lookups an app does itself (for example browser DNS-over-HTTPS) are not visible here.
/// </summary>
internal sealed unsafe class DnsClientTrace : IDisposable
{
    private const string SessionName = "NetMonitor-DNS";
    private const int PropertiesBufferSize = 1024;
    private const int QueryCompletedEvent = 3008;
    private const int MaxEntries = 20_000;

    private static readonly Guid DnsClientProvider = new("1c95126e-7eea-49a9-a3fe-a378b03ddb4d");
    private static DnsClientTrace? s_current;

    private readonly ConcurrentDictionary<string, string> _domains = new();
    private ulong _traceHandle = INVALID_PROCESSTRACE_HANDLE;
    private IntPtr _loggerName;
    private Thread? _thread;

    /// <summary>Addresses that got a (new) domain since the last drain, for updating stored hosts.</summary>
    public ConcurrentQueue<(string Ip, string Domain)> Updates { get; } = new();

    public string? DomainOf(string ip) => _domains.TryGetValue(ip, out var domain) ? domain : null;

    public void Start()
    {
        s_current = this;
        StopSession();

        var props = AllocProperties();
        ulong session;
        try
        {
            var err = StartTrace(out session, SessionName, props);
            if (err == ERROR_ALREADY_EXISTS)
            {
                StopSession();
                FillProperties(props, forStart: true);
                err = StartTrace(out session, SessionName, props);
            }
            if (err != 0)
                throw new Win32Exception(err, $"Could not start DNS trace (error {err}).");
        }
        finally
        {
            NativeMemory.Free(props);
        }

        const byte informationLevel = 4;
        var enable = EnableTraceEx2(session, DnsClientProvider, EVENT_CONTROL_CODE_ENABLE_PROVIDER, informationLevel, ulong.MaxValue, 0, 0, IntPtr.Zero);
        if (enable != 0)
        {
            StopSession();
            throw new Win32Exception(enable, $"Could not enable the DNS client provider (error {enable}).");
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
            throw new Win32Exception(err, $"Could not open DNS trace (error {err}).");
        }

        _thread = new Thread(() =>
        {
            var handle = _traceHandle;
            var err = ProcessTrace(&handle, 1, IntPtr.Zero, IntPtr.Zero);
            if (err != 0)
                Log.Warn($"DNS ProcessTrace exited with error {err}");
        }) { IsBackground = true, Name = "ETW DNS" };
        _thread.Start();
    }

    [UnmanagedCallersOnly]
    private static void OnEvent(EVENT_RECORD* record)
    {
        try
        {
            if (s_current is { } trace && record->EventHeader.ProviderId == DnsClientProvider &&
                record->EventHeader.EventDescriptor.Id == QueryCompletedEvent)
            {
                trace.OnQueryCompleted((byte*)record->UserData, record->UserDataLength);
            }
        }
        catch
        {
            // Never let an exception escape into native ETW code.
        }
    }

    /// <summary>Payload: QueryName (string), QueryType (uint32), QueryOptions (uint64), QueryStatus (uint32), QueryResults (string).</summary>
    private void OnQueryCompleted(byte* data, int length)
    {
        var offset = 0;
        var name = ReadString(data, length, ref offset);
        if (name is null || offset + 16 > length)
            return;
        var status = *(uint*)(data + offset + 12);
        offset += 16;
        var results = ReadString(data, length, ref offset);
        if (status != 0 || string.IsNullOrEmpty(results))
            return;

        name = name.TrimEnd('.').ToLowerInvariant();
        if (name.Length == 0 || name.EndsWith(".in-addr.arpa", StringComparison.Ordinal) || name.EndsWith(".ip6.arpa", StringComparison.Ordinal))
            return;

        foreach (var part in results.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var text = part.StartsWith("::ffff:", StringComparison.OrdinalIgnoreCase) ? part[7..] : part;
            if (!IPAddress.TryParse(text, out var address))
                continue;
            var ip = address.ToString();
            if (_domains.TryGetValue(ip, out var known) && known == name)
                continue;
            if (_domains.Count >= MaxEntries)
                _domains.Clear();
            _domains[ip] = name;
            Updates.Enqueue((ip, name));
        }
    }

    private static string? ReadString(byte* data, int length, ref int offset)
    {
        var start = offset;
        while (offset + 1 < length)
        {
            if (*(char*)(data + offset) == '\0')
            {
                var value = new string((char*)(data + start), 0, (offset - start) / 2);
                offset += 2;
                return value;
            }
            offset += 2;
        }
        return null;
    }

    private static EVENT_TRACE_PROPERTIES* AllocProperties()
    {
        var props = (EVENT_TRACE_PROPERTIES*)NativeMemory.AllocZeroed(PropertiesBufferSize);
        FillProperties(props, forStart: true);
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
        props->Wnode.ClientContext = 1;
        props->LogFileMode = EVENT_TRACE_REAL_TIME_MODE;
        props->FlushTimer = 1;
        props->BufferSize = 16;
        props->MinimumBuffers = 2;
        props->MaximumBuffers = 8;
    }

    private static void StopSession()
    {
        var props = (EVENT_TRACE_PROPERTIES*)NativeMemory.AllocZeroed(PropertiesBufferSize);
        try
        {
            FillProperties(props, forStart: false);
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
        if (s_current == this)
            s_current = null;
    }
}
