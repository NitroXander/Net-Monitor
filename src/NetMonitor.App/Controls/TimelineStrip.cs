using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using NetMonitor.App.Infrastructure;

namespace NetMonitor.App.Controls;

/// <summary>
/// Overview of a long period with a highlighted window that can be dragged (or clicked) to look back in time.
/// Draws incoming and outgoing traffic as overlapping areas and a round knob under the window.
/// </summary>
public sealed class TimelineStrip : FrameworkElement
{
    private const double GraphHeight = 30, KnobRadius = 8, LabelHeight = 16;
    private static readonly Typeface Font = new("Segoe UI");

    private GraphPoint[] _points = [];
    private double _start, _end = 1, _windowStart, _windowEnd = 1;
    private const double EdgeGrab = 6;
    private enum Drag { None, Move, Left, Right }
    private Drag _drag;
    private double _grabOffset;

    /// <summary>Raised while dragging with the requested window end time; the owner clamps and calls <see cref="SetWindow"/>.</summary>
    public event Action<double>? WindowMoved;
    /// <summary>Raised while an edge of the window is dragged, with the requested start and end; the owner clamps and calls <see cref="SetWindow"/>.</summary>
    public event Action<double, double>? WindowResized;
    /// <summary>Raised on double-click: go back to the window of the selected range.</summary>
    public event Action? WindowReset;
    /// <summary>Raised when a drag ends.</summary>
    public event Action? WindowReleased;

    public TimelineStrip()
    {
        Height = GraphHeight + KnobRadius * 2 + LabelHeight + 4;
        Cursor = Cursors.Hand;
        Loaded += (_, _) => ThemeManager.Changed += InvalidateVisual;
        Unloaded += (_, _) => ThemeManager.Changed -= InvalidateVisual;
    }

    public void SetData(GraphPoint[] points, double start, double end)
    {
        _points = points;
        _start = start;
        _end = Math.Max(end, start + 1);
        InvalidateVisual();
    }

    public void SetWindow(double start, double end)
    {
        _windowStart = start;
        _windowEnd = end;
        InvalidateVisual();
    }

    private double X(double time) => (time - _start) / (_end - _start) * ActualWidth;

    private double Time(double x) => _start + x / Math.Max(1, ActualWidth) * (_end - _start);

    /// <summary>Which edge of the window (if any) is under the pointer; only in the graph band, so the knob below still moves it.</summary>
    private Drag EdgeAt(Point p)
    {
        if (p.Y > GraphHeight + 2)
            return Drag.None;
        var left = X(_windowStart);
        var right = X(_windowEnd);
        // A narrow window keeps a grabbable middle by splitting the edge zones.
        var grab = Math.Min(EdgeGrab, Math.Max(2, (right - left) / 3));
        if (Math.Abs(p.X - left) <= grab)
            return Drag.Left;
        if (Math.Abs(p.X - right) <= grab)
            return Drag.Right;
        return Drag.None;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            WindowReset?.Invoke();
            e.Handled = true;
            return;
        }
        var position = e.GetPosition(this);
        var x = position.X;
        var left = X(_windowStart);
        var right = X(_windowEnd);
        _drag = EdgeAt(position);
        CaptureMouse();
        e.Handled = true;
        if (_drag != Drag.None)
            return;
        // Grabbing inside the window keeps the pointer where it is; clicking elsewhere centres the window there.
        _grabOffset = x >= left - 4 && x <= right + 4 ? right - x : (right - left) / 2;
        _drag = Drag.Move;
        WindowMoved?.Invoke(Time(x + _grabOffset));
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var position = e.GetPosition(this);
        switch (_drag)
        {
            case Drag.Move:
                WindowMoved?.Invoke(Time(position.X + _grabOffset));
                break;
            case Drag.Left:
                WindowResized?.Invoke(Math.Min(Time(position.X), _windowEnd), _windowEnd);
                break;
            case Drag.Right:
                WindowResized?.Invoke(_windowStart, Math.Max(Time(position.X), _windowStart));
                break;
            default:
                Cursor = EdgeAt(position) != Drag.None ? Cursors.SizeWE : Cursors.Hand;
                break;
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_drag == Drag.None)
            return;
        _drag = Drag.None;
        ReleaseMouseCapture();
        WindowReleased?.Invoke();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var palette = ChartPalette.Current;
        var width = ActualWidth;
        if (width < 20)
            return;
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var graph = new Rect(0, 0, width, GraphHeight);
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        dc.DrawRoundedRectangle(palette.GraphBg, null, graph, 4, 4);

        var peak = 1.0;
        foreach (var p in _points)
            peak = Math.Max(peak, Math.Max(p.In, p.Out));
        DrawArea(dc, graph, peak, incoming: true, palette.InBrush);
        DrawArea(dc, graph, peak, incoming: false, palette.OutBrush);

        var left = Math.Clamp(X(_windowStart), 0, width);
        var right = Math.Clamp(X(_windowEnd), 0, width);
        var shade = new SolidColorBrush(Color.FromArgb(0x55, 0x80, 0x80, 0x80));
        shade.Freeze();
        dc.DrawRectangle(shade, null, new Rect(0, 0, left, GraphHeight));
        dc.DrawRectangle(shade, null, new Rect(right, 0, Math.Max(0, width - right), GraphHeight));
        var edge = new Pen(palette.Accent, 1.5);
        edge.Freeze();
        dc.DrawRectangle(null, edge, new Rect(left, 0.75, Math.Max(2, right - left), GraphHeight - 1.5));
        // Grips on both edges show that the window can be stretched.
        foreach (var gripX in new[] { left, right })
            dc.DrawRoundedRectangle(palette.Accent, null, new Rect(Math.Clamp(gripX, 2, width - 2) - 2, GraphHeight / 2 - 7, 4, 14), 2, 2);

        var trackY = GraphHeight + KnobRadius + 2;
        var track = new Pen(palette.Grid.Brush, 3) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        track.Freeze();
        dc.DrawLine(track, new Point(KnobRadius, trackY), new Point(width - KnobRadius, trackY));
        var knobX = Math.Clamp((left + right) / 2, KnobRadius, width - KnobRadius);
        dc.DrawEllipse(palette.MarkerFill, new Pen(palette.Accent, 2), new Point(knobX, trackY), KnobRadius - 1, KnobRadius - 1);

        var span = _end - _start;
        var format = span <= 2 * 86400 ? "HH:mm" : span <= 60 * 86400 ? "d MMM" : "MMM yyyy";
        var labelY = GraphHeight + KnobRadius * 2 + 4;
        for (var i = 0; i <= 4; i++)
        {
            var t = _start + span * i / 4;
            var label = new FormattedText(DateTimeOffset.FromUnixTimeSeconds((long)t).ToLocalTime().ToString(format, CultureInfo.CurrentCulture),
                CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Font, 10.5, palette.SubText, dpi);
            var x = Math.Clamp(width * i / 4 - label.Width / 2, 0, width - label.Width);
            dc.DrawText(label, new Point(x, labelY));
        }
    }

    private void DrawArea(DrawingContext dc, Rect graph, double peak, bool incoming, Brush brush)
    {
        if (_points.Length < 2)
            return;
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(new Point(X(_points[0].Time), graph.Bottom), isFilled: true, isClosed: true);
            foreach (var p in _points)
                g.LineTo(new Point(X(p.Time), graph.Bottom - (incoming ? p.In : p.Out) / peak * (graph.Height - 2)), isStroked: false, isSmoothJoin: true);
            g.LineTo(new Point(X(_points[^1].Time), graph.Bottom), isStroked: false, isSmoothJoin: false);
        }
        geometry.Freeze();
        dc.PushOpacity(incoming ? 0.85 : 0.7);
        dc.DrawGeometry(brush, null, geometry);
        dc.Pop();
    }
}

/// <summary>Half-ring split into incoming (left) and outgoing (right) shares of the total.</summary>
public sealed class TrafficGauge : FrameworkElement
{
    private double _in, _out;

    public TrafficGauge()
    {
        Width = 112;
        Height = 60;
        Loaded += (_, _) => ThemeManager.Changed += InvalidateVisual;
        Unloaded += (_, _) => ThemeManager.Changed -= InvalidateVisual;
    }

    public void SetValues(double bytesIn, double bytesOut)
    {
        _in = bytesIn;
        _out = bytesOut;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var palette = ChartPalette.Current;
        const double thickness = 8;
        var radius = Math.Min(ActualWidth / 2, ActualHeight) - thickness / 2 - 1;
        var center = new Point(ActualWidth / 2, ActualHeight - 2);
        var total = _in + _out;
        var split = total <= 0 ? 0.5 : _in / total;

        Arc(dc, center, radius, 0, 1, palette.Grid.Brush, thickness);
        if (total > 0)
        {
            Arc(dc, center, radius, 0, split, palette.InBrush, thickness);
            Arc(dc, center, radius, split, 1, palette.OutBrush, thickness);
        }
    }

    /// <summary>Draws the part of the half-ring between two fractions (0 = left end, 1 = right end).</summary>
    private static void Arc(DrawingContext dc, Point center, double radius, double from, double to, Brush brush, double thickness)
    {
        if (to - from < 0.002)
            return;
        Point At(double f)
        {
            var angle = Math.PI * (1 - f);
            return new Point(center.X + radius * Math.Cos(angle), center.Y - radius * Math.Sin(angle));
        }
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(At(from), isFilled: false, isClosed: false);
            g.ArcTo(At(to), new Size(radius, radius), 0, isLargeArc: false, SweepDirection.Clockwise, isStroked: true, isSmoothJoin: false);
        }
        geometry.Freeze();
        var pen = new Pen(brush, thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        pen.Freeze();
        dc.DrawGeometry(null, pen, geometry);
    }
}
