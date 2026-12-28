using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using AM = Avalonia.Media;

namespace System.Windows.Media;

public struct Color
{
    public byte A { get; set; }
    public byte R { get; set; }
    public byte G { get; set; }
    public byte B { get; set; }
    public static Color FromArgb(byte a, byte r, byte g, byte b) => new() { A = a, R = r, G = g, B = b };
    public static Color FromRgb(byte r, byte g, byte b) => FromArgb(255, r, g, b);
    public static Color FromScRgb(float a, float r, float g, float b) => FromArgb((byte)(a * 255), (byte)(r * 255), (byte)(g * 255), (byte)(b * 255));
    internal Avalonia.Media.Color Av => Avalonia.Media.Color.FromArgb(A, R, G, B);
    public override string ToString() => $"#{A:X2}{R:X2}{G:X2}{B:X2}";
}

public static class ColorConverter
{
    public static object ConvertFromString(string s)
    {
        s = s.Trim();
        if (s.Equals("Transparent", StringComparison.OrdinalIgnoreCase)) return Color.FromArgb(0, 255, 255, 255);
        var c = Avalonia.Media.Color.Parse(s);
        return Color.FromArgb(c.A, c.R, c.G, c.B);
    }
    public static Color Parse(string s) => (Color)ConvertFromString(s);
}

public enum BrushMappingMode { RelativeToBoundingBox, Absolute }

public abstract class Brush : Freezable
{
    public double Opacity { get; set; } = 1;
    public abstract Brush CloneBrush();
    public new Brush Clone() => CloneBrush();
    internal abstract AM.IBrush ToAvalonia();
}

public sealed class SolidColorBrush : Brush
{
    private Color _color;
    private AM.SolidColorBrush? _cache;
    public SolidColorBrush() { }
    public SolidColorBrush(Color color) { _color = color; }
    public Color Color { get => _color; set { _color = value; _cache = null; } }
    public override Brush CloneBrush() => new SolidColorBrush(_color) { Opacity = Opacity };
    internal override AM.IBrush ToAvalonia()
    {
        if (_cache == null || _cache.Opacity != Opacity || _cache.Color != _color.Av)
            _cache = new AM.SolidColorBrush(_color.Av, Opacity);
        return _cache;
    }
}

public sealed class GradientStop
{
    public Color Color { get; set; }
    public double Offset { get; set; }
    public GradientStop() { }
    public GradientStop(Color color, double offset) { Color = color; Offset = offset; }
}

public sealed class GradientStopCollection : List<GradientStop>
{
    public GradientStopCollection() { }
    public GradientStopCollection(IEnumerable<GradientStop> items) : base(items) { }
}

public abstract class GradientBrush : Brush
{
    public GradientStopCollection GradientStops { get; set; } = new();
    public BrushMappingMode MappingMode { get; set; }
}

public sealed class LinearGradientBrush : GradientBrush
{
    public Point StartPoint { get; set; }
    public Point EndPoint { get; set; } = new(1, 1);
    public LinearGradientBrush() { }
    public LinearGradientBrush(Color start, Color end, Point startPoint, Point endPoint)
    {
        GradientStops.Add(new GradientStop(start, 0));
        GradientStops.Add(new GradientStop(end, 1));
        StartPoint = startPoint; EndPoint = endPoint;
    }
    public LinearGradientBrush(Color start, Color end, double angle) : this(start, end, new Point(0, 0), new Point(1, 0)) { }
    public override Brush CloneBrush() => new LinearGradientBrush
    {
        GradientStops = new GradientStopCollection(GradientStops.Select(s => new GradientStop(s.Color, s.Offset))),
        StartPoint = StartPoint, EndPoint = EndPoint, MappingMode = MappingMode, Opacity = Opacity
    };
    internal override AM.IBrush ToAvalonia()
    {
        var unit = MappingMode == BrushMappingMode.Absolute ? Avalonia.RelativeUnit.Absolute : Avalonia.RelativeUnit.Relative;
        var b = new AM.LinearGradientBrush
        {
            StartPoint = new Avalonia.RelativePoint(StartPoint.X, StartPoint.Y, unit),
            EndPoint = new Avalonia.RelativePoint(EndPoint.X, EndPoint.Y, unit),
            Opacity = Opacity
        };
        foreach (var s in GradientStops) b.GradientStops.Add(new AM.GradientStop(s.Color.Av, s.Offset));
        return b;
    }
}

public static class Colors
{
    public static Color Transparent => Color.FromArgb(0, 255, 255, 255);
    public static Color White => Color.FromRgb(255, 255, 255);
    public static Color Black => Color.FromRgb(0, 0, 0);
    public static Color Gray => Color.FromRgb(128, 128, 128);
    public static Color Red => Color.FromRgb(255, 0, 0);
    public static Color Green => Color.FromRgb(0, 128, 0);
    public static Color Blue => Color.FromRgb(0, 0, 255);
    public static Color Orange => Color.FromRgb(255, 165, 0);
    public static Color Yellow => Color.FromRgb(255, 255, 0);
    public static Color DodgerBlue => Color.FromRgb(30, 144, 255);
    public static Color SteelBlue => Color.FromRgb(70, 130, 180);
    public static Color LightGray => Color.FromRgb(211, 211, 211);
    public static Color DarkGray => Color.FromRgb(169, 169, 169);
}

public static class Brushes
{
    private static readonly Dictionary<string, SolidColorBrush> Cache = new(StringComparer.OrdinalIgnoreCase);
    internal static SolidColorBrush Named(string name)
    {
        lock (Cache)
        {
            if (!Cache.TryGetValue(name, out var b)) Cache[name] = b = new SolidColorBrush(ColorConverter.Parse(name));
            return b;
        }
    }
    public static SolidColorBrush Transparent => Named("Transparent");
    public static SolidColorBrush White => Named("White");
    public static SolidColorBrush Black => Named("Black");
    public static SolidColorBrush Gray => Named("Gray");
    public static SolidColorBrush Red => Named("Red");
    public static SolidColorBrush Green => Named("Green");
    public static SolidColorBrush Blue => Named("Blue");
    public static SolidColorBrush Orange => Named("Orange");
    public static SolidColorBrush Yellow => Named("Yellow");
    public static SolidColorBrush DodgerBlue => Named("DodgerBlue");
    public static SolidColorBrush SteelBlue => Named("SteelBlue");
    public static SolidColorBrush LightGray => Named("LightGray");
    public static SolidColorBrush DarkGray => Named("DarkGray");
    public static SolidColorBrush OrangeRed => Named("OrangeRed");
    public static SolidColorBrush LimeGreen => Named("LimeGreen");
    public static SolidColorBrush Gold => Named("Gold");
    public static SolidColorBrush IndianRed => Named("IndianRed");
}

public enum PenLineCap { Flat, Square, Round, Triangle }
public enum PenLineJoin { Miter, Bevel, Round }

public sealed class DoubleCollection : List<double>
{
    public DoubleCollection() { }
    public DoubleCollection(IEnumerable<double> values) : base(values) { }
}

public sealed class DashStyle : Freezable
{
    public DoubleCollection Dashes { get; set; } = new();
    public double Offset { get; set; }
    public DashStyle() { }
    public DashStyle(IEnumerable<double> dashes, double offset) { Dashes = new DoubleCollection(dashes); Offset = offset; }
}

public static class DashStyles
{
    public static DashStyle Solid => new();
    public static DashStyle Dash => new([2, 2], 0);
    public static DashStyle Dot => new([0, 2], 0);
    public static DashStyle DashDot => new([2, 2, 0, 2], 0);
}

public sealed class Pen : Freezable
{
    public Brush? Brush { get; set; }
    public double Thickness { get; set; } = 1;
    public DashStyle? DashStyle { get; set; }
    public PenLineCap StartLineCap { get; set; }
    public PenLineCap EndLineCap { get; set; }
    public PenLineCap DashCap { get; set; }
    public PenLineJoin LineJoin { get; set; }
    public Pen() { }
    public Pen(Brush? brush, double thickness) { Brush = brush; Thickness = thickness; }
    internal AM.Pen? ToAvalonia()
    {
        if (Brush == null) return null;
        AM.DashStyle? dash = null;
        if (DashStyle?.Dashes.Count > 0)
        {
            var values = DashStyle.Dashes.Select(d => d <= 0 ? 0.01 : d).ToArray();
            dash = new AM.DashStyle(values, DashStyle.Offset);
        }
        var cap = StartLineCap switch
        {
            PenLineCap.Round => AM.PenLineCap.Round,
            PenLineCap.Square => AM.PenLineCap.Square,
            _ => AM.PenLineCap.Flat
        };
        if (dash != null && DashStyle!.Dashes.Any(d => d == 0)) cap = AM.PenLineCap.Round;
        var join = LineJoin switch
        {
            PenLineJoin.Round => AM.PenLineJoin.Round,
            PenLineJoin.Bevel => AM.PenLineJoin.Bevel,
            _ => AM.PenLineJoin.Miter
        };
        return new AM.Pen(Brush.ToAvalonia(), Thickness, dash, cap, join);
    }
}

public abstract class Transform : Freezable
{
    public abstract Avalonia.Matrix Value { get; }
    internal Action? Changed;
    protected void Notify() => Changed?.Invoke();
    public void BeginAnimation(DependencyProperty dp, Animation.AnimationTimeline? animation) => Animation.AnimationTimeline.Start(this, dp, animation);
    public static Transform Identity => new MatrixTransform(1, 0, 0, 1, 0, 0);
}

public sealed class MatrixTransform : Transform
{
    public override Avalonia.Matrix Value { get; }
    public MatrixTransform(double m11, double m12, double m21, double m22, double x, double y) { Value = new Avalonia.Matrix(m11, m12, m21, m22, x, y); }
}

public sealed class TranslateTransform : Transform
{
    public static readonly DependencyProperty XProperty = DependencyProperty.Register("TranslateX", typeof(double), typeof(TranslateTransform));
    public static readonly DependencyProperty YProperty = DependencyProperty.Register("TranslateY", typeof(double), typeof(TranslateTransform));
    public TranslateTransform() { }
    public TranslateTransform(double x, double y) { X = x; Y = y; }
    public double X { get => Get<double>(XProperty); set => SetValue(XProperty, value); }
    public double Y { get => Get<double>(YProperty); set => SetValue(YProperty, value); }
    public override Avalonia.Matrix Value => Avalonia.Matrix.CreateTranslation(X, Y);
    internal override void OnDependencyChanged(DependencyProperty dp, object? o, object? n) { base.OnDependencyChanged(dp, o, n); Notify(); }
}

public sealed class ScaleTransform : Transform
{
    public static readonly DependencyProperty ScaleXProperty = DependencyProperty.Register("ScaleX", typeof(double), typeof(ScaleTransform), new PropertyMetadata(1.0));
    public static readonly DependencyProperty ScaleYProperty = DependencyProperty.Register("ScaleY", typeof(double), typeof(ScaleTransform), new PropertyMetadata(1.0));
    public ScaleTransform() { }
    public ScaleTransform(double x, double y) { ScaleX = x; ScaleY = y; }
    public double ScaleX { get => Get<double>(ScaleXProperty); set => SetValue(ScaleXProperty, value); }
    public double ScaleY { get => Get<double>(ScaleYProperty); set => SetValue(ScaleYProperty, value); }
    public double CenterX { get; set; }
    public double CenterY { get; set; }
    public override Avalonia.Matrix Value =>
        Avalonia.Matrix.CreateTranslation(-CenterX, -CenterY) *
        Avalonia.Matrix.CreateScale(ScaleX, ScaleY) *
        Avalonia.Matrix.CreateTranslation(CenterX, CenterY);
    internal override void OnDependencyChanged(DependencyProperty dp, object? o, object? n) { base.OnDependencyChanged(dp, o, n); Notify(); }
}

public sealed class RotateTransform : Transform
{
    public static readonly DependencyProperty AngleProperty = DependencyProperty.Register("Angle", typeof(double), typeof(RotateTransform));
    public RotateTransform() { }
    public RotateTransform(double angle) { Angle = angle; }
    public double Angle { get => Get<double>(AngleProperty); set => SetValue(AngleProperty, value); }
    public double CenterX { get; set; }
    public double CenterY { get; set; }
    public override Avalonia.Matrix Value => Avalonia.Matrix.CreateRotation(Angle * Math.PI / 180, new Avalonia.Point(CenterX, CenterY));
    internal override void OnDependencyChanged(DependencyProperty dp, object? o, object? n) { base.OnDependencyChanged(dp, o, n); Notify(); }
}

public enum FillRule { EvenOdd, Nonzero }
public enum SweepDirection { Counterclockwise, Clockwise }

public abstract class Geometry : Freezable
{
    internal abstract AM.Geometry ToAvalonia();
    public Rect Bounds
    {
        get
        {
            var b = ToAvalonia().Bounds;
            return new Rect(b.X, b.Y, b.Width, b.Height);
        }
    }
    public bool FillContains(Point p) => ToAvalonia().FillContains(p.Av);
    public static Geometry Parse(string path) => new ParsedGeometry(path);
}

internal sealed class ParsedGeometry : Geometry
{
    private readonly string _path;
    private AM.Geometry? _geometry;
    public ParsedGeometry(string path) { _path = path; }
    internal override AM.Geometry ToAvalonia() => _geometry ??= AM.Geometry.Parse(_path);
}

public sealed class RectangleGeometry : Geometry
{
    public Rect Rect { get; set; }
    public double RadiusX { get; set; }
    public double RadiusY { get; set; }
    public RectangleGeometry() { }
    public RectangleGeometry(Rect rect) { Rect = rect; }
    public RectangleGeometry(Rect rect, double rx, double ry) { Rect = rect; RadiusX = rx; RadiusY = ry; }
    internal override AM.Geometry ToAvalonia() => new AM.RectangleGeometry(Rect.Av, RadiusX, RadiusY);
}

public sealed class EllipseGeometry : Geometry
{
    public Point Center { get; set; }
    public double RadiusX { get; set; }
    public double RadiusY { get; set; }
    public EllipseGeometry() { }
    public EllipseGeometry(Point center, double rx, double ry) { Center = center; RadiusX = rx; RadiusY = ry; }
    public EllipseGeometry(Rect rect) { Center = new Point(rect.X + rect.Width / 2, rect.Y + rect.Height / 2); RadiusX = rect.Width / 2; RadiusY = rect.Height / 2; }
    internal override AM.Geometry ToAvalonia() => new AM.EllipseGeometry(new Avalonia.Rect(Center.X - RadiusX, Center.Y - RadiusY, RadiusX * 2, RadiusY * 2));
}

public sealed class StreamGeometry : Geometry
{
    internal abstract record Command;
    internal sealed record Begin(Point P, bool Filled, bool Closed) : Command;
    internal sealed record Line(Point P, bool Stroked) : Command;
    internal sealed record Cubic(Point A, Point B, Point C, bool Stroked) : Command;
    internal sealed record Quad(Point A, Point B, bool Stroked) : Command;
    internal sealed record Arc(Point P, Size Size, double Rotation, bool Large, SweepDirection Direction, bool Stroked) : Command;
    internal List<Command> Commands = new();
    private AM.StreamGeometry? _all, _fill, _stroke;
    public FillRule FillRule { get; set; } = FillRule.EvenOdd;
    internal bool MixedStrokes;

    public StreamGeometryContext Open()
    {
        Commands.Clear();
        MixedStrokes = false;
        _all = _fill = _stroke = null;
        return new StreamGeometryContext(this);
    }

    internal override AM.Geometry ToAvalonia() => _all ??= Build(0);
    internal AM.Geometry FillGeometry => _fill ??= Build(1);
    internal AM.Geometry StrokeGeometry => MixedStrokes ? (_stroke ??= Build(2)) : ToAvalonia();

    private AM.StreamGeometry Build(int mode)
    {
        var g = new AM.StreamGeometry();
        using var c = g.Open();
        c.SetFillRule(FillRule == FillRule.Nonzero ? AM.FillRule.NonZero : AM.FillRule.EvenOdd);
        bool open = false;
        Point current = default, start = default;
        foreach (var cmd in Commands)
        {
            if (cmd is Begin b)
            {
                if (open) c.EndFigure(false);
                open = false;
                current = start = b.P;
                if (mode == 0 || (mode == 1 && b.Filled) || mode == 2)
                {
                    c.BeginFigure(b.P.Av, b.Filled);
                    open = true;
                }
                continue;
            }
            Point end = cmd switch
            {
                Line l => l.P,
                Cubic q => q.C,
                Quad q => q.B,
                Arc a => a.P,
                _ => current
            };
            bool stroked = cmd switch
            {
                Line l => l.Stroked,
                Cubic q => q.Stroked,
                Quad q => q.Stroked,
                Arc a => a.Stroked,
                _ => true
            };
            if (mode == 2 && !stroked)
            {
                if (open) { c.EndFigure(false); open = false; }
                current = end;
                continue;
            }
            if (mode == 2 && !open)
            {
                c.BeginFigure(current.Av, false);
                open = true;
            }
            if (open)
            {
                switch (cmd)
                {
                    case Line l: c.LineTo(l.P.Av); break;
                    case Cubic q: c.CubicBezierTo(q.A.Av, q.B.Av, q.C.Av); break;
                    case Quad q: c.QuadraticBezierTo(q.A.Av, q.B.Av); break;
                    case Arc a:
                        c.ArcTo(a.P.Av, new Avalonia.Size(a.Size.Width, a.Size.Height), a.Rotation, a.Large,
                            a.Direction == SweepDirection.Clockwise ? AM.SweepDirection.Clockwise : AM.SweepDirection.CounterClockwise);
                        break;
                }
            }
            current = end;
        }
        if (open) c.EndFigure(false);
        return g;
    }

    // Closing is recorded by rewriting the figure; see StreamGeometryContext.
    internal void CloseLast(bool closed)
    {
        for (int i = Commands.Count - 1; i >= 0; i--)
            if (Commands[i] is Begin b)
            {
                if (closed) Commands.Add(new Line(b.P, true));
                return;
            }
    }
}

public sealed class StreamGeometryContext : IDisposable
{
    private readonly StreamGeometry _g;
    private bool _disposed;
    private bool _active;
    private bool _closed;
    internal StreamGeometryContext(StreamGeometry g) { _g = g; }

    private void Finish()
    {
        if (_active && _closed) _g.CloseLast(true);
        _active = false;
    }

    public void BeginFigure(Point startPoint, bool isFilled, bool isClosed)
    {
        Finish();
        _g.Commands.Add(new StreamGeometry.Begin(startPoint, isFilled, isClosed));
        _active = true; _closed = isClosed;
    }
    private void Add(StreamGeometry.Command c, bool stroked)
    {
        if (!stroked) _g.MixedStrokes = true;
        _g.Commands.Add(c);
    }
    public void LineTo(Point point, bool isStroked, bool isSmoothJoin) => Add(new StreamGeometry.Line(point, isStroked), isStroked);
    public void BezierTo(Point p1, Point p2, Point p3, bool isStroked, bool isSmoothJoin) => Add(new StreamGeometry.Cubic(p1, p2, p3, isStroked), isStroked);
    public void QuadraticBezierTo(Point p1, Point p2, bool isStroked, bool isSmoothJoin) => Add(new StreamGeometry.Quad(p1, p2, isStroked), isStroked);
    public void ArcTo(Point point, Size size, double rotationAngle, bool isLargeArc, SweepDirection sweepDirection, bool isStroked, bool isSmoothJoin)
        => Add(new StreamGeometry.Arc(point, size, rotationAngle, isLargeArc, sweepDirection, isStroked), isStroked);
    public void PolyLineTo(IList<Point> points, bool isStroked, bool isSmoothJoin)
    {
        foreach (var p in points) LineTo(p, isStroked, isSmoothJoin);
    }
    public void Close() => Dispose();
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Finish();
    }
}

public enum FontStretch { Normal = 5 }
public static class FontStretches { public static FontStretch Normal => FontStretch.Normal; }

public sealed class FontFamily
{
    public string Source { get; }
    public FontFamily(string name) { Source = name; }
    public bool IsIcon => Source.Contains("Segoe Fluent Icons", StringComparison.OrdinalIgnoreCase) ||
                          Source.Contains("Segoe MDL2", StringComparison.OrdinalIgnoreCase);
    internal AM.FontFamily ToAvalonia()
    {
        if (Source.Contains("Consolas", StringComparison.OrdinalIgnoreCase) ||
            Source.Contains("Cascadia", StringComparison.OrdinalIgnoreCase) ||
            Source.Contains("Courier", StringComparison.OrdinalIgnoreCase))
            return new AM.FontFamily("DejaVu Sans Mono, Liberation Mono, Noto Sans Mono, monospace");
        return new AM.FontFamily("fonts:Inter#Inter, Inter, Segoe UI, Noto Sans, DejaVu Sans, sans-serif");
    }
    public override string ToString() => Source;
    public static implicit operator FontFamily(string name) => new(name);
    public override bool Equals(object? obj) => obj is FontFamily f && f.Source == Source;
    public override int GetHashCode() => Source.GetHashCode();
}

public sealed class Typeface
{
    public FontFamily FontFamily { get; }
    public FontStyle Style { get; }
    public FontWeight Weight { get; }
    public Typeface(string family) : this(new FontFamily(family)) { }
    public Typeface(FontFamily family) : this(family, FontStyle.Normal, FontWeight.Normal, FontStretch.Normal) { }
    public Typeface(FontFamily family, FontStyle style, FontWeight weight, FontStretch stretch)
    { FontFamily = family; Style = style; Weight = weight; }
    internal AM.Typeface ToAvalonia() => new(FontFamily.ToAvalonia(),
        Style == FontStyle.Normal ? AM.FontStyle.Normal : AM.FontStyle.Italic, (AM.FontWeight)(int)Weight);
}

public sealed class TextDecorationCollection { }
public static class TextDecorations
{
    public static TextDecorationCollection Underline { get; } = new();
}

public sealed class FormattedText
{
    private readonly string _text;
    private readonly CultureInfo _culture;
    private readonly Typeface _typeface;
    private readonly double _size;
    private Brush _brush;
    public double MaxTextWidth { get; set; } = double.PositiveInfinity;
    public double MaxTextHeight { get; set; } = double.PositiveInfinity;
    public int MaxLineCount { get; set; }
    public TextTrimming Trimming { get; set; }
    public TextAlignment TextAlignment { get; set; }
    public double LineHeight { get; set; }

    public FormattedText(string text, CultureInfo culture, FlowDirection direction, Typeface typeface, double size, Brush brush, double pixelsPerDip)
    {
        _text = text ?? ""; _culture = culture; _typeface = typeface; _size = size; _brush = brush;
    }

    public void SetForegroundBrush(Brush brush) => _brush = brush;

    internal bool IsIcon => _typeface.FontFamily.IsIcon || (_text.Length > 0 && _text.All(c => c >= '\uE000' && c <= '\uF8FF'));

    internal AM.FormattedText Build()
    {
        var culture = _culture;
        AM.FormattedText f;
        try
        {
            f = new AM.FormattedText(_text, culture, AM.FlowDirection.LeftToRight, _typeface.ToAvalonia(), Math.Max(0.1, _size), (_brush ?? Brushes.Black).ToAvalonia());
        }
        catch (ArgumentException)
        {
            f = new AM.FormattedText(_text, CultureInfo.InvariantCulture, AM.FlowDirection.LeftToRight, _typeface.ToAvalonia(), Math.Max(0.1, _size), (_brush ?? Brushes.Black).ToAvalonia());
        }
        if (!double.IsInfinity(MaxTextWidth)) f.MaxTextWidth = Math.Max(0, MaxTextWidth);
        if (!double.IsInfinity(MaxTextHeight)) f.MaxTextHeight = Math.Max(0, MaxTextHeight);
        if (MaxLineCount > 0) f.MaxLineCount = MaxLineCount;
        f.Trimming = Trimming switch
        {
            TextTrimming.CharacterEllipsis => AM.TextTrimming.CharacterEllipsis,
            TextTrimming.WordEllipsis => AM.TextTrimming.WordEllipsis,
            _ => AM.TextTrimming.None
        };
        if (LineHeight > 0) f.LineHeight = LineHeight;
        f.TextAlignment = TextAlignment switch
        {
            TextAlignment.Center => AM.TextAlignment.Center,
            TextAlignment.Right => AM.TextAlignment.Right,
            TextAlignment.Justify => AM.TextAlignment.Justify,
            _ => AM.TextAlignment.Left
        };
        return f;
    }

    public double Width => IsIcon ? _text.Length * _size : Build().Width;
    public double WidthIncludingTrailingWhitespace => IsIcon ? _text.Length * _size : Build().WidthIncludingTrailingWhitespace;
    public double Height => IsIcon ? _size * 1.33 : Build().Height;
    public double Baseline => IsIcon ? _size : Build().Baseline;
    public string Text => _text;

    internal void Draw(AM.DrawingContext dc, Point origin)
    {
        if (IsIcon)
        {
            for (int i = 0; i < _text.Length; i++)
                VectorIcons.Draw(dc, _text[i], new Rect(origin.X + i * _size, origin.Y + (_size * 1.33 - _size) / 2, _size, _size), _brush);
            return;
        }
        if (_text.Length == 0) return;
        dc.DrawText(Build(), origin.Av);
    }
}

public abstract class ImageSource : Freezable
{
    public abstract double Width { get; }
    public abstract double Height { get; }
    internal abstract AM.IImage? ToAvalonia();
}

public readonly struct DpiScale
{
    public double DpiScaleX { get; }
    public double DpiScaleY { get; }
    public DpiScale(double x, double y) { DpiScaleX = x; DpiScaleY = y; }
    public double PixelsPerDip => DpiScaleX;
    public double PixelsPerInchX => 96 * DpiScaleX;
    public double PixelsPerInchY => 96 * DpiScaleY;
}

public abstract class Visual : DependencyObject { }

public static class VisualTreeHelper
{
    public static DependencyObject? GetParent(DependencyObject d) => (d as UIElement)?.VisualParent;
    public static int GetChildrenCount(DependencyObject d) => d is UIElement e ? e.VisualChildren.Count : 0;
    public static DependencyObject GetChild(DependencyObject d, int index) => ((UIElement)d).VisualChildren[index];
    public static DpiScale GetDpi(Visual v)
    {
        if (v is UIElement e)
        {
            var top = Avalonia.Controls.TopLevel.GetTopLevel(e.Host);
            if (top != null) return new DpiScale(top.RenderScaling, top.RenderScaling);
        }
        return new DpiScale(1, 1);
    }
}

public sealed class DrawingContext
{
    internal AM.DrawingContext Inner { get; }
    private readonly Stack<IDisposable> _stack = new();
    internal DrawingContext(AM.DrawingContext inner) { Inner = inner; }

    public void DrawLine(Pen? pen, Point a, Point b)
    {
        var p = pen?.ToAvalonia();
        if (p != null) Inner.DrawLine(p, a.Av, b.Av);
    }
    public void DrawRectangle(Brush? brush, Pen? pen, Rect rect)
    {
        if (rect.IsEmpty) return;
        Inner.DrawRectangle(brush?.ToAvalonia(), pen?.ToAvalonia(), rect.Av);
    }
    public void DrawRoundedRectangle(Brush? brush, Pen? pen, Rect rect, double rx, double ry)
    {
        if (rect.IsEmpty) return;
        Inner.DrawRectangle(brush?.ToAvalonia(), pen?.ToAvalonia(), rect.Av, rx, ry);
    }
    public void DrawEllipse(Brush? brush, Pen? pen, Point center, double rx, double ry)
    {
        if (rx < 0 || ry < 0) return;
        Inner.DrawEllipse(brush?.ToAvalonia(), pen?.ToAvalonia(), center.Av, rx, ry);
    }
    public void DrawGeometry(Brush? brush, Pen? pen, Geometry? geometry)
    {
        if (geometry == null) return;
        if (geometry is StreamGeometry s && s.MixedStrokes)
        {
            if (brush != null) Inner.DrawGeometry(brush.ToAvalonia(), null, s.FillGeometry);
            if (pen != null) Inner.DrawGeometry(null, pen.ToAvalonia(), s.StrokeGeometry);
            return;
        }
        Inner.DrawGeometry(brush?.ToAvalonia(), pen?.ToAvalonia(), geometry.ToAvalonia());
    }
    public void DrawText(FormattedText text, Point origin) => text.Draw(Inner, origin);
    public void DrawImage(ImageSource? image, Rect rect)
    {
        var img = image?.ToAvalonia();
        if (img != null) Inner.DrawImage(img, rect.Av);
    }
    public void PushClip(Geometry clip)
    {
        if (clip is RectangleGeometry r && r.RadiusX == 0 && r.RadiusY == 0)
            _stack.Push(Box(Inner.PushClip(r.Rect.Av)));
        else
            _stack.Push(Box(Inner.PushGeometryClip(clip.ToAvalonia())));
    }
    public void PushOpacity(double opacity) => _stack.Push(Box(Inner.PushOpacity(opacity)));
    public void PushTransform(Transform transform) => _stack.Push(Box(Inner.PushTransform(transform.Value)));
    public void Pop() { if (_stack.Count > 0) _stack.Pop().Dispose(); }
    internal void Finish() { while (_stack.Count > 0) Pop(); }
    private static IDisposable Box<T>(T state) where T : IDisposable => state;
}

internal static class VectorIcons
{
    private sealed record IconPath(AM.Geometry Geometry, bool Fill);
    private static Dictionary<int, List<IconPath>>? _icons;

    private static void Load()
    {
        _icons = new();
        using var stream = typeof(VectorIcons).Assembly.GetManifestResourceStream("LinuxAssets/icons.json");
        if (stream == null) return;
        using var doc = JsonDocument.Parse(stream);
        foreach (var icon in doc.RootElement.EnumerateObject())
        {
            var list = new List<IconPath>();
            foreach (var p in icon.Value.EnumerateArray())
            {
                var data = p.GetProperty("d").GetString()!;
                var fill = p.TryGetProperty("fill", out var f) && f.GetBoolean();
                list.Add(new IconPath(AM.Geometry.Parse(data), fill));
            }
            _icons[Convert.ToInt32(icon.Name, 16)] = list;
        }
    }

    public static bool Contains(char c)
    {
        if (_icons == null) Load();
        return _icons!.ContainsKey(c);
    }

    public static void Draw(AM.DrawingContext dc, char c, Rect rect, Brush? brush)
    {
        if (_icons == null) Load();
        if (!_icons!.TryGetValue(c, out var paths)) return;
        var b = (brush ?? Brushes.Black).ToAvalonia();
        var scale = rect.Width / 24.0;
        if (scale <= 0) return;
        // Keep small icons legible at the sizes used for dropdown and window controls.
        var stroke = Math.Max(2, 1.25 / scale);
        var pen = new AM.Pen(b, stroke, null, AM.PenLineCap.Round, AM.PenLineJoin.Round);
        using (dc.PushTransform(Avalonia.Matrix.CreateScale(scale, scale) * Avalonia.Matrix.CreateTranslation(rect.X, rect.Y)))
        {
            foreach (var p in paths)
                dc.DrawGeometry(p.Fill ? b : null, p.Fill ? null : pen, p.Geometry);
        }
    }
}
