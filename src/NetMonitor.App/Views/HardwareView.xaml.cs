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
        Frozen(Color.FromRgb(0xE0, 0x6C, 0x9F)),
        Frozen(Color.FromRgb(0x2A, 0xA8, 0xB8)),
    ];

    private sealed record GpuEntry(RadioButton Button, TextBlock Title, TextBlock Name, TextBlock Value, MetricChart Chart);

    private readonly List<GpuEntry> _gpuItems = [];
    private List<GpuAdapter> _adapters = [];
    private int _selected;
    private string? _selectedGpu;

    public HardwareView()
    {
        InitializeComponent();
        MetricChart[] sparks = [CpuSpark, MemorySpark, DiskSpark, GpuSpark];
        for (var i = 0; i < sparks.Length; i++)
            sparks[i].Stroke = Colors[i];
        _gpuItems.Add(new GpuEntry(GpuItem, GpuTitle, GpuNameText, GpuValue, GpuSpark));
        SyncGpus();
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

    private static Brush GpuColor(int index) => Colors[3 + index % (Colors.Length - 3)];

    private void SyncGpus()
    {
        var current = HardwareMonitor.Gpus;
        if (current.SequenceEqual(_adapters))
            return;
        _adapters = [.. current];
        var count = Math.Max(1, _adapters.Count);
        while (_gpuItems.Count < count)
        {
            var index = _gpuItems.Count;
            var title = new TextBlock { FontWeight = FontWeights.SemiBold, FontSize = 14 };
            var name = new TextBlock { Style = (Style)FindResource("SubText"), TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) };
            var value = new TextBlock { Style = (Style)FindResource("SubText"), Margin = new Thickness(0, 2, 0, 0) };
            var chart = new MetricChart { Height = 36, Stroke = GpuColor(index) };
            var text = new StackPanel();
            text.Children.Add(title);
            text.Children.Add(name);
            text.Children.Add(value);
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
            grid.Children.Add(text);
            Grid.SetColumn(chart, 1);
            grid.Children.Add(chart);
            var button = new RadioButton { Style = (Style)Resources["MetricItem"], Tag = (3 + index).ToString(), Content = grid };
            button.Checked += Metric_Checked;
            MetricList.Children.Add(button);
            _gpuItems.Add(new GpuEntry(button, title, name, value, chart));
        }
        while (_gpuItems.Count > count)
        {
            MetricList.Children.Remove(_gpuItems[^1].Button);
            _gpuItems.RemoveAt(_gpuItems.Count - 1);
        }
        for (var i = 0; i < _gpuItems.Count; i++)
        {
            var item = _gpuItems[i];
            item.Title.Text = _adapters.Count > 1 ? $"GPU {i}" : "GPU";
            item.Name.Text = i < _adapters.Count ? _adapters[i].Name : "Graphics";
            item.Name.ToolTip = item.Name.Text;
        }
        if (_selected >= 3)
        {
            var index = _adapters.FindIndex(a => a.Id == _selectedGpu);
            _selected = 3 + Math.Max(0, index);
            _selectedGpu = _adapters.Count > 0 ? _adapters[_selected - 3].Id : null;
            _gpuItems[_selected - 3].Button.IsChecked = true;
        }
        ShowDetailHeader();
    }

    private List<double> GpuSeries(int index, Func<GpuSample, double> select)
    {
        var history = HardwareMonitor.History;
        if (index >= _adapters.Count)
            return history.Select(_ => 0.0).ToList();
        var id = _adapters[index].Id;
        return history.Select(s => s.Gpus.TryGetValue(id, out var gpu) ? select(gpu) : 0).ToList();
    }

    private void Render()
    {
        SyncGpus();
        var history = HardwareMonitor.History;
        var cpu = history.Select(s => s.Cpu).ToList();
        var memory = history.Select(s => s.MemoryTotal > 0 ? 100 * s.MemoryUsed / s.MemoryTotal : 0).ToList();
        var disk = history.Select(s => s.DiskRead + s.DiskWrite).ToList();
        CpuSpark.SetValues(cpu, 100);
        MemorySpark.SetValues(memory, 100);
        DiskSpark.SetValues(disk, 0);
        for (var i = 0; i < _gpuItems.Count; i++)
        {
            var series = GpuSeries(i, g => g.Usage);
            _gpuItems[i].Chart.SetValues(series, 100);
            if (history.Count > 0)
                _gpuItems[i].Value.Text = $"{series[^1]:0}%";
        }

        var gpuIndex = _selected >= 3 ? _selected - 3 : 0;
        var gpu = GpuSeries(gpuIndex, g => g.Usage);
        var detail = _selected switch { 0 => cpu, 1 => memory, 2 => disk, _ => gpu };
        DetailChart.Stroke = _selected >= 3 ? GpuColor(gpuIndex) : Colors[_selected];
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

        var adapter = gpuIndex < _adapters.Count ? _adapters[gpuIndex] : null;
        var gpuNow = adapter is not null && now.Gpus.TryGetValue(adapter.Id, out var g) ? g : new GpuSample(0, 0, 0);
        StatGpuLabel.Text = _adapters.Count > 1 ? $"GPU {gpuIndex} Usage" : "GPU Usage";
        StatGpuMemoryLabel.Text = _adapters.Count > 1 ? $"GPU {gpuIndex} Memory" : "GPU Memory";
        StatGpu.Text = $"{gpuNow.Usage:0}%";
        StatGpuMemory.Text = ByteFormat.Size(gpuNow.Memory);
        StatGpuMemory.ToolTip = $"Dedicated: {ByteFormat.Size(gpuNow.Memory)}\nShared: {ByteFormat.Size(gpuNow.SharedMemory)}";
        if (_selected >= 3 && adapter is not null)
            DetailSubtitle.Text = $"{adapter.Name}  ·  Dedicated memory {ByteFormat.Size(gpuNow.Memory)}  ·  Shared memory {ByteFormat.Size(gpuNow.SharedMemory)}";

        DetailValue.Text = _selected switch
        {
            0 => $"{now.Cpu:0}%",
            1 => $"{memoryPercent:0}%",
            2 => ByteFormat.Rate(now.DiskRead + now.DiskWrite),
            _ => $"{gpuNow.Usage:0}%",
        };
    }

    private void ShowDetailHeader()
    {
        (DetailTitle.Text, DetailSubtitle.Text) = _selected switch
        {
            0 => ("CPU", HardwareMonitor.CpuName),
            1 => ("Memory", "Physical memory in use"),
            2 => ("Disk", "Read and write activity on all drives"),
            var index when index - 3 < _adapters.Count =>
                (_adapters.Count > 1 ? $"GPU {index - 3}" : "GPU", _adapters[index - 3].Name),
            _ => ("GPU", "Graphics"),
        };
    }

    private void Metric_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag } || !int.TryParse(tag, out var index))
            return;
        _selected = index;
        _selectedGpu = index >= 3 && index - 3 < _adapters.Count ? _adapters[index - 3].Id : null;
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
