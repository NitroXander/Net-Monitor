using System.Runtime.InteropServices;
using System.Windows.Threading;
using Microsoft.Win32;

namespace NetMonitor.App.Infrastructure;

public sealed record HardwareSample(double Cpu, double MemoryUsed, double MemoryTotal, double DiskRead, double DiskWrite, double Gpu, double GpuMemory);

/// <summary>Samples CPU, memory, disk and GPU once a second while someone is watching, keeping the last five minutes.</summary>
public static class HardwareMonitor
{
    public const int Capacity = 300;

    private static readonly List<HardwareSample> _history = [];
    private static readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private static Pdh? _pdh;
    private static (ulong Idle, ulong Total)? _lastCpu;
    private static int _users;

    public static IReadOnlyList<HardwareSample> History => _history;
    public static event Action? Sampled;

    public static string CpuName { get; } = Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null) is string cpu
        ? cpu.Trim() : "Processor";
    public static string GpuName { get; } = FindGpuName();

    static HardwareMonitor() => _timer.Tick += (_, _) => Sample();

    public static void Start()
    {
        if (_users++ > 0)
            return;
        _pdh ??= Pdh.TryOpen();
        _pdh?.Collect();
        CpuTimes();
        _timer.Start();
    }

    public static void Stop()
    {
        if (_users == 0 || --_users > 0)
            return;
        _timer.Stop();
        _lastCpu = null;
    }

    private static void Sample()
    {
        var cpu = CpuTimes();
        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        GlobalMemoryStatusEx(ref memory);
        _pdh?.Collect();
        var sample = new HardwareSample(
            cpu,
            memory.TotalPhys - memory.AvailPhys,
            memory.TotalPhys,
            _pdh?.DiskRead() ?? 0,
            _pdh?.DiskWrite() ?? 0,
            Math.Min(100, _pdh?.Gpu() ?? 0),
            _pdh?.GpuMemory() ?? 0);
        _history.Add(sample);
        if (_history.Count > Capacity)
            _history.RemoveAt(0);
        Sampled?.Invoke();
    }

    private static double CpuTimes()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user))
            return 0;
        // Kernel time includes idle time.
        var now = (Idle: idle, Total: kernel + user);
        var usage = 0.0;
        if (_lastCpu is { } last && now.Total > last.Total)
            usage = 100.0 * (1 - (double)(now.Idle - last.Idle) / (now.Total - last.Total));
        _lastCpu = now;
        return Math.Clamp(usage, 0, 100);
    }

    private static string FindGpuName()
    {
        const string displayClass = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(displayClass);
            foreach (var name in key?.GetSubKeyNames() ?? [])
            {
                using var adapter = key!.OpenSubKey(name);
                if (adapter?.GetValue("DriverDesc") is string desc && !desc.Contains("Basic", StringComparison.OrdinalIgnoreCase)
                    && !desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase))
                    return desc;
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
        {
        }
        return "Graphics";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);

    /// <summary>Performance counters for disk and GPU (the GPU ones are missing on older drivers, so each is optional).</summary>
    private sealed class Pdh
    {
        private const uint FormatDouble = 0x200;
        private const uint FormatNoCap100 = 0x8000;
        private const uint MoreData = 0x800007D2;

        private readonly IntPtr _query;
        private readonly IntPtr _read, _write, _gpu, _gpuMemory;

        private Pdh(IntPtr query)
        {
            _query = query;
            _read = Add(@"\PhysicalDisk(_Total)\Disk Read Bytes/sec");
            _write = Add(@"\PhysicalDisk(_Total)\Disk Write Bytes/sec");
            _gpu = Add(@"\GPU Engine(*engtype_3D)\Utilization Percentage");
            _gpuMemory = Add(@"\GPU Adapter Memory(*)\Dedicated Usage");
        }

        public static Pdh? TryOpen() => PdhOpenQuery(null, IntPtr.Zero, out var query) == 0 ? new Pdh(query) : null;

        private IntPtr Add(string path) => PdhAddEnglishCounter(_query, path, IntPtr.Zero, out var counter) == 0 ? counter : IntPtr.Zero;

        public void Collect() => PdhCollectQueryData(_query);

        public double DiskRead() => Single(_read);
        public double DiskWrite() => Single(_write);
        public double Gpu() => Sum(_gpu);
        public double GpuMemory() => Sum(_gpuMemory);

        private static double Single(IntPtr counter)
        {
            if (counter == IntPtr.Zero || PdhGetFormattedCounterValue(counter, FormatDouble, out _, out var value) != 0 || value.Status != 0)
                return 0;
            return value.Value;
        }

        private static double Sum(IntPtr counter)
        {
            if (counter == IntPtr.Zero)
                return 0;
            uint size = 0;
            if (PdhGetFormattedCounterArray(counter, FormatDouble | FormatNoCap100, ref size, out _, IntPtr.Zero) != MoreData || size == 0)
                return 0;
            var buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                if (PdhGetFormattedCounterArray(counter, FormatDouble | FormatNoCap100, ref size, out var count, buffer) != 0)
                    return 0;
                var itemSize = Marshal.SizeOf<CounterItem>();
                var total = 0.0;
                for (var i = 0; i < count; i++)
                {
                    var item = Marshal.PtrToStructure<CounterItem>(buffer + i * itemSize);
                    if (item.Value.Status == 0)
                        total += item.Value.Value;
                }
                return total;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct CounterValue
        {
            [FieldOffset(0)] public uint Status;
            [FieldOffset(8)] public double Value;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CounterItem
        {
            public IntPtr Name;
            public CounterValue Value;
        }

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhOpenQuery(string? dataSource, IntPtr userData, out IntPtr query);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhAddEnglishCounter(IntPtr query, string path, IntPtr userData, out IntPtr counter);

        [DllImport("pdh.dll")]
        private static extern uint PdhCollectQueryData(IntPtr query);

        [DllImport("pdh.dll")]
        private static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, out uint type, out CounterValue value);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint bufferSize, out uint itemCount, IntPtr buffer);
    }
}
