using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using NetMonitor.App.Infrastructure;
using NetMonitor.Core;

namespace NetMonitor.App.Controls;

public sealed record MapApp(string Name, string? Path, long Bytes);

public sealed record CountryBubble(CountryInfo Country, long In, long Out, IReadOnlyList<MapApp> Apps)
{
    public long Total => In + Out;
}

/// <summary>
/// Equirectangular world map with one bubble per country (area ~ traffic, colour ~ download/upload mix).
/// The land geometry is built once in normalised coordinates and reused for every render.
/// </summary>
public sealed class WorldMap : FrameworkElement
{
    private const double AspectRatio = 360.0 / (WorldData.MaxLat - WorldData.MinLat);
    private const int TooltipApps = 6;

    private static readonly Typeface Font = new("Segoe UI");
    private static readonly Typeface BoldFont = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static Geometry? s_land;

    private IReadOnlyList<CountryBubble> _bubbles = [];
    private readonly List<(CountryBubble Bubble, Point Center, double Radius)> _placed = new();
    private Point? _mouse;
    private string? _selected;

    private const double MaxZoom = 12;
    private double _zoom = 1;
    private Point _center = new(0.5, 0.5);
    private Point? _dragStart;
    private Point _dragCenter;
    private bool _dragged;

    public event Action<string?>? CountryClicked;

    public WorldMap()
    {
        ClipToBounds = true;
        Loaded += (_, _) =>
        {
            ThemeManager.Changed += InvalidateVisual;
            HomeLocation.Changed += InvalidateVisual;
        };
        Unloaded += (_, _) =>
        {
            ThemeManager.Changed -= InvalidateVisual;
            HomeLocation.Changed -= InvalidateVisual;
        };
    }

    public string? SelectedCountry
    {
        get => _selected;
        set
        {
            _selected = value;
            InvalidateVisual();
        }
    }

    public void SetData(IReadOnlyList<CountryBubble> bubbles)
    {
        _bubbles = bubbles;
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        _mouse = e.GetPosition(this);
        if (_dragStart is { } start && IsMouseCaptured)
        {
            var delta = _mouse.Value - start;
            if (!_dragged && delta.Length > 4)
            {
                _dragged = true;
                Cursor = Cursors.SizeAll;
            }
            if (_dragged)
            {
                var view = ViewRect(RenderSize);
                _center = new Point(_dragCenter.X - delta.X / view.Width, _dragCenter.Y - delta.Y / view.Height);
                ClampCenter();
            }
        }
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        _mouse = null;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            _zoom = 1;
            _center = new Point(0.5, 0.5);
            _dragStart = null;
            InvalidateVisual();
            return;
        }
        _dragStart = e.GetPosition(this);
        _dragCenter = _center;
        _dragged = false;
        CaptureMouse();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        var wasDrag = _dragged;
        _dragStart = null;
        _dragged = false;
        Cursor = null;
        ReleaseMouseCapture();
        if (wasDrag)
            return;
        var hit = HitTest(e.GetPosition(this));
        CountryClicked?.Invoke(hit?.Bubble.Country.Code);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        e.Handled = true;
        var size = RenderSize;
        var zoom = Math.Clamp(_zoom * Math.Pow(1.2, e.Delta / 120.0), 1, MaxZoom);
        if (zoom == _zoom)
            return;
        // Keep the point under the cursor fixed while zooming.
        var mouse = e.GetPosition(this);
        var view = ViewRect(size);
        var anchor = new Point((mouse.X - view.Left) / view.Width, (mouse.Y - view.Top) / view.Height);
        _zoom = zoom;
        var zoomed = BaseRect(size);
        var width = zoomed.Width * zoom;
        var height = zoomed.Height * zoom;
        _center = new Point((size.Width / 2 - (mouse.X - anchor.X * width)) / width,
                            (size.Height / 2 - (mouse.Y - anchor.Y * height)) / height);
        ClampCenter();
        InvalidateVisual();
    }

    /// <summary>Stops panning past the map edges; a dimension that fits on screen stays centred.</summary>
    private void ClampCenter()
    {
        var view = ViewRect(RenderSize);
        var halfX = RenderSize.Width / 2 / view.Width;
        var halfY = RenderSize.Height / 2 / view.Height;
        _center = new Point(halfX >= 0.5 ? 0.5 : Math.Clamp(_center.X, halfX, 1 - halfX),
                            halfY >= 0.5 ? 0.5 : Math.Clamp(_center.Y, halfY, 1 - halfY));
    }

    protected override void OnRender(DrawingContext dc)
    {
        var size = RenderSize;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(size));
        if (size.Width < 50 || size.Height < 50)
            return;

        var palette = ChartPalette.Current;
        ClampCenter();
        var map = ViewRect(size);
        var transform = new MatrixTransform(map.Width, 0, 0, map.Height, map.Left, map.Top);
        transform.Freeze();
        dc.PushTransform(transform);
        var border = new Pen(palette.MapBorder, 0.8 / map.Width);
        border.Freeze();
        dc.DrawGeometry(palette.MapLand, border, Land);
        dc.Pop();
        var selectedPen = new Pen(palette.Text, 2);
        selectedPen.Freeze();

        _placed.Clear();
        var max = Math.Max(1, _bubbles.Count == 0 ? 1 : _bubbles.Max(b => b.Total));
        var maxRadius = Math.Clamp(BaseRect(size).Width / 28, 14, 34);
        foreach (var bubble in _bubbles.OrderByDescending(b => b.Total))
        {
            var center = Project(map, bubble.Country.Lat, bubble.Country.Lon);
            var radius = 4 + (maxRadius - 4) * Math.Sqrt(bubble.Total / (double)max);
            _placed.Add((bubble, center, radius));
        }

        var hovered = _mouse is { } m ? HitTest(m) : null;
        var place = HomeLocation.Current;
        var home = place is not null ? Project(map, place.Lat, place.Lon) : (Point?)null;
        if (home is { } from)
        {
            var focus = hovered?.Bubble.Country.Code ?? _selected;
            // Thin, faint lines first so the busiest and focused connections end up on top.
            foreach (var (bubble, center, _) in _placed.AsEnumerable().Reverse())
            {
                if (bubble.Country.Code.Equals(place!.CountryCode, StringComparison.OrdinalIgnoreCase))
                    continue;
                var focused = focus is not null && bubble.Country.Code.Equals(focus, StringComparison.OrdinalIgnoreCase);
                DrawArc(dc, from, center, BubbleColor(bubble, palette), Math.Sqrt(bubble.Total / (double)max), focus is null ? null : focused);
            }
        }

        foreach (var (bubble, center, radius) in _placed)
        {
            var color = BubbleColor(bubble, palette);
            var fill = new SolidColorBrush(Color.FromArgb(0x80, color.R, color.G, color.B));
            fill.Freeze();
            var stroke = new Pen(new SolidColorBrush(color), 1.5);
            stroke.Freeze();
            dc.DrawEllipse(fill, stroke, center, radius, radius);
            if (bubble.Country.Code.Equals(_selected, StringComparison.OrdinalIgnoreCase))
                dc.DrawEllipse(null, selectedPen, center, radius + 3, radius + 3);
        }

        if (home is { } you)
            DrawHome(dc, you, place!, palette);

        var hint = Text(_zoom > 1 ? $"{_zoom:0.#}\u00D7  \u00B7  drag to move  \u00B7  double-click to reset" : "Scroll to zoom",
            11, palette.SubText, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(hint, new Point(10, size.Height - hint.Height - 8));

        if (hovered is { } hit && !_dragged)
            DrawTooltip(dc, hit.Bubble, hit.Center, hit.Radius, size, palette);
    }

    private static Color BubbleColor(CountryBubble bubble, ChartPalette palette) =>
        Mix(palette.In, palette.Out, bubble.Total == 0 ? 0 : bubble.Out / (double)bubble.Total);

    /// <summary>Curved line bowing towards the top of the map; <paramref name="focused"/> is null when nothing is focused.</summary>
    private static void DrawArc(DrawingContext dc, Point from, Point to, Color color, double share, bool? focused)
    {
        var delta = to - from;
        var length = delta.Length;
        if (length < 4)
            return;
        var normal = new Vector(-delta.Y, delta.X) / length;
        if (normal.Y > 0)
            normal = -normal;
        var control = from + delta / 2 + normal * length * 0.28;

        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(from, isFilled: false, isClosed: false);
            ctx.QuadraticBezierTo(control, to, isStroked: true, isSmoothJoin: false);
        }
        geometry.Freeze();

        byte alpha = focused switch { true => 0xF0, false => 0x30, null => 0xA0 };
        var thickness = (1.5 + 2.5 * share) * (focused == true ? 1.6 : 1);
        var pen = new Pen(new SolidColorBrush(Color.FromArgb(alpha, color.R, color.G, color.B)), thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
        };
        pen.Freeze();
        dc.DrawGeometry(null, pen, geometry);
    }

    private void DrawHome(DrawingContext dc, Point at, HomePlace place, ChartPalette palette)
    {
        var accent = palette.Accent is SolidColorBrush solid ? solid.Color : Colors.DodgerBlue;
        dc.DrawEllipse(Frozen(new SolidColorBrush(Color.FromArgb(0x26, accent.R, accent.G, accent.B))), null, at, 16, 16);
        dc.DrawEllipse(null, Frozen(new Pen(Frozen(new SolidColorBrush(Color.FromArgb(0x50, accent.R, accent.G, accent.B))), 1)), at, 11, 11);
        dc.DrawEllipse(palette.Accent, Frozen(new Pen(Brushes.White, 2)), at, 6, 6);
        var label = Text(place.City is { } city ? $"You \u00B7 {city} (approx.)" : "You (approx.)", 12, palette.Accent,
            VisualTreeHelper.GetDpi(this).PixelsPerDip, BoldFont);
        var ownBubble = _placed.FirstOrDefault(p => p.Bubble.Country.Code == place.CountryCode).Radius;
        var left = at.X + Math.Max(12, ownBubble + 6);
        dc.DrawRoundedRectangle(palette.Tip, null, new Rect(left - 6, at.Y - label.Height / 2 - 3, label.Width + 12, label.Height + 6), 8, 8);
        dc.DrawText(label, new Point(left, at.Y - label.Height / 2));
    }

    private (CountryBubble Bubble, Point Center, double Radius)? HitTest(Point point)
    {
        // Smallest bubble first so small countries inside large bubbles stay reachable.
        foreach (var placed in _placed.OrderBy(p => p.Radius))
        {
            if ((placed.Center - point).Length <= placed.Radius + 3)
                return placed;
        }
        return null;
    }

    private void DrawTooltip(DrawingContext dc, CountryBubble bubble, Point center, double radius, Size size, ChartPalette palette)
    {
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var title = Text(bubble.Country.Name, 13, palette.Text, dpi, BoldFont);
        var totals = Text($"\u2193 {ByteFormat.Size(bubble.In)}    \u2191 {ByteFormat.Size(bubble.Out)}", 12, palette.Text, dpi);
        var apps = bubble.Apps.Take(TooltipApps)
            .Select(a => (App: a, Name: Text(a.Name, 12, palette.Text, dpi), Size: Text(ByteFormat.Size(a.Bytes), 11, palette.SubText, dpi)))
            .ToList();
        var more = bubble.Apps.Count > TooltipApps ? Text($"+{bubble.Apps.Count - TooltipApps} more apps", 11, palette.SubText, dpi) : null;

        const double pad = 12, row = 22, iconSize = 16;
        var width = Math.Max(title.Width, totals.Width);
        foreach (var a in apps)
            width = Math.Max(width, iconSize + 8 + a.Name.Width + 16 + a.Size.Width);
        width = Math.Min(width, 360) + pad * 2;
        var height = pad + title.Height + 4 + totals.Height + 8 + apps.Count * row + (more?.Height ?? 0) + pad;

        var left = center.X + radius + 10;
        if (left + width > size.Width)
            left = center.X - radius - 10 - width;
        var top = Math.Clamp(center.Y - height / 2, 4, Math.Max(4, size.Height - height - 4));
        dc.DrawRoundedRectangle(palette.Tip, null, new Rect(left, top, width, height), 10, 10);

        var y = top + pad;
        dc.DrawText(title, new Point(left + pad, y));
        y += title.Height + 4;
        dc.DrawText(totals, new Point(left + pad, y));
        y += totals.Height + 8;
        foreach (var (app, name, bytes) in apps)
        {
            if (IconCache.Get(app.Path) is { } icon)
                dc.DrawImage(icon, new Rect(left + pad, y + 2, iconSize, iconSize));
            name.MaxTextWidth = Math.Max(10, width - pad * 2 - iconSize - 8 - bytes.Width - 16);
            name.Trimming = TextTrimming.CharacterEllipsis;
            name.MaxLineCount = 1;
            dc.DrawText(name, new Point(left + pad + iconSize + 8, y + 1));
            dc.DrawText(bytes, new Point(left + width - pad - bytes.Width, y + 2));
            y += row;
        }
        if (more is not null)
            dc.DrawText(more, new Point(left + pad, y));
    }

    /// <summary>The whole map fitted into the control.</summary>
    private static Rect BaseRect(Size size)
    {
        var width = Math.Min(size.Width, size.Height * AspectRatio);
        var height = width / AspectRatio;
        return new Rect((size.Width - width) / 2, (size.Height - height) / 2, width, height);
    }

    /// <summary>The map after zoom and pan; <see cref="_center"/> is the map point (0..1) shown in the middle.</summary>
    private Rect ViewRect(Size size)
    {
        var fitted = BaseRect(size);
        var width = fitted.Width * _zoom;
        var height = fitted.Height * _zoom;
        return new Rect(size.Width / 2 - _center.X * width, size.Height / 2 - _center.Y * height, width, height);
    }

    private static Point Project(Rect map, double lat, double lon) =>
        new(map.Left + (lon + 180) / 360 * map.Width,
            map.Top + (WorldData.MaxLat - Math.Clamp(lat, WorldData.MinLat, WorldData.MaxLat)) / (WorldData.MaxLat - WorldData.MinLat) * map.Height);

    /// <summary>Land polygons in a unit square (x: longitude, y: latitude top-down).</summary>
    private static Geometry Land
    {
        get
        {
            if (s_land is not null)
                return s_land;
            var geometry = new StreamGeometry { FillRule = FillRule.Nonzero };
            using (var ctx = geometry.Open())
            {
                foreach (var ring in WorldData.Rings)
                {
                    ctx.BeginFigure(Unit(ring[0]), isFilled: true, isClosed: true);
                    for (var i = 1; i < ring.Length; i++)
                        ctx.LineTo(Unit(ring[i]), isStroked: true, isSmoothJoin: false);
                }
            }
            geometry.Freeze();
            return s_land = geometry;
        }
    }

    private static Point Unit(Point lonLat) =>
        new((lonLat.X + 180) / 360,
            (WorldData.MaxLat - Math.Clamp(lonLat.Y, WorldData.MinLat, WorldData.MaxLat)) / (WorldData.MaxLat - WorldData.MinLat));

    private static Color Mix(Color a, Color b, double t) => Color.FromRgb(
        (byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));

    private static FormattedText Text(string text, double size, Brush brush, double dpi, Typeface? typeface = null) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface ?? Font, size, brush, dpi);

    private static T Frozen<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
