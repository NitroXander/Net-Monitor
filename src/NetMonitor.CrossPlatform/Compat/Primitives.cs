using System.Globalization;

namespace System.Windows;

public struct Point
{
    public double X { get; set; }
    public double Y { get; set; }
    public Point(double x, double y) { X = x; Y = y; }
    public static Vector operator -(Point a, Point b) => new(a.X - b.X, a.Y - b.Y);
    public static Point operator +(Point a, Vector b) => new(a.X + b.X, a.Y + b.Y);
    public static Point operator -(Point a, Vector b) => new(a.X - b.X, a.Y - b.Y);
    public override string ToString() => $"{X},{Y}";
    internal Avalonia.Point Av => new(X, Y);
}

public struct Vector
{
    public double X { get; set; }
    public double Y { get; set; }
    public Vector(double x, double y) { X = x; Y = y; }
    public double Length => Math.Sqrt(X * X + Y * Y);
    public double LengthSquared => X * X + Y * Y;
    public static Vector operator +(Vector a, Vector b) => new(a.X + b.X, a.Y + b.Y);
    public static Vector operator -(Vector a, Vector b) => new(a.X - b.X, a.Y - b.Y);
    public static Vector operator *(Vector a, double b) => new(a.X * b, a.Y * b);
    public static Vector operator /(Vector a, double b) => new(a.X / b, a.Y / b);
    public static Vector operator -(Vector a) => new(-a.X, -a.Y);
    public void Normalize() { var l = Length; if (l > 0) { X /= l; Y /= l; } }
}

public struct Size
{
    public double Width { get; set; }
    public double Height { get; set; }
    public Size(double width, double height) { Width = width; Height = height; }
    public static Size Empty => new(double.NegativeInfinity, double.NegativeInfinity);
    public bool IsEmpty => Width < 0;
}

public struct Rect
{
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public Rect(double x, double y, double width, double height) { X = x; Y = y; Width = width; Height = height; }
    public Rect(Point location, Size size) : this(location.X, location.Y, size.Width, size.Height) { }
    public Rect(Size size) : this(0, 0, size.Width, size.Height) { }
    public Rect(Point a, Point b) : this(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y)) { }
    public double Left => X;
    public double Top => Y;
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public Point Location { get => new(X, Y); set { X = value.X; Y = value.Y; } }
    public Point TopLeft => new(Left, Top);
    public Point TopRight => new(Right, Top);
    public Point BottomLeft => new(Left, Bottom);
    public Point BottomRight => new(Right, Bottom);
    public Size Size { get => new(Width, Height); set { Width = value.Width; Height = value.Height; } }
    public static Rect Empty => new(double.PositiveInfinity, double.PositiveInfinity, double.NegativeInfinity, double.NegativeInfinity);
    public bool IsEmpty => Width < 0;
    public bool Contains(Point p) => p.X >= X && p.X <= Right && p.Y >= Y && p.Y <= Bottom;
    public bool Contains(double x, double y) => Contains(new Point(x, y));
    public bool IntersectsWith(Rect r) => !IsEmpty && !r.IsEmpty && Left <= r.Right && Right >= r.Left && Top <= r.Bottom && Bottom >= r.Top;
    public void Inflate(double w, double h) { X -= w; Y -= h; Width += 2 * w; Height += 2 * h; }
    public void Offset(double x, double y) { X += x; Y += y; }
    public void Union(Rect r)
    {
        if (IsEmpty) { this = r; return; }
        if (r.IsEmpty) return;
        var l = Math.Min(Left, r.Left); var t = Math.Min(Top, r.Top);
        var rr = Math.Max(Right, r.Right); var b = Math.Max(Bottom, r.Bottom);
        this = new Rect(l, t, rr - l, b - t);
    }
    public void Union(Point p) => Union(new Rect(p.X, p.Y, 0, 0));
    internal Avalonia.Rect Av => new(X, Y, Math.Max(0, Width), Math.Max(0, Height));
}

public struct Thickness
{
    public double Left { get; set; }
    public double Top { get; set; }
    public double Right { get; set; }
    public double Bottom { get; set; }
    public Thickness(double uniform) : this(uniform, uniform, uniform, uniform) { }
    public Thickness(double left, double top, double right, double bottom) { Left = left; Top = top; Right = right; Bottom = bottom; }
    internal double Horizontal => Left + Right;
    internal double Vertical => Top + Bottom;
}

public struct CornerRadius
{
    public double TopLeft { get; set; }
    public double TopRight { get; set; }
    public double BottomRight { get; set; }
    public double BottomLeft { get; set; }
    public CornerRadius(double uniform) : this(uniform, uniform, uniform, uniform) { }
    public CornerRadius(double a, double b, double c, double d) { TopLeft = a; TopRight = b; BottomRight = c; BottomLeft = d; }
}

public enum GridUnitType { Auto, Pixel, Star }

public struct GridLength
{
    public double Value { get; }
    public GridUnitType GridUnitType { get; }
    public GridLength(double value) : this(value, GridUnitType.Pixel) { }
    public GridLength(double value, GridUnitType type) { Value = value; GridUnitType = type; }
    public bool IsAbsolute => GridUnitType == GridUnitType.Pixel;
    public bool IsAuto => GridUnitType == GridUnitType.Auto;
    public bool IsStar => GridUnitType == GridUnitType.Star;
    public static GridLength Auto => new(1, GridUnitType.Auto);
}

public enum Visibility { Visible, Hidden, Collapsed }
public enum HorizontalAlignment { Left, Center, Right, Stretch }
public enum VerticalAlignment { Top, Center, Bottom, Stretch }
public enum TextAlignment { Left, Right, Center, Justify }
public enum TextTrimming { None, CharacterEllipsis, WordEllipsis }
public enum TextWrapping { WrapWithOverflow, NoWrap, Wrap }
public enum FlowDirection { LeftToRight, RightToLeft }
public enum FontWeight { Thin = 100, Light = 300, Normal = 400, Medium = 500, SemiBold = 600, Bold = 700, ExtraBold = 800, Black = 900 }
public enum FontStyle { Normal, Italic, Oblique }
public static class FontWeights
{
    public static FontWeight Thin => FontWeight.Thin;
    public static FontWeight Light => FontWeight.Light;
    public static FontWeight Normal => FontWeight.Normal;
    public static FontWeight Medium => FontWeight.Medium;
    public static FontWeight SemiBold => FontWeight.SemiBold;
    public static FontWeight Bold => FontWeight.Bold;
}
public static class FontStyles
{
    public static FontStyle Normal => FontStyle.Normal;
    public static FontStyle Italic => FontStyle.Italic;
}

public struct Duration
{
    public TimeSpan TimeSpan { get; }
    public Duration(TimeSpan time) { TimeSpan = time; }
    public static implicit operator Duration(TimeSpan time) => new(time);
}

internal static class Parse
{
    public static double D(string s) => double.Parse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture);
    public static double[] List(string s) => s.Split(new[] { ',', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries).Select(D).ToArray();
}
