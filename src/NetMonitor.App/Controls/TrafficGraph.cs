using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using NetMonitor.App.Infrastructure;
using NetMonitor.Core;

namespace NetMonitor.App.Controls;

/// <summary>Rate in bytes/second at a unix time (seconds).</summary>
public readonly record struct GraphPoint(double Time, double In, double Out);

/// <summary>An app that started using the network at a unix time (seconds).</summary>
public sealed record GraphMarker(double Time, string Name, string? Path);

/// <summary>
/// GlassWire-style incoming/outgoing chart: smooth monotone curves over gradient fills, app bubbles on the curve.
/// Rendered directly with frozen geometry; redraws only when data, theme or mouse position change.
/// </summary>
public sealed class TrafficGraph : FrameworkElement
{
    private const double MinPointSpacing = 10;
    private const double MarkerRadius = 12, MarkerSpacing = 28;
    private static readonly double[] NiceSteps = [1, 2, 4, 5, 8, 10, 16, 20, 25, 40, 50, 64, 80, 100, 128, 200, 256, 400, 500, 512, 800, 1000, 1024];
    private static readonly Typeface Font = new("Segoe UI");

    private GraphPoint[] _points = [];
    private IReadOnlyList<GraphMarker> _markers = [];
    private readonly List<(Point Center, List<GraphMarker> Markers)> _placedMarkers = new();
    private double _start;
    private double _end = 1;
    private Point? _mouse;

    public TrafficGraph()
    {
        Loaded += (_, _) => ThemeManager.Changed += InvalidateVisual;
        Unloaded += (_, _) => ThemeManager.Changed -= InvalidateVisual;
    }

    /// <summary>Curves only, without axes or app markers (mini viewer).</summary>
    public bool Compact { get; set; }

    private double PadLeft => Compact ? 0 : 70;
    private double PadRight => Compact ? 0 : 14;
    private double PadTop => Compact ? 4 : 18;
    private double PadBottom => Compact ? 0 : 28;

    public void SetData(GraphPoint[] points, double start, double end)
    {
        _points = points;
        _start = start;
        _end = Math.Max(end, start + 1);
        InvalidateVisual();
    }

    public void SetMarkers(IReadOnlyList<GraphMarker> markers)
    {
        _markers = markers;
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        _mouse = e.GetPosition(this);
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        _mouse = null;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var palette = ChartPalette.Current;
        var size = RenderSize;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(size));
        var plot = new Rect(PadLeft, PadTop, Math.Max(0, size.Width - PadLeft - PadRight), Math.Max(0, size.Height - PadTop - PadBottom));
        if (plot.Width < 10 || plot.Height < 10)
            return;

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var points = Downsample(_points, plot.Width);
        var peak = 0.0;
        foreach (var p in points)
            peak = Math.Max(peak, Math.Max(p.In, p.Out));
        var max = NiceCeiling(Math.Max(peak * 1.15, 1024));
        dc.DrawRectangle(palette.GraphBg, null, new Rect(plot.Left, Compact ? 0 : plot.Top, plot.Width, Compact ? size.Height : plot.Height));

        if (!Compact)
        {
            for (var i = 0; i <= 4; i++)
            {
                var y = Math.Round(plot.Bottom - plot.Height * i / 4) + 0.5;
                if (i > 0)
                    dc.DrawLine(palette.Grid, new Point(plot.Left, y), new Point(plot.Right, y));
                var label = Text(ByteFormat.Rate(max * i / 4), 11, palette.SubText, dpi);
                dc.DrawText(label, new Point(plot.Left - 10 - label.Width, y - label.Height / 2));
            }

            var span = _end - _start;
            var timeFormat = span <= 900 ? "HH:mm:ss" : span <= 86400 ? "HH:mm" : "ddd HH:mm";
            for (var i = 0; i <= 5; i++)
            {
                var t = _start + span * i / 5;
                var label = Text(DateTimeOffset.FromUnixTimeSeconds((long)t).ToLocalTime().ToString(timeFormat, CultureInfo.CurrentCulture), 11, palette.SubText, dpi);
                var x = plot.Left + plot.Width * i / 5;
                var lx = Math.Clamp(x - label.Width / 2, plot.Left - 20, plot.Right - label.Width);
                dc.DrawText(label, new Point(lx, plot.Bottom + 8));
            }
        }

        if (points.Length > 1)
        {
            DrawSeries(dc, plot, max, points, incoming: true, palette);
            DrawSeries(dc, plot, max, points, incoming: false, palette);
        }

        if (!Compact)
            DrawMarkers(dc, plot, max, points, dpi, palette);
        else
            _placedMarkers.Clear();

        if (_mouse is { } mouse && plot.Contains(mouse) && points.Length > 0)
        {
            var hovered = _placedMarkers.FindIndex(m => (m.Center - mouse).Length <= MarkerRadius + 2);
            if (hovered >= 0)
                DrawMarkerTooltip(dc, plot, _placedMarkers[hovered].Center, _placedMarkers[hovered].Markers, dpi, palette);
            else
                DrawCursor(dc, plot, max, points, mouse, dpi, palette);
        }
    }

    /// <summary>Averages neighbouring samples so there is at least <see cref="MinPointSpacing"/> px between points.</summary>
    private static GraphPoint[] Downsample(GraphPoint[] points, double width)
    {
        var target = Math.Max(2, (int)(width / MinPointSpacing));
        if (points.Length <= target)
            return points;
        var group = (int)Math.Ceiling(points.Length / (double)target);
        var result = new GraphPoint[(points.Length + group - 1) / group];
        for (var i = 0; i < result.Length; i++)
        {
            var from = i * group;
            var to = Math.Min(points.Length, from + group);
            double sumIn = 0, sumOut = 0;
            for (var j = from; j < to; j++)
            {
                sumIn += points[j].In;
                sumOut += points[j].Out;
            }
            var n = to - from;
            result[i] = new GraphPoint((points[from].Time + points[to - 1].Time) / 2, sumIn / n, sumOut / n);
        }
        return result;
    }

    private void DrawSeries(DrawingContext dc, Rect plot, double max, GraphPoint[] points, bool incoming, ChartPalette palette)
    {
        var screen = new Point[points.Length];
        for (var i = 0; i < points.Length; i++)
            screen[i] = new Point(X(plot, points[i].Time), Y(plot, max, incoming ? points[i].In : points[i].Out));
        var tangents = MonotoneTangents(screen);

        var area = new StreamGeometry();
        var line = new StreamGeometry();
        using (var a = area.Open())
        using (var l = line.Open())
        {
            a.BeginFigure(new Point(screen[0].X, plot.Bottom), isFilled: true, isClosed: true);
            a.LineTo(screen[0], isStroked: false, isSmoothJoin: false);
            l.BeginFigure(screen[0], isFilled: false, isClosed: false);
            for (var i = 0; i < screen.Length - 1; i++)
            {
                var h = (screen[i + 1].X - screen[i].X) / 3;
                var c1 = new Point(screen[i].X + h, Math.Min(plot.Bottom, screen[i].Y + tangents[i] * h));
                var c2 = new Point(screen[i + 1].X - h, Math.Min(plot.Bottom, screen[i + 1].Y - tangents[i + 1] * h));
                a.BezierTo(c1, c2, screen[i + 1], isStroked: false, isSmoothJoin: true);
                l.BezierTo(c1, c2, screen[i + 1], isStroked: true, isSmoothJoin: true);
            }
            a.LineTo(new Point(screen[^1].X, plot.Bottom), isStroked: false, isSmoothJoin: false);
        }
        area.Freeze();
        line.Freeze();

        var color = incoming ? palette.In : palette.Out;
        var fill = new LinearGradientBrush(
            Color.FromArgb(incoming ? (byte)0xD8 : (byte)0xC8, color.R, color.G, color.B),
            Color.FromArgb(0x38, color.R, color.G, color.B),
            new Point(0, 0), new Point(0, 1))
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = new Point(0, plot.Top),
            EndPoint = new Point(0, plot.Bottom),
        };
        fill.Freeze();
        var pen = new Pen(incoming ? palette.InBrush : palette.OutBrush, 2) { LineJoin = PenLineJoin.Round };
        pen.Freeze();
        dc.DrawGeometry(fill, null, area);
        dc.DrawGeometry(null, pen, line);
    }

    /// <summary>Fritsch–Carlson tangents: the curve passes through every point without overshooting peaks or dipping below zero.</summary>
    private static double[] MonotoneTangents(Point[] p)
    {
        var n = p.Length;
        var m = new double[n];
        var d = new double[n - 1];
        for (var i = 0; i < n - 1; i++)
        {
            var dx = p[i + 1].X - p[i].X;
            d[i] = dx <= 0 ? 0 : (p[i + 1].Y - p[i].Y) / dx;
        }
        m[0] = d[0];
        m[n - 1] = d[n - 2];
        for (var i = 1; i < n - 1; i++)
            m[i] = d[i - 1] * d[i] <= 0 ? 0 : (d[i - 1] + d[i]) / 2;
        for (var i = 0; i < n - 1; i++)
        {
            if (d[i] == 0)
            {
                m[i] = m[i + 1] = 0;
                continue;
            }
            var a = m[i] / d[i];
            var b = m[i + 1] / d[i];
            var s = a * a + b * b;
            if (s > 9)
            {
                var t = 3 / Math.Sqrt(s);
                m[i] = t * a * d[i];
                m[i + 1] = t * b * d[i];
            }
        }
        return m;
    }

    private void DrawCursor(DrawingContext dc, Rect plot, double max, GraphPoint[] points, Point mouse, double dpi, ChartPalette palette)
    {
        var time = _start + (mouse.X - plot.Left) / plot.Width * (_end - _start);
        var nearest = points[0];
        foreach (var p in points)
        {
            if (Math.Abs(p.Time - time) < Math.Abs(nearest.Time - time))
                nearest = p;
        }

        var x = Math.Round(X(plot, nearest.Time)) + 0.5;
        dc.DrawLine(palette.Cursor, new Point(x, plot.Top), new Point(x, plot.Bottom));
        dc.DrawEllipse(palette.MarkerFill, new Pen(palette.InBrush, 2), new Point(x, Y(plot, max, nearest.In)), 4, 4);
        dc.DrawEllipse(palette.MarkerFill, new Pen(palette.OutBrush, 2), new Point(x, Y(plot, max, nearest.Out)), 4, 4);

        var when = DateTimeOffset.FromUnixTimeSeconds((long)nearest.Time).ToLocalTime();
        var title = Text(when.ToString(_end - _start > 86400 ? "ddd d MMM, HH:mm" : "HH:mm:ss", CultureInfo.CurrentCulture), 11, palette.SubText, dpi);
        var down = Text("\u2193 " + ByteFormat.Rate(nearest.In), 12, palette.InBrush, dpi);
        var up = Text("\u2191 " + ByteFormat.Rate(nearest.Out), 12, palette.OutBrush, dpi);
        var width = Math.Max(title.Width, Math.Max(down.Width, up.Width)) + 24;
        var height = title.Height + down.Height + up.Height + 18;
        var left = x + 12 + width > plot.Right ? x - 12 - width : x + 12;
        var top = Math.Clamp(mouse.Y - height / 2, plot.Top, plot.Bottom - height);
        dc.DrawRoundedRectangle(palette.Tip, null, new Rect(left, top, width, height), 10, 10);
        dc.DrawText(title, new Point(left + 12, top + 7));
        dc.DrawText(down, new Point(left + 12, top + 9 + title.Height));
        dc.DrawText(up, new Point(left + 12, top + 9 + title.Height + down.Height));
    }

    private void DrawMarkers(DrawingContext dc, Rect plot, double max, GraphPoint[] points, double dpi, ChartPalette palette)
    {
        _placedMarkers.Clear();
        List<GraphMarker>? group = null;
        var groupX = 0.0;
        foreach (var marker in _markers.Where(m => m.Time >= _start && m.Time <= _end).OrderBy(m => m.Time))
        {
            var x = X(plot, marker.Time);
            if (group is not null && x - groupX < MarkerSpacing)
            {
                group.Add(marker);
                continue;
            }
            if (group is not null)
                _placedMarkers.Add((new Point(groupX, 0), group));
            group = [marker];
            groupX = Math.Clamp(x, plot.Left + MarkerRadius, plot.Right - MarkerRadius);
        }
        if (group is not null)
            _placedMarkers.Add((new Point(groupX, 0), group));
        if (_placedMarkers.Count == 0)
            return;

        var markerPen = new Pen(palette.Accent, 2);
        markerPen.Freeze();
        var stemPen = new Pen(palette.Accent, 1) { DashStyle = DashStyles.Dot };
        stemPen.Freeze();
        for (var i = 0; i < _placedMarkers.Count; i++)
        {
            var (center, markers) = _placedMarkers[i];
            var curve = Y(plot, max, ValueAt(points, markers[0].Time));
            center.Y = Math.Clamp(curve - MarkerRadius - 10, plot.Top + MarkerRadius + 2, plot.Bottom - MarkerRadius - 2);
            _placedMarkers[i] = (center, markers);

            if (curve > center.Y + MarkerRadius)
                dc.DrawLine(stemPen, new Point(center.X, center.Y + MarkerRadius), new Point(center.X, curve));
            dc.DrawEllipse(palette.MarkerFill, markerPen, center, MarkerRadius, MarkerRadius);
            if (IconCache.Get(markers[0].Path) is { } icon)
            {
                dc.DrawImage(icon, new Rect(center.X - 8, center.Y - 8, 16, 16));
            }
            else
            {
                var letter = Text(markers[0].Name.Length > 0 ? markers[0].Name[..1].ToUpperInvariant() : "?", 11, palette.Text, dpi);
                dc.DrawText(letter, new Point(center.X - letter.Width / 2, center.Y - letter.Height / 2));
            }

            if (markers.Count > 1)
            {
                var count = Text($"+{markers.Count - 1}", 9, Brushes.White, dpi);
                var badge = new Rect(center.X + 5, center.Y - MarkerRadius - 5, Math.Max(14, count.Width + 6), 13);
                dc.DrawRoundedRectangle(palette.Accent, null, badge, 6.5, 6.5);
                dc.DrawText(count, new Point(badge.Left + (badge.Width - count.Width) / 2, badge.Top + (badge.Height - count.Height) / 2));
            }
        }
    }

    private void DrawMarkerTooltip(DrawingContext dc, Rect plot, Point center, List<GraphMarker> markers, double dpi, ChartPalette palette)
    {
        const int maxRows = 8;
        const double pad = 12, row = 20, iconSize = 16;
        var timeFormat = _end - _start > 86400 ? "ddd HH:mm" : _end - _start > 900 ? "HH:mm" : "HH:mm:ss";
        var title = Text(markers.Count == 1 ? "Started using the network" : $"{markers.Count} apps started using the network", 11, palette.SubText, dpi);
        var rows = markers.Take(maxRows).Select(m => (Marker: m,
            Name: Text(m.Name, 12, palette.Text, dpi),
            When: Text(DateTimeOffset.FromUnixTimeSeconds((long)m.Time).ToLocalTime().ToString(timeFormat, CultureInfo.CurrentCulture), 11, palette.SubText, dpi))).ToList();
        var more = markers.Count > maxRows ? Text($"+{markers.Count - maxRows} more", 11, palette.SubText, dpi) : null;

        var width = title.Width;
        foreach (var r in rows)
            width = Math.Max(width, iconSize + 8 + Math.Min(r.Name.Width, 240) + 16 + r.When.Width);
        width += pad * 2;
        var height = pad + title.Height + 6 + rows.Count * row + (more?.Height ?? 0) + pad - 4;
        var left = center.X + MarkerRadius + 8 + width > plot.Right ? center.X - MarkerRadius - 8 - width : center.X + MarkerRadius + 8;
        var top = Math.Clamp(center.Y - 10, plot.Top, Math.Max(plot.Top, plot.Bottom - height));
        dc.DrawRoundedRectangle(palette.Tip, null, new Rect(left, top, width, height), 10, 10);

        var y = top + pad;
        dc.DrawText(title, new Point(left + pad, y));
        y += title.Height + 6;
        foreach (var (marker, name, when) in rows)
        {
            if (IconCache.Get(marker.Path) is { } icon)
                dc.DrawImage(icon, new Rect(left + pad, y + 1, iconSize, iconSize));
            name.MaxTextWidth = Math.Max(10, width - pad * 2 - iconSize - 8 - when.Width - 16);
            name.MaxLineCount = 1;
            name.Trimming = TextTrimming.CharacterEllipsis;
            dc.DrawText(name, new Point(left + pad + iconSize + 8, y));
            dc.DrawText(when, new Point(left + width - pad - when.Width, y + 1));
            y += row;
        }
        if (more is not null)
            dc.DrawText(more, new Point(left + pad, y));
    }

    private static double ValueAt(GraphPoint[] points, double time)
    {
        if (points.Length == 0)
            return 0;
        var lo = 0;
        var hi = points.Length - 1;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (points[mid].Time < time)
                lo = mid + 1;
            else
                hi = mid;
        }
        var value = Math.Max(points[lo].In, points[lo].Out);
        if (lo > 0)
            value = Math.Max(value, Math.Max(points[lo - 1].In, points[lo - 1].Out));
        return value;
    }

    private double X(Rect plot, double time) => plot.Left + (time - _start) / (_end - _start) * plot.Width;

    private static double Y(Rect plot, double max, double value) => plot.Bottom - Math.Min(value, max) / max * plot.Height;

    private static double NiceCeiling(double value)
    {
        var unit = 1.0;
        while (value / unit >= 1024)
            unit *= 1024;
        var scaled = value / unit;
        foreach (var step in NiceSteps)
        {
            if (step >= scaled)
                return step * unit;
        }
        return 1024 * unit;
    }

    private static FormattedText Text(string text, double size, Brush brush, double dpi) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Font, size, brush, dpi);
}
