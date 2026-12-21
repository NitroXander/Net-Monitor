using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using NetMonitor.Core;
using NetMonitor.Service.Storage;

namespace NetMonitor.Service.Firewall;

/// <summary>
/// Records connections Windows Firewall blocks, from Security log event 5157 ("The Windows Filtering Platform has
/// blocked a connection"). Windows only writes those events while failure auditing of "Filtering Platform Connection"
/// is on, so it is switched on and off with the setting. Identical attempts within a minute are stored as one row.
/// </summary>
internal sealed partial class BlockedLog : IDisposable
{
    /// <summary>Audit subcategory "Filtering Platform Connection" (GUID, so it works in every Windows language).</summary>
    private const string AuditSubcategory = "{0CCE9226-69AE-11D9-BED3-505054503030}";
    private const int FlushSeconds = 60;
    private const int MaxPerPoll = 2000;

    private readonly UsageStore _store;
    private readonly Lock _lock = new();
    private readonly Dictionary<(string? App, string Dir, string Ip, int Rp, int Lp, string Proto), BlockedInfo> _pending = new();
    private Timer? _timer;
    private Dictionary<string, string> _devices = new(StringComparer.OrdinalIgnoreCase);
    private long _lastRecord;
    private long _lastFlush;
    private int _running;

    public BlockedLog(UsageStore store) => _store = store;

    public bool Running => _timer is not null;

    public void SetEnabled(bool enabled)
    {
        lock (_lock)
        {
            if (enabled == Running)
                return;
            if (enabled)
            {
                SetAuditing(true);
                _devices = DeviceMap();
                _lastRecord = LatestRecordId();
                _lastFlush = ByteFormat.UnixNow();
                _timer = new Timer(_ => Poll(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
                Log.Info("Blocked connection log started");
            }
            else
            {
                _timer?.Dispose();
                _timer = null;
                Flush(all: true);
                SetAuditing(false);
                Log.Info("Blocked connection log stopped");
            }
        }
    }

    /// <summary>Stored rows plus the ones still being counted, newest first.</summary>
    public List<BlockedInfo> Query(long from, long to, int limit)
    {
        List<BlockedInfo> pending;
        lock (_lock)
            pending = [.. _pending.Values.Where(b => b.Time >= from && b.Time <= to)];
        return [.. pending.Concat(_store.Blocked(from, to, limit)).OrderByDescending(b => b.Time).Take(limit)];
    }

    private void Poll()
    {
        if (Interlocked.Exchange(ref _running, 1) == 1)
            return;
        try
        {
            var events = ReadSince(_lastRecord);
            lock (_lock)
            {
                foreach (var (record, xml) in events)
                {
                    _lastRecord = Math.Max(_lastRecord, record);
                    if (Parse(xml) is { } row)
                        Count(row);
                }
                if (ByteFormat.UnixNow() - _lastFlush >= FlushSeconds)
                    Flush(all: false);
            }
        }
        catch (Exception ex)
        {
            Log.Error("Reading blocked connections failed", ex);
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    private void Count(BlockedInfo row)
    {
        var key = (row.AppPath, row.Direction, row.RemoteIp, row.RemotePort, row.LocalPort, row.Protocol);
        if (_pending.TryGetValue(key, out var existing))
            existing.Count++;
        else if (_pending.Count < 5000)
            _pending[key] = row;
    }

    private void Flush(bool all)
    {
        var now = ByteFormat.UnixNow();
        _lastFlush = now;
        var done = _pending.Where(p => all || now - p.Value.Time >= FlushSeconds).ToList();
        if (done.Count == 0)
            return;
        foreach (var (key, _) in done)
            _pending.Remove(key);
        _store.AddBlocked(done.Select(d => d.Value));
    }

    private BlockedInfo? Parse(string xml)
    {
        var data = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match m in DataField().Matches(xml))
            data[m.Groups[1].Value] = WebUtility.HtmlDecode(m.Groups[2].Value);
        if (!data.TryGetValue("DestAddress", out var remote) || !data.TryGetValue("SourceAddress", out var local))
            return null;
        // Broadcast and multicast drops (discovery chatter from other devices) would drown everything else.
        if (IPAddress.TryParse(local, out var localIp) && IsBroadcastOrMulticast(localIp))
            return null;
        if (IPAddress.TryParse(remote, out var remoteIp) && IsBroadcastOrMulticast(remoteIp))
            return null;
        var time = TimeCreated().Match(xml) is { Success: true } t && DateTimeOffset.TryParse(t.Groups[1].Value, out var created)
            ? created.ToUnixTimeSeconds() : ByteFormat.UnixNow();
        return new BlockedInfo
        {
            Time = time,
            AppPath = DosPath(data.GetValueOrDefault("Application")),
            Direction = data.GetValueOrDefault("Direction") == "%%14592" ? "In" : "Out",
            RemoteIp = remote,
            RemotePort = int.TryParse(data.GetValueOrDefault("DestPort"), out var rp) ? rp : 0,
            LocalPort = int.TryParse(data.GetValueOrDefault("SourcePort"), out var lp) ? lp : 0,
            Protocol = data.GetValueOrDefault("Protocol") switch { "6" => "TCP", "17" => "UDP", "1" or "58" => "ICMP", var p => p ?? "" },
            Count = 1,
        };
    }

    private static bool IsBroadcastOrMulticast(IPAddress ip)
    {
        if (ip.IsIPv6Multicast)
            return true;
        if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            return false;
        var b = ip.GetAddressBytes();
        return b[0] >= 224 || b[3] == 255;
    }

    /// <summary>Turns "\device\harddiskvolume3\program files\app.exe" into "c:\program files\app.exe".</summary>
    private string? DosPath(string? path)
    {
        if (string.IsNullOrEmpty(path) || path == "System")
            return path is null or "" ? null : "System";
        foreach (var (device, drive) in _devices)
        {
            if (path.StartsWith(device + "\\", StringComparison.OrdinalIgnoreCase))
                return (drive + path[device.Length..]).ToLowerInvariant();
        }
        return path.ToLowerInvariant();
    }

    private static unsafe Dictionary<string, string> DeviceMap()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var buffer = stackalloc char[1024];
        foreach (var drive in DriveInfo.GetDrives())
        {
            var letter = drive.Name.TrimEnd('\\');
            if (QueryDosDevice(letter, buffer, 1024) > 0)
                map[new string(buffer)] = letter;
        }
        return map;
    }

    internal static void SetAuditing(bool on)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("auditpol.exe",
                $"/set /subcategory:{AuditSubcategory} /failure:{(on ? "enable" : "disable")}")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            });
            process?.StandardOutput.ReadToEnd();
            process?.WaitForExit(10_000);
            if (process?.ExitCode is not 0)
                Log.Warn($"auditpol exited with {process?.ExitCode}");
        }
        catch (Exception ex)
        {
            Log.Error("Could not change firewall auditing", ex);
        }
    }

    private static long LatestRecordId()
    {
        var latest = Query("*[System[(EventID=5157)]]", reverse: true, max: 1);
        return latest.Count > 0 ? latest[0].Record : 0;
    }

    private static List<(long Record, string Xml)> ReadSince(long record) =>
        Query($"*[System[(EventID=5157) and (EventRecordID > {record})]]", reverse: false, max: MaxPerPoll);

    private static unsafe List<(long Record, string Xml)> Query(string xpath, bool reverse, int max)
    {
        const uint channelPath = 0x1, forward = 0x100, backward = 0x200, renderXml = 1;
        var result = new List<(long, string)>();
        var query = EvtQuery(IntPtr.Zero, "Security", xpath, channelPath | (reverse ? backward : forward));
        if (query == IntPtr.Zero)
            return result;
        try
        {
            var handles = stackalloc IntPtr[64];
            var buffer = new char[8192];
            while (result.Count < max && EvtNext(query, 64, handles, 0, 0, out var returned) && returned > 0)
            {
                for (var i = 0; i < returned; i++)
                {
                    try
                    {
                        if (result.Count >= max)
                            continue;
                        fixed (char* p = buffer)
                        {
                            if (!EvtRender(IntPtr.Zero, handles[i], renderXml, (uint)(buffer.Length * 2), p, out var used, out _))
                                continue;
                            var xml = new string(p, 0, Math.Max(0, (int)used / 2 - 1));
                            if (RecordId().Match(xml) is { Success: true } m)
                                result.Add((long.Parse(m.Groups[1].Value), xml));
                        }
                    }
                    finally
                    {
                        EvtClose(handles[i]);
                    }
                }
            }
        }
        finally
        {
            EvtClose(query);
        }
        return result;
    }

    [GeneratedRegex(@"<Data Name='(\w+)'>([^<]*)</Data>")]
    private static partial Regex DataField();

    [GeneratedRegex(@"<EventRecordID>(\d+)</EventRecordID>")]
    private static partial Regex RecordId();

    [GeneratedRegex(@"<TimeCreated SystemTime='([^']+)'")]
    private static partial Regex TimeCreated();

    [LibraryImport("wevtapi.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial IntPtr EvtQuery(IntPtr session, string path, string query, uint flags);

    [LibraryImport("wevtapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool EvtNext(IntPtr resultSet, uint size, IntPtr* events, uint timeout, uint flags, out uint returned);

    [LibraryImport("wevtapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool EvtRender(IntPtr context, IntPtr fragment, uint flags, uint bufferSize, char* buffer, out uint used, out uint properties);

    [LibraryImport("wevtapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EvtClose(IntPtr handle);

    [LibraryImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial uint QueryDosDevice(string device, char* target, uint max);

    public void Dispose()
    {
        lock (_lock)
        {
            _timer?.Dispose();
            _timer = null;
            Flush(all: true);
        }
    }
}
