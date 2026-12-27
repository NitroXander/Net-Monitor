using System.Runtime.InteropServices;
using System.Windows.Threading;
using Microsoft.Win32;

namespace NetMonitor.App.Infrastructure;

public sealed record GpuSample(double Usage, double Memory, double SharedMemory);

public sealed record HardwareSample(double Cpu, double MemoryUsed, double MemoryTotal, double DiskRead, double DiskWrite, double Gpu, double GpuMemory)
{
    public IReadOnlyDictionary<string, GpuSample> Gpus { get; init; } = new Dictionary<string, GpuSample>();
}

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
    private static List<GpuAdapter> _gpus = GpuAdapters.Enumerate();
    private static int _gpuRefreshTicks;
    public static IReadOnlyList<GpuAdapter> Gpus => _gpus;
    public static string GpuName => _gpus.Count > 0 ? string.Join(", ", _gpus.Select(g => g.Name)) : "Graphics";

    static HardwareMonitor() => _timer.Tick += (_, _) => Sample();

    public static void Start()
    {
        if (_users++ > 0)
            return;
        _pdh ??= Pdh.TryOpen();
        RefreshGpus();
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
        // External GPUs can be connected later, and a laptop's discrete GPU can wake up.
        if (++_gpuRefreshTicks >= 10)
        {
            _gpuRefreshTicks = 0;
            RefreshGpus();
        }
        var gpus = ReadGpus();
        var sample = new HardwareSample(
            cpu,
            memory.TotalPhys - memory.AvailPhys,
            memory.TotalPhys,
            _pdh?.DiskRead() ?? 0,
            _pdh?.DiskWrite() ?? 0,
            gpus.Count > 0 ? gpus.Values.Max(g => g.Usage) : 0,
            gpus.Values.Sum(g => g.Memory))
        {
            Gpus = gpus,
        };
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

    private static void RefreshGpus()
    {
        var current = GpuAdapters.Enumerate();
        if (!current.SequenceEqual(_gpus))
            _gpus = current;
    }

    private static Dictionary<string, GpuSample> ReadGpus()
    {
        var engines = new Dictionary<string, Dictionary<string, double>>();
        var dedicated = new Dictionary<string, double>();
        var shared = new Dictionary<string, double>();
        if (_pdh is not null)
        {
            foreach (var (name, value) in _pdh.GpuEngines())
            {
                if (!GpuAdapters.TryParse(name, out var id, out var engine))
                    continue;
                if (!engines.TryGetValue(id, out var byEngine))
                    engines[id] = byEngine = new Dictionary<string, double>();
                byEngine[engine] = byEngine.GetValueOrDefault(engine) + value;
            }
            foreach (var (name, value) in _pdh.GpuDedicated())
                if (GpuAdapters.TryParse(name, out var id, out _))
                    dedicated[id] = dedicated.GetValueOrDefault(id) + value;
            foreach (var (name, value) in _pdh.GpuShared())
                if (GpuAdapters.TryParse(name, out var id, out _))
                    shared[id] = shared.GetValueOrDefault(id) + value;
        }

        // Registry fallback has no LUIDs; pair its entries with the adapters reported by the counters.
        if (_gpus.Any(g => g.Id.StartsWith("registry_", StringComparison.Ordinal)))
        {
            var ids = engines.Keys.Concat(dedicated.Keys).Distinct().OrderBy(id => id, StringComparer.Ordinal).ToList();
            if (ids.Count > 0)
            {
                var mapped = new List<GpuAdapter>();
                for (var i = 0; i < Math.Max(ids.Count, _gpus.Count); i++)
                {
                    if (i < ids.Count && i < _gpus.Count)
                        mapped.Add(_gpus[i] with { Id = ids[i] });
                    else if (i < ids.Count)
                        mapped.Add(new GpuAdapter(ids[i], $"Graphics {i + 1}", 0, 0));
                    else
                        mapped.Add(_gpus[i]);
                }
                _gpus = mapped;
            }
        }

        var result = new Dictionary<string, GpuSample>();
        foreach (var gpu in _gpus)
        {
            // Like Task Manager: add up all processes on each engine, then report the busiest engine.
            var usage = engines.TryGetValue(gpu.Id, out var byEngine) && byEngine.Count > 0 ? byEngine.Values.Max() : 0;
            result[gpu.Id] = new GpuSample(Math.Clamp(usage, 0, 100), dedicated.GetValueOrDefault(gpu.Id), shared.GetValueOrDefault(gpu.Id));
        }
        return result;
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
        private readonly IntPtr _read, _write, _gpu, _gpuMemory, _gpuShared;

        private Pdh(IntPtr query)
        {
            _query = query;
            _read = Add(@"\PhysicalDisk(_Total)\Disk Read Bytes/sec");
            _write = Add(@"\PhysicalDisk(_Total)\Disk Write Bytes/sec");
            _gpu = Add(@"\GPU Engine(*)\Utilization Percentage");
            _gpuMemory = Add(@"\GPU Adapter Memory(*)\Dedicated Usage");
            _gpuShared = Add(@"\GPU Adapter Memory(*)\Shared Usage");
        }

        public static Pdh? TryOpen() => PdhOpenQuery(null, IntPtr.Zero, out var query) == 0 ? new Pdh(query) : null;

        private IntPtr Add(string path) => PdhAddEnglishCounter(_query, path, IntPtr.Zero, out var counter) == 0 ? counter : IntPtr.Zero;

        public void Collect() => PdhCollectQueryData(_query);

        public double DiskRead() => Single(_read);
        public double DiskWrite() => Single(_write);
        public List<(string Name, double Value)> GpuEngines() => Read(_gpu);
        public List<(string Name, double Value)> GpuDedicated() => Read(_gpuMemory);
        public List<(string Name, double Value)> GpuShared() => Read(_gpuShared);

        private static double Single(IntPtr counter)
        {
            if (counter == IntPtr.Zero || PdhGetFormattedCounterValue(counter, FormatDouble, out _, out var value) != 0 || value.Status != 0)
                return 0;
            return value.Value;
        }

        private static List<(string Name, double Value)> Read(IntPtr counter)
        {
            var result = new List<(string, double)>();
            if (counter == IntPtr.Zero)
                return result;
            uint size = 0;
            if (PdhGetFormattedCounterArray(counter, FormatDouble | FormatNoCap100, ref size, out _, IntPtr.Zero) != MoreData || size == 0)
                return result;
            var buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                if (PdhGetFormattedCounterArray(counter, FormatDouble | FormatNoCap100, ref size, out var count, buffer) != 0)
                    return result;
                var itemSize = Marshal.SizeOf<CounterItem>();
                for (var i = 0; i < count; i++)
                {
                    var item = Marshal.PtrToStructure<CounterItem>(buffer + i * itemSize);
                    if (item.Value.Status is 0 or 1 && item.Name != IntPtr.Zero && double.IsFinite(item.Value.Value))
                        result.Add((Marshal.PtrToStringUni(item.Name) ?? "", item.Value.Value));
                }
                return result;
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
