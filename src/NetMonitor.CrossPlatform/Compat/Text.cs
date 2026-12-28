using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Navigation;

namespace System.Windows.Documents
{

public abstract class TextElement : DependencyObject
{
    public static readonly DependencyProperty ForegroundProperty = UIElement.P("Foreground", typeof(Brush), null, typeof(TextElement));
    public Brush? Foreground { get => Get<Brush?>(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
    public static readonly DependencyProperty FontFamilyProperty = UIElement.P("FontFamily", typeof(FontFamily), null, typeof(TextElement));
    public FontFamily? FontFamily { get => Get<FontFamily?>(FontFamilyProperty); set => SetValue(FontFamilyProperty, value); }
    public static readonly DependencyProperty FontSizeProperty = UIElement.P("FontSize", typeof(double), double.NaN, typeof(TextElement));
    public double FontSize { get => Get<double>(FontSizeProperty); set => SetValue(FontSizeProperty, value); }
    public static readonly DependencyProperty FontWeightProperty = UIElement.P("FontWeight", typeof(FontWeight), FontWeight.Normal, typeof(TextElement));
    public FontWeight FontWeight { get => Get<FontWeight>(FontWeightProperty); set => SetValue(FontWeightProperty, value); }
    public static readonly DependencyProperty FontStyleProperty = UIElement.P("FontStyle", typeof(FontStyle), FontStyle.Normal, typeof(TextElement));
    public FontStyle FontStyle { get => Get<FontStyle>(FontStyleProperty); set => SetValue(FontStyleProperty, value); }
    public string Name { get; set; } = "";
    internal Controls.TextBlock? OwnerText;
    internal virtual void SetOwner(Controls.TextBlock? owner) => OwnerText = owner;
    internal override void OnDependencyChanged(DependencyProperty dp, object? o, object? n)
    {
        base.OnDependencyChanged(dp, o, n);
        OwnerText?.InvalidateMeasure();
        OwnerText?.InvalidateVisual();
    }
}

public abstract class Inline : TextElement
{
    public TextDecorationCollection? TextDecorations { get; set; }
    internal abstract string GetText();
}

public class Run : Inline
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register("Text", typeof(string), typeof(Run), new PropertyMetadata(""));
    public Run() { }
    public Run(string text) { Text = text; }
    public string Text { get => Get<string>(TextProperty) ?? ""; set => SetValue(TextProperty, value); }
    internal override string GetText() => Text;
}

public class LineBreak : Inline
{
    internal override string GetText() => "\n";
}

public class Span : Inline
{
    public InlineCollection Inlines { get; }
    public Span() { Inlines = new InlineCollection(this); }
    public Span(Inline child) : this() { Inlines.Add(child); }
    internal override string GetText() => string.Concat(Inlines.Select(i => i.GetText()));
    internal override void SetOwner(Controls.TextBlock? owner)
    {
        base.SetOwner(owner);
        foreach (var i in Inlines) i.SetOwner(owner);
    }
}

public class Bold : Span { public Bold() { FontWeight = FontWeight.Bold; } public Bold(Inline i) : base(i) { FontWeight = FontWeight.Bold; } }
public class Italic : Span { public Italic() { FontStyle = FontStyle.Italic; } }

public class Hyperlink : Span
{
    public Uri? NavigateUri { get; set; }
    public event RequestNavigateEventHandler? RequestNavigate;
    public event RoutedEventHandler? Click;
    public Hyperlink() { }
    public Hyperlink(Inline child) : base(child) { }
    internal void Activate()
    {
        Click?.Invoke(this, new RoutedEventArgs());
        if (NavigateUri != null) RequestNavigate?.Invoke(this, new RequestNavigateEventArgs(NavigateUri));
    }
}

public sealed class InlineCollection : Collection<Inline>
{
    private readonly object _owner;
    internal InlineCollection(object owner) { _owner = owner; }
    private Controls.TextBlock? TextOwner => _owner as Controls.TextBlock ?? (_owner as TextElement)?.OwnerText;
    protected override void InsertItem(int index, Inline item)
    {
        base.InsertItem(index, item);
        item.SetOwner(TextOwner);
        Changed();
    }
    protected override void RemoveItem(int index) { base.RemoveItem(index); Changed(); }
    protected override void ClearItems() { base.ClearItems(); Changed(); }
    public void Add(string text) => Add(new Run(text));
    private void Changed()
    {
        TextOwner?.InvalidateMeasure();
        TextOwner?.InvalidateVisual();
    }
}

public static class TextElementExtensions { }
}

namespace System.Windows.Navigation
{
    public class RequestNavigateEventArgs : RoutedEventArgs
    {
        public Uri Uri { get; }
        public RequestNavigateEventArgs(Uri uri) { Uri = uri; }
    }
    public delegate void RequestNavigateEventHandler(object sender, RequestNavigateEventArgs e);
}

namespace System.Windows.Controls
{
    public class TextBlock : FrameworkElement
    {
        public static readonly DependencyProperty TextProperty = UIElement.P("Text", typeof(string), "", typeof(TextBlock));
        public string Text { get => Get<string>(TextProperty); set => SetValue(TextProperty, value); }
        public static readonly DependencyProperty ForegroundProperty = UIElement.P("Foreground", typeof(Brush), Brushes.Black, typeof(TextBlock));
        public Brush? Foreground { get => Get<Brush?>(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
        public static readonly DependencyProperty BackgroundProperty = UIElement.P("Background", typeof(Brush), null, typeof(TextBlock));
        public Brush? Background { get => Get<Brush?>(BackgroundProperty); set => SetValue(BackgroundProperty, value); }
        public static readonly DependencyProperty FontFamilyProperty = UIElement.P("FontFamily", typeof(FontFamily), new FontFamily("Segoe UI"), typeof(TextBlock));
        public FontFamily FontFamily { get => Get<FontFamily>(FontFamilyProperty); set => SetValue(FontFamilyProperty, value); }
        public static readonly DependencyProperty FontSizeProperty = UIElement.P("FontSize", typeof(double), 13.0, typeof(TextBlock));
        public double FontSize { get => Get<double>(FontSizeProperty); set => SetValue(FontSizeProperty, value); }
        public static readonly DependencyProperty FontWeightProperty = UIElement.P("FontWeight", typeof(FontWeight), FontWeight.Normal, typeof(TextBlock));
        public FontWeight FontWeight { get => Get<FontWeight>(FontWeightProperty); set => SetValue(FontWeightProperty, value); }
        public static readonly DependencyProperty FontStyleProperty = UIElement.P("FontStyle", typeof(FontStyle), FontStyle.Normal, typeof(TextBlock));
        public FontStyle FontStyle { get => Get<FontStyle>(FontStyleProperty); set => SetValue(FontStyleProperty, value); }
        public static readonly DependencyProperty TextAlignmentProperty = UIElement.P("TextAlignment", typeof(TextAlignment), TextAlignment.Left, typeof(TextBlock));
        public TextAlignment TextAlignment { get => Get<TextAlignment>(TextAlignmentProperty); set => SetValue(TextAlignmentProperty, value); }
        public static readonly DependencyProperty TextTrimmingProperty = UIElement.P("TextTrimming", typeof(TextTrimming), TextTrimming.None, typeof(TextBlock));
        public TextTrimming TextTrimming { get => Get<TextTrimming>(TextTrimmingProperty); set => SetValue(TextTrimmingProperty, value); }
        public static readonly DependencyProperty TextWrappingProperty = UIElement.P("TextWrapping", typeof(TextWrapping), TextWrapping.NoWrap, typeof(TextBlock));
        public TextWrapping TextWrapping { get => Get<TextWrapping>(TextWrappingProperty); set => SetValue(TextWrappingProperty, value); }
        public static readonly DependencyProperty PaddingProperty = UIElement.P("Padding", typeof(Thickness), default(Thickness), typeof(TextBlock));
        public Thickness Padding { get => Get<Thickness>(PaddingProperty); set => SetValue(PaddingProperty, value); }
        public static readonly DependencyProperty LineHeightProperty = UIElement.P("LineHeight", typeof(double), double.NaN, typeof(TextBlock));
        public double LineHeight { get => Get<double>(LineHeightProperty); set => SetValue(LineHeightProperty, value); }
        public static readonly DependencyProperty MaxLinesProperty = UIElement.P("MaxLines", typeof(int), 0, typeof(TextBlock));
        public int MaxLines { get => Get<int>(MaxLinesProperty); set => SetValue(MaxLinesProperty, value); }

        public Documents.InlineCollection Inlines { get; }
        public TextDecorationCollection? TextDecorations { get; set; }

        public TextBlock() { Inlines = new Documents.InlineCollection(this); }
        public TextBlock(Documents.Inline inline) : this() { Inlines.Add(inline); }

        internal string FullText => Inlines.Count > 0 ? string.Concat(Inlines.Select(i => i.GetText())) : Text ?? "";

        private bool IsIconText(string text) =>
            FontFamily?.IsIcon == true || (text.Length > 0 && text.All(c => c >= '\uE000' && c <= '\uF8FF'));

        private FormattedText Format(string text, double width, Documents.Inline? inline = null)
        {
            var family = inline?.FontFamily ?? FontFamily ?? new FontFamily("Segoe UI");
            var size = inline != null && !double.IsNaN(inline.FontSize) ? inline.FontSize : FontSize;
            var weight = inline != null && inline.Has(Documents.TextElement.FontWeightProperty, ValuePriority.Local) ? inline.FontWeight : FontWeight;
            var style = inline != null && inline.Has(Documents.TextElement.FontStyleProperty, ValuePriority.Local) ? inline.FontStyle : FontStyle;
            var brush = inline?.Foreground ?? Foreground ?? Brushes.Black;
            var f = new FormattedText(text, Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface(family, style, weight, FontStretch.Normal), size, brush, 1);
            bool wrap = TextWrapping != TextWrapping.NoWrap;
            if (!double.IsInfinity(width) && (wrap || TextTrimming != TextTrimming.None || TextAlignment != TextAlignment.Left))
                f.MaxTextWidth = Math.Max(0, width);
            if (!wrap && (TextTrimming != TextTrimming.None)) f.MaxLineCount = Math.Max(1, text.Split('\n').Length);
            if (MaxLines > 0) f.MaxLineCount = MaxLines;
            f.Trimming = TextTrimming;
            f.TextAlignment = TextAlignment;
            if (!double.IsNaN(LineHeight)) f.LineHeight = LineHeight;
            return f;
        }

        private IEnumerable<Documents.Inline> Flatten(IEnumerable<Documents.Inline> inlines)
        {
            foreach (var i in inlines)
            {
                if (i is Documents.Span s && i is not Documents.Hyperlink)
                {
                    foreach (var c in Flatten(s.Inlines)) yield return c;
                }
                else yield return i;
            }
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            var p = Padding;
            double width = Math.Max(0, availableSize.Width - p.Horizontal);
            double w = 0, h = 0;
            if (Inlines.Count > 0)
            {
                foreach (var i in Flatten(Inlines))
                {
                    var f = Format(i.GetText(), double.PositiveInfinity, i);
                    f.TextAlignment = TextAlignment.Left;
                    w += f.WidthIncludingTrailingWhitespace;
                    h = Math.Max(h, f.Height);
                }
                if (TextWrapping != TextWrapping.NoWrap && w > width)
                {
                    var f = Format(FullText, width);
                    w = f.Width; h = f.Height;
                }
            }
            else
            {
                var text = Text ?? "";
                if (text.Length > 0)
                {
                    var f = Format(text, width);
                    // Measure using natural width; alignment only affects rendering.
                    f.TextAlignment = TextAlignment.Left;
                    w = f.WidthIncludingTrailingWhitespace;
                    h = f.Height;
                }
            }
            if (!double.IsInfinity(width)) w = Math.Min(w, width);
            return new Size(Math.Ceiling(w * 100) / 100 + p.Horizontal, h + p.Vertical);
        }

        protected override Size ArrangeOverride(Size finalSize) => finalSize;

        protected override void OnRender(DrawingContext dc)
        {
            if (Background != null) dc.DrawRectangle(Background, null, new Rect(RenderSize));
            var p = Padding;
            double width = Math.Max(0, RenderSize.Width - p.Horizontal);
            if (Inlines.Count > 0)
            {
                var flat = Flatten(Inlines).ToList();
                double total = 0;
                var formats = flat.Select(i =>
                {
                    var f = Format(i.GetText(), double.PositiveInfinity, i);
                    f.TextAlignment = TextAlignment.Left;
                    total += f.WidthIncludingTrailingWhitespace;
                    return (Inline: i, Format: f);
                }).ToList();
                if (TextWrapping != TextWrapping.NoWrap && total > width + 0.5)
                {
                    dc.DrawText(Format(FullText, width), new Point(p.Left, p.Top));
                    return;
                }
                double x = p.Left;
                if (TextAlignment == TextAlignment.Center) x += Math.Max(0, (width - total) / 2);
                else if (TextAlignment == TextAlignment.Right) x += Math.Max(0, width - total);
                foreach (var (inline, f) in formats)
                {
                    dc.DrawText(f, new Point(x, p.Top));
                    if (inline is Documents.Hyperlink link)
                    {
                        var brush = link.Foreground ?? Foreground ?? Brushes.Black;
                        dc.DrawLine(new Pen(brush, 1), new Point(x, p.Top + f.Baseline + 1), new Point(x + f.Width, p.Top + f.Baseline + 1));
                    }
                    x += f.WidthIncludingTrailingWhitespace;
                }
                return;
            }
            var text = Text ?? "";
            if (text.Length == 0) return;
            var formatted = Format(text, width + 0.5);
            dc.DrawText(formatted, new Point(p.Left, p.Top));
        }

        internal override void HandleInput(string name, RoutedEventArgs e)
        {
            if (name == "MouseLeftButtonUp")
            {
                foreach (var i in Inlines)
                    if (i is Documents.Hyperlink h)
                    {
                        h.Activate();
                        e.Handled = true;
                        break;
                    }
            }
        }

        internal override void OnAttachedTree()
        {
            base.OnAttachedTree();
            if (Inlines.Any(i => i is Documents.Hyperlink))
                Host.Cursor = Input.Cursors.Hand.ToAvalonia();
        }
    }

    public enum Stretch { None, Fill, Uniform, UniformToFill }

    public class Image : FrameworkElement
    {
        public static readonly DependencyProperty SourceProperty = UIElement.P("Source", typeof(ImageSource), null, typeof(Image));
        public ImageSource? Source { get => Get<ImageSource?>(SourceProperty); set => SetValue(SourceProperty, value); }
        public static readonly DependencyProperty StretchProperty = UIElement.P("Stretch", typeof(Stretch), Stretch.Uniform, typeof(Image));
        public Stretch Stretch { get => Get<Stretch>(StretchProperty); set => SetValue(StretchProperty, value); }

        protected override Size MeasureOverride(Size availableSize)
        {
            var s = Source;
            if (s == null) return new Size();
            double w = s.Width, h = s.Height;
            if (w <= 0 || h <= 0) return new Size();
            double scale = 1;
            if (Stretch == Stretch.Uniform || Stretch == Stretch.UniformToFill)
            {
                if (!double.IsNaN(Width) && !double.IsNaN(Height)) return new Size(Width, Height);
                scale = Math.Min(availableSize.Width / w, availableSize.Height / h);
                if (double.IsInfinity(scale)) scale = 1;
                if (Stretch == Stretch.Uniform && scale > 1 && double.IsNaN(Width) && double.IsNaN(Height)) scale = 1;
            }
            else if (Stretch == Stretch.Fill)
                return new Size(double.IsInfinity(availableSize.Width) ? w : availableSize.Width,
                                double.IsInfinity(availableSize.Height) ? h : availableSize.Height);
            return new Size(w * scale, h * scale);
        }

        protected override Size ArrangeOverride(Size finalSize) => finalSize;

        protected override void OnRender(DrawingContext dc)
        {
            var s = Source;
            if (s == null || s.Width <= 0 || s.Height <= 0) return;
            var rect = new Rect(RenderSize);
            if (Stretch == Stretch.Uniform)
            {
                double scale = Math.Min(rect.Width / s.Width, rect.Height / s.Height);
                double w = s.Width * scale, h = s.Height * scale;
                rect = new Rect((rect.Width - w) / 2, (rect.Height - h) / 2, w, h);
            }
            dc.DrawImage(s, rect);
        }
    }
}

namespace System.Windows.Shapes
{
    public abstract class Shape : FrameworkElement
    {
        public static readonly DependencyProperty FillProperty = UIElement.P("Fill", typeof(Brush), null, typeof(Shape));
        public Brush? Fill { get => Get<Brush?>(FillProperty); set => SetValue(FillProperty, value); }
        public static readonly DependencyProperty StrokeProperty = UIElement.P("Stroke", typeof(Brush), null, typeof(Shape));
        public Brush? Stroke { get => Get<Brush?>(StrokeProperty); set => SetValue(StrokeProperty, value); }
        public static readonly DependencyProperty StrokeThicknessProperty = UIElement.P("StrokeThickness", typeof(double), 1.0, typeof(Shape));
        public double StrokeThickness { get => Get<double>(StrokeThicknessProperty); set => SetValue(StrokeThicknessProperty, value); }
        protected override Size MeasureOverride(Size availableSize) => new Size(StrokeThickness, StrokeThickness);
        protected override Size ArrangeOverride(Size finalSize) => finalSize;
    }

    public class Ellipse : Shape
    {
        protected override void OnRender(DrawingContext dc)
        {
            double t = Stroke != null ? StrokeThickness : 0;
            dc.DrawEllipse(Fill, Stroke != null ? new Pen(Stroke, t) : null,
                new Point(RenderSize.Width / 2, RenderSize.Height / 2),
                Math.Max(0, (RenderSize.Width - t) / 2), Math.Max(0, (RenderSize.Height - t) / 2));
        }
    }

    public class Rectangle : Shape
    {
        public double RadiusX { get; set; }
        public double RadiusY { get; set; }
        protected override void OnRender(DrawingContext dc)
        {
            double t = Stroke != null ? StrokeThickness : 0;
            dc.DrawRoundedRectangle(Fill, Stroke != null ? new Pen(Stroke, t) : null,
                new Rect(t / 2, t / 2, Math.Max(0, RenderSize.Width - t), Math.Max(0, RenderSize.Height - t)), RadiusX, RadiusY);
        }
    }

    public class Path : Shape
    {
        public static readonly DependencyProperty DataProperty = UIElement.P("Data", typeof(Geometry), null, typeof(Path));
        public Geometry? Data { get => Get<Geometry?>(DataProperty); set => SetValue(DataProperty, value); }
        protected override Size MeasureOverride(Size availableSize)
        {
            if (Data == null) return new Size();
            var b = Data.Bounds;
            return new Size(Math.Max(0, b.Right), Math.Max(0, b.Bottom));
        }
        protected override void OnRender(DrawingContext dc)
        {
            if (Data != null) dc.DrawGeometry(Fill, Stroke != null ? new Pen(Stroke, StrokeThickness) : null, Data);
        }
    }
}
