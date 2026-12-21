using System.Collections.ObjectModel;
using NetMonitor.Core;

namespace NetMonitor.App.Infrastructure;

/// <summary>Row for any "name / incoming / outgoing" list (apps or hosts).</summary>
public sealed class UsageRowVm : ObservableObject
{
    private const double MaxBarWidth = 140;

    private string _name = "";
    private long _in;
    private long _out;
    private double _fraction;

    public UsageRowVm(string key, string? path)
    {
        Key = key;
        Path = path;
    }

    public string Key { get; }
    public string? Path { get; }
    public string? Detail { get; set; }

    public string Name { get => _name; set => Set(ref _name, value); }

    public long In
    {
        get => _in;
        set
        {
            if (Set(ref _in, value))
            {
                Raise(nameof(InText));
                Raise(nameof(TotalText));
                RaiseBars();
            }
        }
    }

    public long Out
    {
        get => _out;
        set
        {
            if (Set(ref _out, value))
            {
                Raise(nameof(OutText));
                Raise(nameof(TotalText));
                RaiseBars();
            }
        }
    }

    public double Fraction
    {
        get => _fraction;
        set
        {
            if (Set(ref _fraction, value))
            {
                Raise(nameof(BarWidth));
                RaiseBars();
            }
        }
    }

    public string InText => ByteFormat.Size(_in);
    public string OutText => ByteFormat.Size(_out);
    public string TotalText => ByteFormat.Size(_in + _out);
    public double BarWidth => Math.Max(2, _fraction * MaxBarWidth);

    /// <summary>The bar split into its incoming and outgoing parts.</summary>
    public double InBarWidth => _in + _out == 0 ? 0 : BarWidth * _in / (_in + _out);
    public double OutBarWidth => _in + _out == 0 ? 0 : BarWidth * _out / (_in + _out);

    private void RaiseBars()
    {
        Raise(nameof(InBarWidth));
        Raise(nameof(OutBarWidth));
    }

    /// <summary>Updates <paramref name="target"/> in place to match <paramref name="rows"/> (already ordered), preserving item identity and selection.</summary>
    public static void Sync(ObservableCollection<UsageRowVm> target, IReadOnlyList<UsageRow> rows, Func<UsageRow, string?>? detail = null)
    {
        var existing = target.ToDictionary(r => r.Key);
        var max = rows.Count == 0 ? 1 : Math.Max(1, rows.Max(r => r.In + r.Out));
        var wanted = new HashSet<string>();

        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            wanted.Add(row.Key);
            if (!existing.TryGetValue(row.Key, out var vm))
            {
                vm = new UsageRowVm(row.Key, row.Path);
                target.Insert(Math.Min(i, target.Count), vm);
            }
            vm.Name = row.Name;
            vm.Detail = detail?.Invoke(row);
            vm.In = row.In;
            vm.Out = row.Out;
            vm.Fraction = (row.In + row.Out) / (double)max;
        }

        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!wanted.Contains(target[i].Key))
                target.RemoveAt(i);
        }

        for (var i = 0; i < rows.Count; i++)
        {
            var current = target.IndexOf(existing.GetValueOrDefault(rows[i].Key) ?? target.First(r => r.Key == rows[i].Key));
            if (current != i)
                target.Move(current, i);
        }
    }
}
