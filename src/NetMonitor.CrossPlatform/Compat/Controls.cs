using System.Windows.Input;
using System.Windows.Media;

namespace System.Windows.Controls;

public class Control : FrameworkElement
{
    public static readonly DependencyProperty BackgroundProperty = P("Background", typeof(Brush), null, typeof(Control));
    public Brush? Background { get => Get<Brush?>(BackgroundProperty); set => SetValue(BackgroundProperty, value); }
    public static readonly DependencyProperty BorderBrushProperty = P("BorderBrush", typeof(Brush), null, typeof(Control));
    public Brush? BorderBrush { get => Get<Brush?>(BorderBrushProperty); set => SetValue(BorderBrushProperty, value); }
    public static readonly DependencyProperty ForegroundProperty = P("Foreground", typeof(Brush), Brushes.Black, typeof(Control));
    public Brush? Foreground { get => Get<Brush?>(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
    public static readonly DependencyProperty BorderThicknessProperty = P("BorderThickness", typeof(Thickness), default(Thickness), typeof(Control));
    public Thickness BorderThickness { get => Get<Thickness>(BorderThicknessProperty); set => SetValue(BorderThicknessProperty, value); }
    public static readonly DependencyProperty PaddingProperty = P("Padding", typeof(Thickness), default(Thickness), typeof(Control));
    public Thickness Padding { get => Get<Thickness>(PaddingProperty); set => SetValue(PaddingProperty, value); }
    public static readonly DependencyProperty FontFamilyProperty = P("FontFamily", typeof(FontFamily), new FontFamily("Segoe UI"), typeof(Control));
    public FontFamily FontFamily { get => Get<FontFamily>(FontFamilyProperty); set => SetValue(FontFamilyProperty, value); }
    public static readonly DependencyProperty FontSizeProperty = P("FontSize", typeof(double), 13.0, typeof(Control));
    public double FontSize { get => Get<double>(FontSizeProperty); set => SetValue(FontSizeProperty, value); }
    public static readonly DependencyProperty FontWeightProperty = P("FontWeight", typeof(FontWeight), FontWeight.Normal, typeof(Control));
    public FontWeight FontWeight { get => Get<FontWeight>(FontWeightProperty); set => SetValue(FontWeightProperty, value); }
    public static readonly DependencyProperty FontStyleProperty = P("FontStyle", typeof(FontStyle), FontStyle.Normal, typeof(Control));
    public FontStyle FontStyle { get => Get<FontStyle>(FontStyleProperty); set => SetValue(FontStyleProperty, value); }
    public static readonly DependencyProperty HorizontalContentAlignmentProperty = P("HorizontalContentAlignment", typeof(HorizontalAlignment), HorizontalAlignment.Left, typeof(Control));
    public HorizontalAlignment HorizontalContentAlignment { get => Get<HorizontalAlignment>(HorizontalContentAlignmentProperty); set => SetValue(HorizontalContentAlignmentProperty, value); }
    public static readonly DependencyProperty VerticalContentAlignmentProperty = P("VerticalContentAlignment", typeof(VerticalAlignment), VerticalAlignment.Top, typeof(Control));
    public VerticalAlignment VerticalContentAlignment { get => Get<VerticalAlignment>(VerticalContentAlignmentProperty); set => SetValue(VerticalContentAlignmentProperty, value); }
    public static readonly DependencyProperty TemplateProperty = P("Template", typeof(ControlTemplate), null, typeof(Control));
    public ControlTemplate? Template { get => Get<ControlTemplate?>(TemplateProperty); set => SetValue(TemplateProperty, value); }
    public static readonly DependencyProperty IsTabStopProperty = P("IsTabStop", typeof(bool), true, typeof(Control));
    public bool IsTabStop { get => Get<bool>(IsTabStopProperty); set => SetValue(IsTabStopProperty, value); }

    internal ControlTemplate? ActiveTemplate;
    internal Dictionary<string, object>? TemplateNames;
    private FrameworkElement? _templateRoot;

    public Control()
    {
        Focusable = false;
    }

    internal override void OnEnsureInitialized()
    {
        ApplyTemplate();
    }

    public bool ApplyTemplate()
    {
        var template = Template ?? DefaultTemplate();
        if (ReferenceEquals(template, ActiveTemplate) && (_templateRoot != null || template == null))
            return false;
        if (template == null && ActiveTemplate == null)
        {
            UpdateDefaultContent();
            return false;
        }
        if (_templateRoot != null) RemoveVisual(_templateRoot);
        _templateRoot = null;
        ActiveTemplate = template;
        TemplateNames = null;
        if (template != null)
        {
            var scope = template.Scope?.Child() ?? new XamlScope();
            scope.TemplatedParent = this;
            scope.InTemplate = true;
            _templateRoot = template.Root != null
                ? XamlLoader.Create(template.Root, scope) as FrameworkElement
                : template.LoadContent();
            TemplateNames = scope.Names;
            if (_templateRoot != null)
            {
                SetTemplateParent(_templateRoot);
                SetSingleVisual(_templateRoot);
            }
            OnApplyTemplate();
            ApplyTriggers();
        }
        else UpdateDefaultContent();
        InvalidateMeasure();
        return true;
    }

    private void SetTemplateParent(UIElement e)
    {
        if (e.TemplatedParent == null) e.TemplatedParent = this;
        foreach (var c in e.VisualChildren) SetTemplateParent(c);
    }

    public virtual void OnApplyTemplate() { }
    internal virtual ControlTemplate? DefaultTemplate() => null;
    internal virtual void UpdateDefaultContent() { }

    public object? GetTemplateChild(string name) =>
        TemplateNames != null && TemplateNames.TryGetValue(name, out var v) ? v : null;

    internal override void PropertyChangedInternal(DependencyProperty dp, object? oldValue, object? newValue)
    {
        base.PropertyChangedInternal(dp, oldValue, newValue);
        if (dp == TemplateProperty)
        {
            ActiveTemplate = null;
            ApplyTemplate();
        }
        if (_templateRoot != null)
            RefreshTemplateLinks(_templateRoot, dp);
    }

    private void RefreshTemplateLinks(UIElement e, DependencyProperty dp)
    {
        if (e is FrameworkElement f)
        {
            if (f.TemplateLinks != null && ReferenceEquals(f.TemplatedParent, this))
                foreach (var link in f.TemplateLinks.ToArray()) f.Refresh(link);
        }
        foreach (var c in e.VisualChildren.ToArray()) RefreshTemplateLinks(c, dp);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double w = 0, h = 0;
        foreach (var c in VisualChildren)
        {
            c.Measure(availableSize);
            w = Math.Max(w, c.DesiredSize.Width);
            h = Math.Max(h, c.DesiredSize.Height);
        }
        return new Size(w, h);
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (ActiveTemplate == null)
        {
            if (Background != null || (BorderBrush != null && BorderThickness.Horizontal + BorderThickness.Vertical > 0))
            {
                var b = BorderThickness;
                dc.DrawRectangle(Background, null, new Rect(RenderSize));
                if (BorderBrush != null)
                {
                    if (b.Left > 0) dc.DrawRectangle(BorderBrush, null, new Rect(0, 0, b.Left, RenderSize.Height));
                    if (b.Top > 0) dc.DrawRectangle(BorderBrush, null, new Rect(0, 0, RenderSize.Width, b.Top));
                    if (b.Right > 0) dc.DrawRectangle(BorderBrush, null, new Rect(RenderSize.Width - b.Right, 0, b.Right, RenderSize.Height));
                    if (b.Bottom > 0) dc.DrawRectangle(BorderBrush, null, new Rect(0, RenderSize.Height - b.Bottom, RenderSize.Width, b.Bottom));
                }
            }
        }
    }
}

public class ContentControl : Control
{
    public static readonly DependencyProperty ContentProperty = P("Content", typeof(object), null, typeof(ContentControl));
    public static readonly DependencyProperty ContentTemplateProperty = P("ContentTemplate", typeof(DataTemplate), null, typeof(ContentControl));

    public object? Content { get => GetValue(ContentProperty); set => SetValue(ContentProperty, value); }
    public DataTemplate? ContentTemplate { get => Get<DataTemplate?>(ContentTemplateProperty); set => SetValue(ContentTemplateProperty, value); }
    public bool HasContent => Content != null;

    private ContentPresenter? _defaultPresenter;

    internal override void UpdateDefaultContent()
    {
        if (ActiveTemplate != null) return;
        if (_defaultPresenter == null)
        {
            _defaultPresenter = new ContentPresenter();
            _defaultPresenter.OwnerControl = this;
        }
        _defaultPresenter.ContentTemplate = ContentTemplate;
        _defaultPresenter.Content = Content;
        if (!VisualChildren.Contains(_defaultPresenter)) SetSingleVisual(_defaultPresenter);
    }

    internal override void PropertyChangedInternal(DependencyProperty dp, object? oldValue, object? newValue)
    {
        base.PropertyChangedInternal(dp, oldValue, newValue);
        if (dp == ContentProperty || dp == ContentTemplateProperty)
        {
            if (ActiveTemplate == null) UpdateDefaultContent();
            else
            {
                foreach (var p in FindPresenters(this))
                    if (ReferenceEquals(p.TemplatedParent, this)) p.RefreshOwnerContent();
            }
            if (dp == ContentProperty) OnContentChanged(oldValue, newValue);
        }
    }

    internal static IEnumerable<ContentPresenter> FindPresenters(UIElement root)
    {
        foreach (var c in root.VisualChildren.ToArray())
        {
            if (c is ContentPresenter p) yield return p;
            else foreach (var x in FindPresenters(c)) yield return x;
        }
    }

    protected virtual void OnContentChanged(object? oldContent, object? newContent) { }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (ActiveTemplate != null) return base.MeasureOverride(availableSize);
        var p = Padding; var b = BorderThickness;
        double w = p.Horizontal + b.Horizontal, h = p.Vertical + b.Vertical;
        if (_defaultPresenter == null) return new Size(w, h);
        _defaultPresenter.Measure(new Size(Math.Max(0, availableSize.Width - w), Math.Max(0, availableSize.Height - h)));
        return new Size(_defaultPresenter.DesiredSize.Width + w, _defaultPresenter.DesiredSize.Height + h);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (ActiveTemplate != null) return base.ArrangeOverride(finalSize);
        var p = Padding; var b = BorderThickness;
        double x = p.Left + b.Left, y = p.Top + b.Top;
        _defaultPresenter?.Arrange(new Rect(x, y,
            Math.Max(0, finalSize.Width - p.Horizontal - b.Horizontal),
            Math.Max(0, finalSize.Height - p.Vertical - b.Vertical)));
        return finalSize;
    }
}

public class UserControl : ContentControl
{
    public UserControl()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
    }
}

public class ContentPresenter : FrameworkElement
{
    public static readonly DependencyProperty ContentProperty = P("Content", typeof(object), null, typeof(ContentPresenter));
    public static readonly DependencyProperty ContentTemplateProperty = P("ContentTemplate", typeof(DataTemplate), null, typeof(ContentPresenter));
    public static readonly DependencyProperty FontSizeProperty = P("FontSize", typeof(double), 13.0, typeof(ContentPresenter));
    public static readonly DependencyProperty ForegroundProperty = P("Foreground", typeof(Brush), Brushes.Black, typeof(ContentPresenter));

    public object? Content { get => GetValue(ContentProperty); set => SetValue(ContentProperty, value); }
    public DataTemplate? ContentTemplate { get => Get<DataTemplate?>(ContentTemplateProperty); set => SetValue(ContentTemplateProperty, value); }
    public double FontSize { get => Get<double>(FontSizeProperty); set => SetValue(FontSizeProperty, value); }
    public Brush? Foreground { get => Get<Brush?>(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
    public string? ContentSource { get; set; }
    public bool RecognizesAccessKey { get; set; }
    internal ContentControl? OwnerControl;

    private object? _shown;
    private DataTemplate? _shownTemplate;
    private bool _built;

    internal override void OnEnsureInitialized()
    {
        if (OwnerControl == null && TemplatedParent != null &&
            !Has(ContentProperty, ValuePriority.Local) &&
            !Has(ContentProperty, ValuePriority.Template) &&
            !Has(ContentProperty, ValuePriority.Style))
            RefreshOwnerContent();
        else Build();
    }

    internal override void OnAttachedTree()
    {
        if (TemplatedParent != null && OwnerControl == null) RefreshOwnerContent();
        else if (_built && _shownTemplate == null && ImplicitTemplate(_shown) is { } implicitTemplate)
            Show(_shown, implicitTemplate);
        base.OnAttachedTree();
    }

    internal void RefreshOwnerContent()
    {
        var owner = TemplatedParent;
        if (owner == null) return;
        if (Has(ContentProperty, ValuePriority.Local) || Has(ContentProperty, ValuePriority.Template))
        {
            Build();
            return;
        }
        var source = ContentSource ?? "Content";
        var content = PropertyAccess.Get(owner, source);
        DataTemplate? template = ContentTemplate;
        if (template == null)
        {
            var tp = source == "Content" ? "ContentTemplate" : source + "Template";
            template = XamlTypes.Property(owner.GetType(), tp)?.GetValue(owner) as DataTemplate;
        }
        Show(content, template);
    }

    internal override void PropertyChangedInternal(DependencyProperty dp, object? oldValue, object? newValue)
    {
        base.PropertyChangedInternal(dp, oldValue, newValue);
        if (dp == ContentProperty || dp == ContentTemplateProperty) Build();
    }

    private void Build() => Show(Content, ContentTemplate);

    private DataTemplate? ImplicitTemplate(object? content)
    {
        if (content == null || content is UIElement || content is string)
            return null;
        for (var t = content.GetType(); t != null && t != typeof(object); t = t.BaseType)
            if (TryFindResource(t) is DataTemplate found) return found;
        return null;
    }

    private void Show(object? content, DataTemplate? template)
    {
        template ??= ImplicitTemplate(content);
        if (_built && ReferenceEquals(content, _shown) && ReferenceEquals(template, _shownTemplate)) return;
        if (_built && content is string && Equals(content, _shown) && ReferenceEquals(template, _shownTemplate)) return;
        _built = true;
        _shown = content;
        _shownTemplate = template;

        if (content is UIElement element)
        {
            SetSingleVisual(element);
            return;
        }
        SetSingleVisual(null);
        if (content == null) return;

        if (template != null)
        {
            var scope = template.Scope?.Child() ?? new XamlScope();
            scope.InTemplate = true;
            FrameworkElement? root;
            if (template.Root != null) root = XamlLoader.Create(template.Root, scope) as FrameworkElement;
            else root = template.LoadContent();
            if (root != null)
            {
                root.DataContext = content;
                if (template.Triggers.Count > 0)
                {
                    root.DataTriggers = template.Triggers;
                    root.DataTriggerNames = scope.Names;
                    root.ApplyTriggers();
                }
                SetSingleVisual(root);
            }
            return;
        }

        var text = content.ToString() ?? "";
        if (RecognizesAccessKey) text = text.Replace("__", "\u0001").Replace("_", "").Replace("\u0001", "_");
        SetSingleVisual(new TextBlock { Text = text });
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (OwnerControl != null && VisualChildren.Count > 0)
        {
            var c = VisualChildren[0];
            c.Measure(availableSize);
            return c.DesiredSize;
        }
        return base.MeasureOverride(availableSize);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (OwnerControl != null && VisualChildren.Count > 0)
        {
            var c = VisualChildren[0];
            // The default WPF ContentControl template stretches its content.
            if (OwnerControl.GetType() == typeof(ContentControl) || OwnerControl is UserControl)
            {
                c.Arrange(new Rect(finalSize));
                return finalSize;
            }
            double w = finalSize.Width, h = finalSize.Height, x = 0, y = 0;
            switch (OwnerControl.HorizontalContentAlignment)
            {
                case HorizontalAlignment.Left: w = Math.Min(w, c.DesiredSize.Width); break;
                case HorizontalAlignment.Center: w = Math.Min(w, c.DesiredSize.Width); x = (finalSize.Width - w) / 2; break;
                case HorizontalAlignment.Right: w = Math.Min(w, c.DesiredSize.Width); x = finalSize.Width - w; break;
            }
            switch (OwnerControl.VerticalContentAlignment)
            {
                case VerticalAlignment.Top: h = Math.Min(h, c.DesiredSize.Height); break;
                case VerticalAlignment.Center: h = Math.Min(h, c.DesiredSize.Height); y = (finalSize.Height - h) / 2; break;
                case VerticalAlignment.Bottom: h = Math.Min(h, c.DesiredSize.Height); y = finalSize.Height - h; break;
            }
            c.Arrange(new Rect(x, y, w, h));
            return finalSize;
        }
        return base.ArrangeOverride(finalSize);
    }
}
