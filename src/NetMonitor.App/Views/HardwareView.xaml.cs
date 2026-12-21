using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NetMonitor.App.Controls;
using NetMonitor.App.Infrastructure;
using NetMonitor.Core;

namespace NetMonitor.App.Views;

/// <summary>Hardware Resources: live CPU, memory, disk and GPU load for the last five minutes.</summary>
public partial class HardwareView : UserControl, IPage
{
    private static readonly Brush[] Colors =
    [
        Frozen(Color.FromRgb(0x5B, 0x93, 0xE8)),
        Frozen(Color.FromRgb(0x9B, 0x6B, 0xE8)),
        Frozen(Color.FromRgb(0x2F, 0xB3, 0x6B)),
        Frozen(Color.FromRgb(0xF2, 0x9D, 0x38)),
    ];

    private int _selected;

    public HardwareView()
    {
        InitializeComponent();
        MetricChart[] sparks = [CpuSpark, MemorySpark, DiskSpark, GpuSpark];
        for (var i = 0; i < sparks.Length; i++)
            sparks[i].Stroke = Colors[i];
        ShowDetailHeader();
    }

    public void Activate()
    {
        HardwareMonitor.Sampled += Render;
        HardwareMonitor.Start();
        Render();
    }

    public void Deactivate()
    {
        HardwareMonitor.Sampled -= Render;
        HardwareMonitor.Stop();
    }

    private void Render()
    {
        var history = HardwareMonitor.History;
        var cpu = history.Select(s => s.Cpu).ToList();
        var memory = history.Select(s => s.MemoryTotal > 0 ? 100 * s.MemoryUsed / s.MemoryTotal : 0).ToList();
        var disk = history.Select(s => s.DiskRead + s.DiskWrite).ToList();
        var gpu = history.Select(s => s.Gpu).ToList();
        CpuSpark.SetValues(cpu, 100);
        MemorySpark.SetValues(memory, 100);
        DiskSpark.SetValues(disk, 0);
        GpuSpark.SetValues(gpu, 100);

        var detail = _selected switch { 1 => memory, 2 => disk, 3 => gpu, _ => cpu };
        DetailChart.Stroke = Colors[_selected];
        DetailChart.SetValues(detail, _selected == 2 ? 0 : 100);

        if (history.Count == 0)
            return;
        var now = history[^1];
        var memoryPercent = memory[^1];
        CpuValue.Text = StatCpu.Text = $"{now.Cpu:0}%";
        MemoryValue.Text = $"{ByteFormat.Size(now.MemoryUsed)} of {ByteFormat.Size(now.MemoryTotal)} ({memoryPercent:0}%)";
        StatMemory.Text = $"{memoryPercent:0}%";
        DiskValue.Text = $"R {ByteFormat.Rate(now.DiskRead)}  W {ByteFormat.Rate(now.DiskWrite)}";
        StatRead.Text = ByteFormat.Rate(now.DiskRead);
        StatWrite.Text = ByteFormat.Rate(now.DiskWrite);
        GpuValue.Text = StatGpu.Text = $"{now.Gpu:0}%";
        StatGpuMemory.Text = ByteFormat.Size(now.GpuMemory);
        DetailValue.Text = _selected switch
        {
            1 => $"{memoryPercent:0}%",
            2 => ByteFormat.Rate(now.DiskRead + now.DiskWrite),
            3 => $"{now.Gpu:0}%",
            _ => $"{now.Cpu:0}%",
        };
    }

    private void ShowDetailHeader()
    {
        (DetailTitle.Text, DetailSubtitle.Text) = _selected switch
        {
            1 => ("Memory", "Physical memory in use"),
            2 => ("Disk", "Read and write activity on all drives"),
            3 => ("GPU", HardwareMonitor.GpuName),
            _ => ("CPU", HardwareMonitor.CpuName),
        };
    }

    private void Metric_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag } || !int.TryParse(tag, out var index))
            return;
        _selected = index;
        if (!IsInitialized || DetailChart is null)
            return;
        ShowDetailHeader();
        Render();
    }

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
