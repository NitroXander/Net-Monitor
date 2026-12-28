using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Windows.Media;

namespace System.Windows.Controls
{

public sealed class UIElementCollection : IList<UIElement>
{
    private readonly Panel _owner;
    private readonly List<UIElement> _items = new();
    internal UIElementCollection(Panel owner) { _owner = owner; }
    public int Count => _items.Count;
    public bool IsReadOnly => false;
    public UIElement this[int index]
    {
        get => _items[index];
        set { RemoveAt(index); Insert(index, value); }
    }
    public void Add(UIElement item) => Insert(_items.Count, item);
    public void Insert(int index, UIElement item)
    {
        _items.Insert(index, item);
        _owner.AddVisual(item, Math.Min(index, _owner.VisualChildren.Count));
    }
    public void Clear()
    {
        foreach (var item in _items.ToArray()) _owner.RemoveVisual(item);
        _items.Clear();
    }
    public bool Contains(UIElement item) => _items.Contains(item);
    public void CopyTo(UIElement[] array, int index) => _items.CopyTo(array, index);
    public IEnumerator<UIElement> GetEnumerator() => _items.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    public int IndexOf(UIElement item) => _items.IndexOf(item);
    public bool Remove(UIElement item)
    {
        if (!_items.Remove(item)) return false;
        _owner.RemoveVisual(item);
        return true;
    }
    public void RemoveAt(int index) => Remove(_items[index]);
    public void RemoveRange(int index, int count)
    {
        for (int i = 0; i < count; i++) RemoveAt(index);
    }
}

public class Panel : FrameworkElement
{
    public static readonly DependencyProperty BackgroundProperty = P("Background", typeof(Brush), null, typeof(Panel));
    public static readonly DependencyProperty ZIndexProperty = DependencyProperty.RegisterAttached("ZIndex", typeof(int), typeof(Panel));
    public Panel() { Children = new UIElementCollection(this); }
    public UIElementCollection Children { get; }
    public Brush? Background { get => Get<Brush?>(BackgroundProperty); set => SetValue(BackgroundProperty, value); }
    public bool IsItemsHost { get; set; }
    public static int GetZIndex(UIElement e) => e.Get<int>(ZIndexProperty);
    public static void SetZIndex(UIElement e, int z) { e.SetValue(ZIndexProperty, z); e.Host.ZIndex = z; }

    protected override void OnRender(DrawingContext dc)
    {
        if (Background != null) dc.DrawRectangle(Background, null, new Rect(RenderSize));
    }
}

public enum Orientation { Horizontal, Vertical }
public enum Dock { Left, Top, Right, Bottom }

public class StackPanel : Panel
{
    public static readonly DependencyProperty OrientationProperty = P("Orientation", typeof(Orientation), Orientation.Vertical, typeof(StackPanel));
    public Orientation Orientation { get => Get<Orientation>(OrientationProperty); set => SetValue(OrientationProperty, value); }

    protected override Size MeasureOverride(Size availableSize)
    {
        double w = 0, h = 0;
        bool horizontal = Orientation == Orientation.Horizontal;
        var constraint = horizontal ? new Size(double.PositiveInfinity, availableSize.Height) : new Size(availableSize.Width, double.PositiveInfinity);
        foreach (var c in Children)
        {
            c.Measure(constraint);
            if (horizontal)
            {
                w += c.DesiredSize.Width;
                h = Math.Max(h, c.DesiredSize.Height);
            }
            else
            {
                h += c.DesiredSize.Height;
                w = Math.Max(w, c.DesiredSize.Width);
            }
        }
        return new Size(w, h);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double offset = 0;
        foreach (var c in Children)
        {
            if (Orientation == Orientation.Horizontal)
            {
                c.Arrange(new Rect(offset, 0, c.DesiredSize.Width, finalSize.Height));
                offset += c.DesiredSize.Width;
            }
            else
            {
                c.Arrange(new Rect(0, offset, finalSize.Width, c.DesiredSize.Height));
                offset += c.DesiredSize.Height;
            }
        }
        return finalSize;
    }
}

public class DockPanel : Panel
{
    public static readonly DependencyProperty DockProperty = DependencyProperty.RegisterAttached("Dock", typeof(Dock), typeof(DockPanel), new PropertyMetadata(Dock.Left));
    public static Dock GetDock(UIElement e) => e.Get<Dock>(DockProperty);
    public static void SetDock(UIElement e, Dock dock) => e.SetValue(DockProperty, dock);
    public bool LastChildFill { get; set; } = true;

    protected override Size MeasureOverride(Size availableSize)
    {
        double totalW = 0, totalH = 0, usedW = 0, usedH = 0;
        foreach (var c in Children)
        {
            c.Measure(new Size(Math.Max(0, availableSize.Width - usedW), Math.Max(0, availableSize.Height - usedH)));
            var d = c.DesiredSize;
            switch (GetDock(c))
            {
                case Dock.Left:
                case Dock.Right:
                    totalH = Math.Max(totalH, usedH + d.Height);
                    usedW += d.Width;
                    totalW = Math.Max(totalW, usedW);
                    break;
                default:
                    totalW = Math.Max(totalW, usedW + d.Width);
                    usedH += d.Height;
                    totalH = Math.Max(totalH, usedH);
                    break;
            }
        }
        return new Size(totalW, totalH);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double left = 0, top = 0, right = finalSize.Width, bottom = finalSize.Height;
        for (int i = 0; i < Children.Count; i++)
        {
            var c = Children[i];
            double w = Math.Max(0, right - left), h = Math.Max(0, bottom - top);
            if (LastChildFill && i == Children.Count - 1)
            {
                c.Arrange(new Rect(left, top, w, h));
                break;
            }
            switch (GetDock(c))
            {
                case Dock.Left:
                    c.Arrange(new Rect(left, top, Math.Min(w, c.DesiredSize.Width), h));
                    left += c.DesiredSize.Width;
                    break;
                case Dock.Right:
                    c.Arrange(new Rect(Math.Max(left, right - c.DesiredSize.Width), top, Math.Min(w, c.DesiredSize.Width), h));
                    right -= c.DesiredSize.Width;
                    break;
                case Dock.Top:
                    c.Arrange(new Rect(left, top, w, Math.Min(h, c.DesiredSize.Height)));
                    top += c.DesiredSize.Height;
                    break;
                case Dock.Bottom:
                    c.Arrange(new Rect(left, Math.Max(top, bottom - c.DesiredSize.Height), w, Math.Min(h, c.DesiredSize.Height)));
                    bottom -= c.DesiredSize.Height;
                    break;
            }
        }
        return finalSize;
    }
}

public class DefinitionBase : DependencyObject
{
    internal Grid? Owner;
    internal double Actual;
    internal double Desired;
    public double ActualWidth => Actual;
    internal void Changed() => Owner?.InvalidateMeasure();
}

public sealed class RowDefinition : DefinitionBase
{
    private GridLength _height = new(1, GridUnitType.Star);
    private double _min, _max = double.PositiveInfinity;
    public GridLength Height { get => _height; set { _height = value; Changed(); } }
    public double MinHeight { get => _min; set { _min = value; Changed(); } }
    public double MaxHeight { get => _max; set { _max = value; Changed(); } }
    public double ActualHeight => Actual;
    public RowDefinition() { }
}

public sealed class ColumnDefinition : DefinitionBase
{
    private GridLength _width = new(1, GridUnitType.Star);
    private double _min, _max = double.PositiveInfinity;
    public GridLength Width { get => _width; set { _width = value; Changed(); } }
    public double MinWidth { get => _min; set { _min = value; Changed(); } }
    public double MaxWidth { get => _max; set { _max = value; Changed(); } }
    public ColumnDefinition() { }
}

public sealed class DefinitionCollection<T> : Collection<T> where T : DefinitionBase
{
    private readonly Grid _grid;
    internal DefinitionCollection(Grid grid) { _grid = grid; }
    protected override void InsertItem(int index, T item) { item.Owner = _grid; base.InsertItem(index, item); _grid.InvalidateMeasure(); }
    protected override void RemoveItem(int index) { base.RemoveItem(index); _grid.InvalidateMeasure(); }
    protected override void ClearItems() { base.ClearItems(); _grid.InvalidateMeasure(); }
}

public class Grid : Panel
{
    public static readonly DependencyProperty RowProperty = DependencyProperty.RegisterAttached("Row", typeof(int), typeof(Grid), new PropertyMetadata(0));
    public static readonly DependencyProperty ColumnProperty = DependencyProperty.RegisterAttached("Column", typeof(int), typeof(Grid), new PropertyMetadata(0));
    public static readonly DependencyProperty RowSpanProperty = DependencyProperty.RegisterAttached("RowSpan", typeof(int), typeof(Grid), new PropertyMetadata(1));
    public static readonly DependencyProperty ColumnSpanProperty = DependencyProperty.RegisterAttached("ColumnSpan", typeof(int), typeof(Grid), new PropertyMetadata(1));

    public DefinitionCollection<RowDefinition> RowDefinitions { get; }
    public DefinitionCollection<ColumnDefinition> ColumnDefinitions { get; }
    public double RowSpacing { get; set; }
    public double ColumnSpacing { get; set; }

    public Grid()
    {
        RowDefinitions = new(this);
        ColumnDefinitions = new(this);
    }

    public static int GetRow(UIElement e) => e.Get<int>(RowProperty);
    public static void SetRow(UIElement e, int value) => e.SetValue(RowProperty, value);
    public static int GetColumn(UIElement e) => e.Get<int>(ColumnProperty);
    public static void SetColumn(UIElement e, int value) => e.SetValue(ColumnProperty, value);
    public static int GetRowSpan(UIElement e) => e.Get<int>(RowSpanProperty);
    public static void SetRowSpan(UIElement e, int value) => e.SetValue(RowSpanProperty, value);
    public static int GetColumnSpan(UIElement e) => e.Get<int>(ColumnSpanProperty);
    public static void SetColumnSpan(UIElement e, int value) => e.SetValue(ColumnSpanProperty, value);

    private sealed class Axis
    {
        public GridLength Length;
        public double Min, Max, Size, Desired;
    }

    private Axis[] _rows = [];
    private Axis[] _cols = [];

    private Axis[] MakeRows() => RowDefinitions.Count == 0
        ? [new Axis { Length = new GridLength(1, GridUnitType.Star), Max = double.PositiveInfinity }]
        : RowDefinitions.Select(r => new Axis { Length = r.Height, Min = r.MinHeight, Max = r.MaxHeight }).ToArray();

    private Axis[] MakeCols() => ColumnDefinitions.Count == 0
        ? [new Axis { Length = new GridLength(1, GridUnitType.Star), Max = double.PositiveInfinity }]
        : ColumnDefinitions.Select(c => new Axis { Length = c.Width, Min = c.MinWidth, Max = c.MaxWidth }).ToArray();

    private static (int Start, int Count) Range(int start, int span, int count)
    {
        start = Math.Clamp(start, 0, count - 1);
        span = Math.Clamp(span, 1, count - start);
        return (start, span);
    }

    private (int, int) ColRange(UIElement e) => Range(GetColumn(e), GetColumnSpan(e), _cols.Length);
    private (int, int) RowRange(UIElement e) => Range(GetRow(e), GetRowSpan(e), _rows.Length);

    private static double Clamp(Axis a, double v) => Math.Max(a.Min, Math.Min(a.Max, v));

    private static void Distribute(Axis[] axes, double available)
    {
        double used = 0, stars = 0;
        foreach (var a in axes)
        {
            if (a.Length.IsAbsolute) a.Size = Clamp(a, a.Length.Value);
            else if (a.Length.IsAuto) a.Size = Clamp(a, a.Desired);
            else { stars += a.Length.Value; continue; }
            used += a.Size;
        }
        double remaining = double.IsInfinity(available) ? 0 : Math.Max(0, available - used);
        var starAxes = axes.Where(a => a.Length.IsStar).ToList();
        if (double.IsInfinity(available))
        {
            foreach (var a in starAxes) a.Size = Clamp(a, a.Desired);
            return;
        }
        // Allocate star space while respecting minimum and maximum constraints.
        for (int pass = 0; pass < 4 && starAxes.Count > 0; pass++)
        {
            bool changed = false;
            foreach (var a in starAxes.ToArray())
            {
                double share = stars > 0 ? remaining * a.Length.Value / stars : 0;
                double clamped = Clamp(a, share);
                if (Math.Abs(clamped - share) > 0.001)
                {
                    a.Size = clamped;
                    remaining = Math.Max(0, remaining - clamped);
                    stars -= a.Length.Value;
                    starAxes.Remove(a);
                    changed = true;
                }
            }
            if (!changed) break;
        }
        foreach (var a in starAxes)
            a.Size = Clamp(a, stars > 0 ? remaining * a.Length.Value / stars : 0);
    }

    private static double Sum(Axis[] axes, (int Start, int Count) r)
    {
        double s = 0;
        for (int i = r.Start; i < r.Start + r.Count; i++) s += axes[i].Size;
        return s;
    }

    private static double Offset(Axis[] axes, int index)
    {
        double s = 0;
        for (int i = 0; i < index; i++) s += axes[i].Size;
        return s;
    }

    private static void Accumulate(Axis[] axes, (int Start, int Count) r, double desired)
    {
        if (r.Count == 1)
        {
            axes[r.Start].Desired = Math.Max(axes[r.Start].Desired, desired);
            return;
        }
        double existing = 0;
        var flexible = new List<Axis>();
        for (int i = r.Start; i < r.Start + r.Count; i++)
        {
            var a = axes[i];
            existing += a.Length.IsAbsolute ? Clamp(a, a.Length.Value) : Clamp(a, a.Desired);
            if (!a.Length.IsAbsolute) flexible.Add(a);
        }
        if (desired > existing && flexible.Count > 0)
        {
            // WPF gives extra space from spanning children to star definitions first.
            var stars = flexible.Where(a => a.Length.IsStar).ToList();
            if (stars.Count > 0) flexible = stars;
            var extra = (desired - existing) / flexible.Count;
            foreach (var a in flexible) a.Desired += extra;
        }
    }

    private static double Constraint(Axis[] axes, (int Start, int Count) r, bool initial)
    {
        double sum = 0;
        for (int i = r.Start; i < r.Start + r.Count; i++)
        {
            var a = axes[i];
            if (a.Length.IsAbsolute) sum += Clamp(a, a.Length.Value);
            else if (a.Length.IsAuto) return double.PositiveInfinity;
            else
            {
                if (initial) sum += a.Size;
                else sum += a.Size;
            }
        }
        return sum;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _rows = MakeRows();
        _cols = MakeCols();

        // First pass measures elements whose columns and rows are not dependent on other content.
        Distribute(_cols, availableSize.Width);
        Distribute(_rows, availableSize.Height);

        var ordered = Children.OrderBy(c => (GetColumnSpan(c) > 1 ? 1 : 0) + (GetRowSpan(c) > 1 ? 1 : 0)).ToArray();

        foreach (var c in ordered)
        {
            var cr = ColRange(c);
            var rr = RowRange(c);
            double w = InitialConstraint(_cols, cr, availableSize.Width);
            double h = InitialConstraint(_rows, rr, availableSize.Height);
            c.Measure(new Size(w, h));
            Accumulate(_cols, cr, c.DesiredSize.Width);
        }

        Distribute(_cols, availableSize.Width);

        foreach (var c in ordered)
        {
            var cr = ColRange(c);
            var rr = RowRange(c);
            double w = Sum(_cols, cr);
            double h = InitialConstraint(_rows, rr, availableSize.Height);
            c.Measure(new Size(w, h));
            Accumulate(_rows, rr, c.DesiredSize.Height);
        }

        Distribute(_rows, availableSize.Height);

        foreach (var c in Children)
        {
            var w = Sum(_cols, ColRange(c));
            var h = Sum(_rows, RowRange(c));
            c.Measure(new Size(w, h));
        }

        double width = 0, height = 0;
        foreach (var a in _cols)
            width += a.Length.IsStar ? Clamp(a, Math.Min(a.Size, a.Desired)) : a.Size;
        foreach (var a in _rows)
            height += a.Length.IsStar ? Clamp(a, Math.Min(a.Size, a.Desired)) : a.Size;

        // Preserve minimum sizes of star definitions.
        return new Size(width, height);
    }

    private static double InitialConstraint(Axis[] axes, (int Start, int Count) r, double available)
    {
        double sum = 0;
        for (int i = r.Start; i < r.Start + r.Count; i++)
        {
            var a = axes[i];
            if (a.Length.IsAbsolute) sum += Clamp(a, a.Length.Value);
            else if (a.Length.IsAuto) return double.PositiveInfinity;
            else sum += double.IsInfinity(available) ? double.PositiveInfinity : a.Size;
        }
        return sum;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (_rows.Length == 0 || _cols.Length == 0) return finalSize;
        Distribute(_cols, finalSize.Width);
        Distribute(_rows, finalSize.Height);
        for (int i = 0; i < RowDefinitions.Count; i++) RowDefinitions[i].Actual = _rows[i].Size;
        for (int i = 0; i < ColumnDefinitions.Count; i++) ColumnDefinitions[i].Actual = _cols[i].Size;
        foreach (var c in Children)
        {
            var cr = ColRange(c);
            var rr = RowRange(c);
            c.Arrange(new Rect(Offset(_cols, cr.Item1), Offset(_rows, rr.Item1), Sum(_cols, cr), Sum(_rows, rr)));
        }
        return finalSize;
    }
}

public class WrapPanel : Panel
{
    public Orientation Orientation { get; set; } = Orientation.Horizontal;
    public double ItemWidth { get; set; } = double.NaN;
    public double ItemHeight { get; set; } = double.NaN;

    protected override Size MeasureOverride(Size availableSize)
    {
        double lineW = 0, lineH = 0, maxW = 0, totalH = 0;
        foreach (var c in Children)
        {
            c.Measure(new Size(double.IsNaN(ItemWidth) ? availableSize.Width : ItemWidth,
                               double.IsNaN(ItemHeight) ? availableSize.Height : ItemHeight));
            var d = c.DesiredSize;
            if (lineW + d.Width > availableSize.Width && lineW > 0)
            {
                maxW = Math.Max(maxW, lineW);
                totalH += lineH;
                lineW = lineH = 0;
            }
            lineW += d.Width;
            lineH = Math.Max(lineH, d.Height);
        }
        return new Size(Math.Max(maxW, lineW), totalH + lineH);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double x = 0, y = 0, lineH = 0;
        foreach (var c in Children)
        {
            var d = c.DesiredSize;
            if (x + d.Width > finalSize.Width && x > 0)
            {
                y += lineH;
                x = 0; lineH = 0;
            }
            c.Arrange(new Rect(x, y, d.Width, d.Height));
            x += d.Width;
            lineH = Math.Max(lineH, d.Height);
        }
        return finalSize;
    }
}

public class Canvas : Panel
{
    public static readonly DependencyProperty LeftProperty = DependencyProperty.RegisterAttached("Left", typeof(double), typeof(Canvas), new PropertyMetadata(double.NaN));
    public static readonly DependencyProperty TopProperty = DependencyProperty.RegisterAttached("Top", typeof(double), typeof(Canvas), new PropertyMetadata(double.NaN));
    public static readonly DependencyProperty RightProperty = DependencyProperty.RegisterAttached("Right", typeof(double), typeof(Canvas), new PropertyMetadata(double.NaN));
    public static readonly DependencyProperty BottomProperty = DependencyProperty.RegisterAttached("Bottom", typeof(double), typeof(Canvas), new PropertyMetadata(double.NaN));
    public static double GetLeft(UIElement e) => e.Get<double>(LeftProperty);
    public static void SetLeft(UIElement e, double v) => e.SetValue(LeftProperty, v);
    public static double GetTop(UIElement e) => e.Get<double>(TopProperty);
    public static void SetTop(UIElement e, double v) => e.SetValue(TopProperty, v);
    public static double GetRight(UIElement e) => e.Get<double>(RightProperty);
    public static void SetRight(UIElement e, double v) => e.SetValue(RightProperty, v);
    public static double GetBottom(UIElement e) => e.Get<double>(BottomProperty);
    public static void SetBottom(UIElement e, double v) => e.SetValue(BottomProperty, v);

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var c in Children) c.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return new Size();
    }
    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var c in Children)
        {
            double x = GetLeft(c), y = GetTop(c);
            if (double.IsNaN(x)) x = double.IsNaN(GetRight(c)) ? 0 : finalSize.Width - GetRight(c) - c.DesiredSize.Width;
            if (double.IsNaN(y)) y = double.IsNaN(GetBottom(c)) ? 0 : finalSize.Height - GetBottom(c) - c.DesiredSize.Height;
            c.Arrange(new Rect(x, y, c.DesiredSize.Width, c.DesiredSize.Height));
        }
        return finalSize;
    }
}

public class Border : FrameworkElement
{
    public static readonly DependencyProperty BackgroundProperty = P("Background", typeof(Brush), null, typeof(Border));
    public static readonly DependencyProperty BorderBrushProperty = P("BorderBrush", typeof(Brush), null, typeof(Border));
    public static readonly DependencyProperty BorderThicknessProperty = P("BorderThickness", typeof(Thickness), new Thickness(), typeof(Border));
    public static readonly DependencyProperty PaddingProperty = P("Padding", typeof(Thickness), new Thickness(), typeof(Border));
    public static readonly DependencyProperty CornerRadiusProperty = P("CornerRadius", typeof(CornerRadius), new CornerRadius(), typeof(Border));

    public Brush? Background { get => Get<Brush?>(BackgroundProperty); set => SetValue(BackgroundProperty, value); }
    public Brush? BorderBrush { get => Get<Brush?>(BorderBrushProperty); set => SetValue(BorderBrushProperty, value); }
    public Thickness BorderThickness { get => Get<Thickness>(BorderThicknessProperty); set => SetValue(BorderThicknessProperty, value); }
    public Thickness Padding { get => Get<Thickness>(PaddingProperty); set => SetValue(PaddingProperty, value); }
    public CornerRadius CornerRadius { get => Get<CornerRadius>(CornerRadiusProperty); set => SetValue(CornerRadiusProperty, value); }

    private UIElement? _child;
    public UIElement? Child
    {
        get => _child;
        set { _child = value; SetSingleVisual(value); }
    }

    private Thickness Inset
    {
        get
        {
            var b = BorderThickness; var p = Padding;
            return new Thickness(b.Left + p.Left, b.Top + p.Top, b.Right + p.Right, b.Bottom + p.Bottom);
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var i = Inset;
        double w = 0, h = 0;
        if (_child != null)
        {
            _child.Measure(new Size(Math.Max(0, availableSize.Width - i.Horizontal), Math.Max(0, availableSize.Height - i.Vertical)));
            w = _child.DesiredSize.Width; h = _child.DesiredSize.Height;
        }
        return new Size(w + i.Horizontal, h + i.Vertical);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var i = Inset;
        _child?.Arrange(new Rect(i.Left, i.Top, Math.Max(0, finalSize.Width - i.Horizontal), Math.Max(0, finalSize.Height - i.Vertical)));
        return finalSize;
    }

    protected override void OnRender(DrawingContext dc)
    {
        var b = BorderThickness;
        var r = CornerRadius;
        var rect = new Rect(RenderSize);
        if (rect.Width <= 0 || rect.Height <= 0) return;
        bool uniform = b.Left == b.Top && b.Left == b.Right && b.Left == b.Bottom;
        double radius = Math.Min(r.TopLeft, Math.Min(rect.Width, rect.Height) / 2);

        if (uniform || BorderBrush == null)
        {
            double t = BorderBrush != null ? b.Left : 0;
            var inner = new Rect(t / 2, t / 2, Math.Max(0, rect.Width - t), Math.Max(0, rect.Height - t));
            Pen? pen = t > 0 && BorderBrush != null ? new Pen(BorderBrush, t) : null;
            dc.DrawRoundedRectangle(Background, pen, inner, Math.Max(0, radius - t / 2), Math.Max(0, radius - t / 2));
        }
        else
        {
            dc.DrawRoundedRectangle(Background, null, rect, radius, radius);
            if (b.Left > 0) dc.DrawRectangle(BorderBrush, null, new Rect(0, 0, b.Left, rect.Height));
            if (b.Top > 0) dc.DrawRectangle(BorderBrush, null, new Rect(0, 0, rect.Width, b.Top));
            if (b.Right > 0) dc.DrawRectangle(BorderBrush, null, new Rect(rect.Width - b.Right, 0, b.Right, rect.Height));
            if (b.Bottom > 0) dc.DrawRectangle(BorderBrush, null, new Rect(0, rect.Height - b.Bottom, rect.Width, b.Bottom));
        }
    }
}
}

namespace System.Windows.Controls.Primitives
{
    public class UniformGrid : Grid
    {
        public int Rows { get; set; }
        public int Columns { get; set; }
        public int FirstColumn { get; set; }

        private (int Rows, int Columns) Dimensions()
        {
            int r = Rows, c = Columns;
            if (r <= 0 && c <= 0)
            {
                c = (int)Math.Ceiling(Math.Sqrt(Math.Max(1, Children.Count)));
                r = (int)Math.Ceiling(Children.Count / (double)c);
            }
            else if (c <= 0) c = (int)Math.Ceiling((Children.Count + FirstColumn) / (double)r);
            else if (r <= 0) r = (int)Math.Ceiling((Children.Count + FirstColumn) / (double)c);
            return (Math.Max(1, r), Math.Max(1, c));
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            var (r, c) = Dimensions();
            double w = 0, h = 0;
            foreach (var child in Children)
            {
                child.Measure(new Size(availableSize.Width / c, availableSize.Height / r));
                w = Math.Max(w, child.DesiredSize.Width);
                h = Math.Max(h, child.DesiredSize.Height);
            }
            return new Size(w * c, h * r);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            var (r, c) = Dimensions();
            double w = finalSize.Width / c, h = finalSize.Height / r;
            for (int i = 0; i < Children.Count; i++)
            {
                int n = i + FirstColumn;
                Children[i].Arrange(new Rect(n % c * w, n / c * h, w, h));
            }
            return finalSize;
        }
    }
}
