using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows.Threading;

namespace NetMonitor.App.Infrastructure;

public sealed record GpuSample(double Usage, double Memory, double SharedMemory);

public sealed record HardwareSample(double Cpu, double MemoryUsed, double MemoryTotal, double DiskRead, double DiskWrite, double Gpu, double GpuMemory)
{
    public IReadOnlyDictionary<string, GpuSample> Gpus { get; init; } = new Dictionary<string, GpuSample>();
}

public sealed record GpuAdapter(string Id, string Name, ulong DedicatedMemory, ulong SharedMemory);

/// <summary>Samples Linux CPU, memory, disk and GPU counters once a second.</summary>
public static class HardwareMonitor
{
    public const int Capacity = 300;
    private static readonly List<HardwareSample> _history = [];
    private static readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private static (ulong Idle, ulong Total)? _lastCpu;
    private static (ulong Read, ulong Write, long Time)? _lastDisk;
    private static int _users;
    private static List<GpuAdapter> _gpus = [];
    private static int _gpuRefreshTicks;
    private static Dictionary<string, GpuSample> _nvidia = new();
    private static int _nvidiaBusy;

    public static IReadOnlyList<HardwareSample> History => _history;
    public static event Action? Sampled;
    public static string CpuName { get; } = ReadCpuName();
    public static IReadOnlyList<GpuAdapter> Gpus => _gpus;
    public static string GpuName => _gpus.Count > 0 ? string.Join(", ", _gpus.Select(g => g.Name)) : "Graphics";

    static HardwareMonitor()
    {
        _timer.Tick += (_, _) => Sample();
        RefreshGpus();
    }

    public static void Start()
    {
        if (_users++ > 0) return;
        RefreshGpus();
        CpuTimes();
        DiskRates();
        _timer.Start();
    }

    public static void Stop()
    {
        if (_users == 0 || --_users > 0) return;
        _timer.Stop();
        _lastCpu = null;
        _lastDisk = null;
    }

    private static string? Read(string path)
    {
        try { return File.ReadAllText(path).Trim(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static ulong Number(string? s) =>
        ulong.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;

    private static string ReadCpuName()
    {
        var text = Read("/proc/cpuinfo");
        if (text != null)
        {
            foreach (var line in text.Split('\n'))
            {
                var i = line.IndexOf(':');
                if (i < 0) continue;
                var key = line[..i].Trim();
                if (key is "model name" or "Hardware" or "cpu model" or "Processor")
                {
                    var value = line[(i + 1)..].Trim();
                    if (value.Length > 0) return value;
                }
            }
        }
        return "Processor";
    }

    private static double CpuTimes()
    {
        var text = Read("/proc/stat");
        if (text == null) return 0;
        var line = text.Split('\n')[0];
        var values = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(Number).ToArray();
        if (values.Length < 4) return 0;
        // guest and guest_nice are already included in user and nice.
        ulong total = 0;
        for (int i = 0; i < Math.Min(8, values.Length); i++) total += values[i];
        ulong idle = values[3] + (values.Length > 4 ? values[4] : 0);
        double usage = 0;
        if (_lastCpu is { } last && total > last.Total && idle >= last.Idle)
            usage = 100.0 * (1 - (double)(idle - last.Idle) / (total - last.Total));
        _lastCpu = (idle, total);
        return Math.Clamp(usage, 0, 100);
    }

    private static (double Used, double Total) Memory()
    {
        var text = Read("/proc/meminfo");
        if (text == null) return (0, 0);
        var values = new Dictionary<string, double>();
        foreach (var line in text.Split('\n'))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
                values[parts[0].TrimEnd(':')] = n * 1024;
        }
        double total = values.GetValueOrDefault("MemTotal");
        double available = values.TryGetValue("MemAvailable", out var a) ? a :
            values.GetValueOrDefault("MemFree") + values.GetValueOrDefault("Buffers") + values.GetValueOrDefault("Cached");
        return (Math.Max(0, total - available), total);
    }

    private static (double Read, double Write) DiskRates()
    {
        var text = Read("/proc/diskstats");
        if (text == null) return (0, 0);
        ulong read = 0, write = 0;
        foreach (var line in text.Split('\n'))
        {
            var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (p.Length < 10) continue;
            var name = p[2];
            // Count whole physical devices only, avoiding duplicate counts from partitions and virtual layers.
            if (name.StartsWith("loop") || name.StartsWith("ram") || name.StartsWith("dm-") ||
                name.StartsWith("md") || name.StartsWith("zram") || name.StartsWith("sr")) continue;
            if (!Directory.Exists("/sys/block/" + name)) continue;
            read += Number(p[5]);
            write += Number(p[9]);
        }
        long now = Stopwatch.GetTimestamp();
        double r = 0, w = 0;
        if (_lastDisk is { } last)
        {
            double seconds = (now - last.Time) / (double)Stopwatch.Frequency;
            if (seconds > 0)
            {
                if (read >= last.Read) r = (read - last.Read) * 512.0 / seconds;
                if (write >= last.Write) w = (write - last.Write) * 512.0 / seconds;
            }
        }
        _lastDisk = (read, write, now);
        return (r, w);
    }

    private static void RefreshGpus()
    {
        var result = new List<GpuAdapter>();
        try
        {
            if (Directory.Exists("/sys/class/drm"))
            {
                foreach (var card in Directory.EnumerateDirectories("/sys/class/drm").OrderBy(x => x))
                {
                    var id = Path.GetFileName(card);
                    if (!Regex.IsMatch(id, @"^card\d+$")) continue;
                    var dev = Path.Combine(card, "device");
                    var vendor = Read(Path.Combine(dev, "vendor"))?.Replace("0x", "");
                    var device = Read(Path.Combine(dev, "device"))?.Replace("0x", "");
                    var name = Read(Path.Combine(dev, "product_name")) ?? Read(Path.Combine(dev, "label"));
                    if (string.IsNullOrEmpty(name))
                    {
                        name = vendor switch
                        {
                            "1002" => "AMD Radeon",
                            "10de" => "NVIDIA",
                            "8086" => "Intel Graphics",
                            null => "Graphics adapter",
                            _ => "Graphics adapter " + vendor
                        };
                        if (device != null) name += $" ({device})";
                    }
                    result.Add(new GpuAdapter(id, name!, Number(Read(Path.Combine(dev, "mem_info_vram_total"))),
                        Number(Read(Path.Combine(dev, "mem_info_gtt_total")))));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (!result.SequenceEqual(_gpus)) _gpus = result;
    }

    private static void PollNvidia()
    {
        if (!_gpus.Any(g => g.Name.StartsWith("NVIDIA", StringComparison.Ordinal))) return;
        if (Interlocked.Exchange(ref _nvidiaBusy, 1) == 1) return;
        var ids = _gpus.Where(g => g.Name.StartsWith("NVIDIA", StringComparison.Ordinal)).Select(g => g.Id).ToArray();
        _ = Task.Run(() =>
        {
            try
            {
                var output = LinuxDesktop.Run("nvidia-smi",
                    ["--query-gpu=utilization.gpu,memory.used", "--format=csv,noheader,nounits"], 1500);
                if (output == null) return;
                var map = new Dictionary<string, GpuSample>();
                var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < lines.Length && i < ids.Length; i++)
                {
                    var p = lines[i].Split(',');
                    if (p.Length < 2) continue;
                    double.TryParse(p[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var usage);
                    double.TryParse(p[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var mem);
                    map[ids[i]] = new GpuSample(usage, mem * 1024 * 1024, 0);
                }
                Volatile.Write(ref _nvidia, map);
            }
            finally { Volatile.Write(ref _nvidiaBusy, 0); }
        });
    }

    private static void Sample()
    {
        try
        {
            var cpu = CpuTimes();
            var memory = Memory();
            var disk = DiskRates();
            if (++_gpuRefreshTicks >= 10)
            {
                _gpuRefreshTicks = 0;
                RefreshGpus();
            }
            PollNvidia();
            var gpus = new Dictionary<string, GpuSample>();
            var nvidia = Volatile.Read(ref _nvidia);
            foreach (var gpu in _gpus)
            {
                if (nvidia.TryGetValue(gpu.Id, out var n)) { gpus[gpu.Id] = n; continue; }
                var dev = Path.Combine("/sys/class/drm", gpu.Id, "device");
                var usage = Number(Read(Path.Combine(dev, "gpu_busy_percent")));
                var dedicated = Number(Read(Path.Combine(dev, "mem_info_vram_used")));
                var shared = Number(Read(Path.Combine(dev, "mem_info_gtt_used")));
                gpus[gpu.Id] = new GpuSample(Math.Clamp(usage, 0, 100), dedicated, shared);
            }
            var sample = new HardwareSample(cpu, memory.Used, memory.Total, disk.Read, disk.Write,
                gpus.Count > 0 ? gpus.Values.Max(g => g.Usage) : 0,
                gpus.Values.Sum(g => g.Memory)) { Gpus = gpus };
            _history.Add(sample);
            if (_history.Count > Capacity) _history.RemoveAt(0);
            Sampled?.Invoke();
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }
    }
}
