using System.Windows;
using System.Windows.Media;
using NetMonitor.App.Infrastructure;

namespace NetMonitor.App.Controls;

/// <summary>Filled line chart of the last <see cref="HardwareMonitor.Capacity"/> samples, newest on the right.</summary>
public sealed class MetricChart : FrameworkElement
{
    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke), typeof(Brush), typeof(MetricChart), new FrameworkPropertyMetadata(Brushes.SteelBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    private IReadOnlyList<double> _values = [];
    private double _max = 100;

    public MetricChart()
    {
        Loaded += (_, _) => ThemeManager.Changed += InvalidateVisual;
        Unloaded += (_, _) => ThemeManager.Changed -= InvalidateVisual;
    }

    public Brush Stroke
    {
        get => (Brush)GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    /// <summary>Draws a grid and time labels; off for the small charts in the list.</summary>
    public bool Detailed { get; set; }

    /// <summary>Sets the values to plot; a max of 0 scales to the largest value.</summary>
    public void SetValues(IReadOnlyList<double> values, double max)
    {
        _values = values;
        _max = max > 0 ? max : Math.Max(1, values.Count == 0 ? 1 : values.Max() * 1.15);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var palette = ChartPalette.Current;
        var bottomPad = Detailed ? 18.0 : 0;
        var plot = new Rect(0, 0, ActualWidth, Math.Max(0, ActualHeight - bottomPad));
        if (plot.Width <= 0 || plot.Height <= 0)
            return;
        dc.DrawRoundedRectangle(palette.GraphBg, null, plot, Detailed ? 6 : 3, Detailed ? 6 : 3);

        if (Detailed)
        {
            for (var i = 1; i < 4; i++)
            {
                var y = Math.Round(plot.Height * i / 4) + 0.5;
                dc.DrawLine(palette.Grid, new Point(0, y), new Point(plot.Width, y));
            }
            var typeface = new Typeface("Segoe UI");
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            void Label(string text, double x, bool right)
            {
                var formatted = new FormattedText(text, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, 11, palette.SubText, dpi);
                dc.DrawText(formatted, new Point(right ? x - formatted.Width : x, plot.Bottom + 3));
            }
            Label("5 minutes ago", 0, right: false);
            Label("now", plot.Width, right: true);
        }

        if (_values.Count < 2)
            return;
        var step = plot.Width / (HardwareMonitor.Capacity - 1);
        var x0 = plot.Width - (_values.Count - 1) * step;
        Point At(int i) => new(x0 + i * step, plot.Bottom - Math.Clamp(_values[i] / _max, 0, 1) * (plot.Height - 2));

        var line = new StreamGeometry();
        using (var g = line.Open())
        {
            g.BeginFigure(At(0), isFilled: false, isClosed: false);
            for (var i = 1; i < _values.Count; i++)
                g.LineTo(At(i), isStroked: true, isSmoothJoin: true);
        }
        line.Freeze();

        var area = new StreamGeometry();
        using (var g = area.Open())
        {
            g.BeginFigure(new Point(x0, plot.Bottom), isFilled: true, isClosed: true);
            for (var i = 0; i < _values.Count; i++)
                g.LineTo(At(i), isStroked: false, isSmoothJoin: false);
            g.LineTo(new Point(plot.Width, plot.Bottom), isStroked: false, isSmoothJoin: false);
        }
        area.Freeze();

        var fill = Stroke.Clone();
        fill.Opacity = 0.25;
        fill.Freeze();
        var pen = new Pen(Stroke, Detailed ? 1.6 : 1.2) { LineJoin = PenLineJoin.Round };
        pen.Freeze();
        dc.PushClip(new RectangleGeometry(plot, Detailed ? 6 : 3, Detailed ? 6 : 3));
        dc.DrawGeometry(fill, null, area);
        dc.DrawGeometry(null, pen, line);
        dc.Pop();
    }
}
