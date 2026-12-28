using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Windows.Media;
using System.Xml.Linq;

namespace System.Windows;

public class ResourceDictionary : IDictionary<object, object>
{
    private readonly Dictionary<object, object> _items = new();
    private Uri? _source;
    public ObservableCollection<ResourceDictionary> MergedDictionaries { get; } = new();

    public ResourceDictionary()
    {
        MergedDictionaries.CollectionChanged += (_, _) => ResourcesChanged.Notify();
    }

    public Uri? Source
    {
        get => _source;
        set
        {
            _source = value;
            if (value != null)
            {
                var loaded = XamlLoader.LoadResourceDictionary(value.OriginalString);
                foreach (var kv in loaded._items) _items[kv.Key] = kv.Value;
                foreach (var m in loaded.MergedDictionaries) MergedDictionaries.Add(m);
            }
        }
    }

    internal bool TryGet(object key, out object value)
    {
        if (_items.TryGetValue(key, out value!)) return true;
        for (int i = MergedDictionaries.Count - 1; i >= 0; i--)
            if (MergedDictionaries[i].TryGet(key, out value)) return true;
        value = null!;
        return false;
    }

    public object this[object key]
    {
        get => TryGet(key, out var v) ? v : null!;
        set { _items[key] = value; ResourcesChanged.Notify(); }
    }
    public ICollection<object> Keys => _items.Keys;
    public ICollection<object> Values => _items.Values;
    public int Count => _items.Count;
    public bool IsReadOnly => false;
    public void Add(object key, object value) { _items[key] = value; }
    public void Add(KeyValuePair<object, object> item) => Add(item.Key, item.Value);
    public void Clear() { _items.Clear(); ResourcesChanged.Notify(); }
    public bool Contains(KeyValuePair<object, object> item) => _items.ContainsKey(item.Key);
    public bool Contains(object key) => TryGet(key, out _);
    public bool ContainsKey(object key) => TryGet(key, out _);
    public void CopyTo(KeyValuePair<object, object>[] array, int arrayIndex) => ((ICollection<KeyValuePair<object, object>>)_items).CopyTo(array, arrayIndex);
    public bool Remove(object key) => _items.Remove(key);
    public bool Remove(KeyValuePair<object, object> item) => _items.Remove(item.Key);
    public bool TryGetValue(object key, out object value) => TryGet(key, out value);
    public IEnumerator<KeyValuePair<object, object>> GetEnumerator() => _items.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

internal static class ResourcesChanged
{
    private static readonly List<WeakReference<UIElement>> Elements = new();
    private static bool _pending;

    public static void Register(UIElement e)
    {
        Elements.Add(new WeakReference<UIElement>(e));
        if (Elements.Count > 20000 && Elements.Count % 1000 == 0)
            Elements.RemoveAll(w => !w.TryGetTarget(out _));
    }

    public static void Notify()
    {
        if (_pending) return;
        _pending = true;
        Threading.Dispatcher.CurrentDispatcher.BeginInvoke(() =>
        {
            _pending = false;
            Elements.RemoveAll(w => !w.TryGetTarget(out _));
            foreach (var w in Elements.ToArray())
            {
                if (!w.TryGetTarget(out var e)) continue;
                if (e.Slots != null)
                {
                    foreach (var kv in e.Slots.ToArray())
                    {
                        for (int i = 0; i < kv.Value.Count; i++)
                        {
                            if (kv.Value.Values[i] is DynamicResourceValue)
                            {
                                e.Refresh(kv.Key);
                                break;
                            }
                        }
                    }
                }
                e.UpdateTriggers();
                e.InvalidateVisual();
            }
        });
    }
}

internal sealed class DynamicResourceValue : DeferredValue
{
    public object Key { get; }
    public DynamicResourceValue(object key) { Key = key; }
    public override object? Evaluate(DependencyObject target, DependencyProperty dp)
    {
        object? value = target is FrameworkElement f ? f.TryFindResource(Key) : Application.Current?.TryFindResource(Key);
        if (value == null) return DependencyObject.UnsetValue;
        return ConvertValue.To(value, dp.PropertyType);
    }
    public override void Attach(DependencyObject target, DependencyProperty dp)
    {
        if (target is UIElement e) ResourcesChanged.Register(e);
    }
}

public sealed class Setter
{
    public object? Property { get; set; }
    public object? Value { get; set; }
    public string? TargetName { get; set; }
    public Setter() { }
    public Setter(DependencyProperty property, object? value) { Property = property; Value = value; }
    internal string PropertyName => Property?.ToString() ?? "";
}

public abstract class TriggerBase
{
    public Collection<Setter> Setters { get; } = new();
    internal abstract bool Matches(FrameworkElement owner);
}

public sealed class Trigger : TriggerBase
{
    public object? Property { get; set; }
    public object? Value { get; set; }
    public string? SourceName { get; set; }
    internal override bool Matches(FrameworkElement owner)
    {
        var name = Property?.ToString() ?? "";
        var actual = PropertyAccess.Get(owner, name);
        return ConvertValue.Matches(actual, Value);
    }
}

public sealed class DataTrigger : TriggerBase
{
    public Data.Binding? Binding { get; set; }
    public object? Value { get; set; }
    internal override bool Matches(FrameworkElement owner)
    {
        if (Binding == null) return false;
        var v = Binding.Evaluate(owner, null);
        return ConvertValue.Matches(v, Value);
    }
}

public sealed class Style
{
    public Type? TargetType { get; set; }
    public Style? BasedOn { get; set; }
    public Collection<Setter> Setters { get; } = new();
    public Collection<TriggerBase> Triggers { get; } = new();
    public ResourceDictionary Resources { get; } = new();
    public Style() { }
    public Style(Type targetType) { TargetType = targetType; }
    public Style(Type targetType, Style basedOn) { TargetType = targetType; BasedOn = basedOn; }

    internal IEnumerable<Setter> AllSetters()
    {
        if (BasedOn != null) foreach (var s in BasedOn.AllSetters()) yield return s;
        foreach (var s in Setters) yield return s;
    }
    internal IEnumerable<TriggerBase> AllTriggers()
    {
        if (BasedOn != null) foreach (var s in BasedOn.AllTriggers()) yield return s;
        foreach (var s in Triggers) yield return s;
    }
}

public abstract class FrameworkTemplate
{
    internal XElement? Root { get; set; }
    internal XamlScope? Scope { get; set; }
    internal Func<FrameworkElement>? Factory { get; set; }

    public virtual FrameworkElement? LoadContent()
    {
        if (Root == null) return Factory?.Invoke();
        var scope = Scope!.Child();
        scope.InTemplate = true;
        return XamlLoader.Create(Root, scope) as FrameworkElement;
    }
}

public sealed class ControlTemplate : FrameworkTemplate
{
    public Type? TargetType { get; set; }
    public Collection<TriggerBase> Triggers { get; } = new();
    public ControlTemplate() { }
    public ControlTemplate(Type targetType) { TargetType = targetType; }
}

public sealed class DataTemplate : FrameworkTemplate
{
    public object? DataType { get; set; }
    public Collection<TriggerBase> Triggers { get; } = new();
    public DataTemplate() { }
    public DataTemplate(Func<FrameworkElement> factory) { Factory = factory; }
}

public sealed class ItemsPanelTemplate : FrameworkTemplate { }

public class SizeChangedEventArgs : RoutedEventArgs
{
    public Size PreviousSize { get; }
    public Size NewSize { get; }
    public bool WidthChanged => PreviousSize.Width != NewSize.Width;
    public bool HeightChanged => PreviousSize.Height != NewSize.Height;
    public SizeChangedEventArgs(Size previous, Size next) { PreviousSize = previous; NewSize = next; }
}
public delegate void SizeChangedEventHandler(object sender, SizeChangedEventArgs e);

public class FrameworkElement : UIElement
{
    public static readonly DependencyProperty WidthProperty = P("Width", typeof(double), double.NaN, typeof(FrameworkElement));
    public static readonly DependencyProperty HeightProperty = P("Height", typeof(double), double.NaN, typeof(FrameworkElement));
    public static readonly DependencyProperty MinWidthProperty = P("MinWidth", typeof(double), 0.0, typeof(FrameworkElement));
    public static readonly DependencyProperty MinHeightProperty = P("MinHeight", typeof(double), 0.0, typeof(FrameworkElement));
    public static readonly DependencyProperty MaxWidthProperty = P("MaxWidth", typeof(double), double.PositiveInfinity, typeof(FrameworkElement));
    public static readonly DependencyProperty MaxHeightProperty = P("MaxHeight", typeof(double), double.PositiveInfinity, typeof(FrameworkElement));
    public static readonly DependencyProperty MarginProperty = P("Margin", typeof(Thickness), new Thickness(), typeof(FrameworkElement));
    public static readonly DependencyProperty HorizontalAlignmentProperty = P("HorizontalAlignment", typeof(HorizontalAlignment), HorizontalAlignment.Stretch, typeof(FrameworkElement));
    public static readonly DependencyProperty VerticalAlignmentProperty = P("VerticalAlignment", typeof(VerticalAlignment), VerticalAlignment.Stretch, typeof(FrameworkElement));
    public static readonly DependencyProperty StyleProperty = P("Style", typeof(Style), null, typeof(FrameworkElement));
    public static readonly DependencyProperty TagProperty = P("Tag", typeof(object), null, typeof(FrameworkElement));
    public static readonly DependencyProperty DataContextProperty = P("DataContext", typeof(object), null, typeof(FrameworkElement));
    public static readonly DependencyProperty ToolTipProperty = P("ToolTip", typeof(object), null, typeof(FrameworkElement));
    public static readonly DependencyProperty CursorProperty = P("Cursor", typeof(Input.Cursor), null, typeof(FrameworkElement));
    public static readonly DependencyProperty ContextMenuProperty = P("ContextMenu", typeof(Controls.ContextMenu), null, typeof(FrameworkElement));
    public static readonly DependencyProperty ActualWidthProperty = P("ActualWidth", typeof(double), 0.0, typeof(FrameworkElement));
    public static readonly DependencyProperty ActualHeightProperty = P("ActualHeight", typeof(double), 0.0, typeof(FrameworkElement));

    public double Width { get => Get<double>(WidthProperty); set => SetValue(WidthProperty, value); }
    public double Height { get => Get<double>(HeightProperty); set => SetValue(HeightProperty, value); }
    public double MinWidth { get => Get<double>(MinWidthProperty); set => SetValue(MinWidthProperty, value); }
    public double MinHeight { get => Get<double>(MinHeightProperty); set => SetValue(MinHeightProperty, value); }
    public double MaxWidth { get => Get<double>(MaxWidthProperty); set => SetValue(MaxWidthProperty, value); }
    public double MaxHeight { get => Get<double>(MaxHeightProperty); set => SetValue(MaxHeightProperty, value); }
    public Thickness Margin { get => Get<Thickness>(MarginProperty); set => SetValue(MarginProperty, value); }
    public HorizontalAlignment HorizontalAlignment { get => Get<HorizontalAlignment>(HorizontalAlignmentProperty); set => SetValue(HorizontalAlignmentProperty, value); }
    public VerticalAlignment VerticalAlignment { get => Get<VerticalAlignment>(VerticalAlignmentProperty); set => SetValue(VerticalAlignmentProperty, value); }
    public Style? Style { get => Get<Style?>(StyleProperty); set => SetValue(StyleProperty, value); }
    public object? Tag { get => GetValue(TagProperty); set => SetValue(TagProperty, value); }
    public object? DataContext { get => GetValue(DataContextProperty); set => SetValue(DataContextProperty, value); }
    public object? ToolTip { get => GetValue(ToolTipProperty); set => SetValue(ToolTipProperty, value); }
    public Input.Cursor? Cursor { get => Get<Input.Cursor?>(CursorProperty); set => SetValue(CursorProperty, value); }
    public Controls.ContextMenu? ContextMenu { get => Get<Controls.ContextMenu?>(ContextMenuProperty); set => SetValue(ContextMenuProperty, value); }
    public string Name { get; set; } = "";
    public bool UseLayoutRounding { get; set; }
    public double ActualWidth => RenderSize.Width;
    public double ActualHeight => RenderSize.Height;
    public bool IsLoaded => IsLoadedInternal;
    public bool IsInitialized => _initialized;
    public DependencyObject? Parent => VisualParent;
    public FrameworkElement? TemplateParent => TemplatedParent;

    private ResourceDictionary? _resources;
    public ResourceDictionary Resources { get => _resources ??= new ResourceDictionary(); set => _resources = value; }
    internal ResourceDictionary? LocalResources => _resources;
    internal Dictionary<string, object>? NameScope;

    private bool _initialized;
    private Style? _appliedStyle;

    public event RoutedEventHandler Loaded { add => AddEvent("Loaded", value); remove => RemoveEvent("Loaded", value); }
    public event RoutedEventHandler Unloaded { add => AddEvent("Unloaded", value); remove => RemoveEvent("Unloaded", value); }
    public event SizeChangedEventHandler SizeChanged { add => AddEvent("SizeChanged", value); remove => RemoveEvent("SizeChanged", value); }

    internal void RaiseSizeChanged(Size oldSize, Size newSize)
    {
        RaiseDirect("SizeChanged", new SizeChangedEventArgs(oldSize, newSize));
        NotifyBindings();
    }

    internal double ConstrainWidth(double w)
    {
        if (!double.IsNaN(Width)) w = Width;
        return Math.Max(0, Math.Max(MinWidth, Math.Min(MaxWidth, w)));
    }
    internal double ConstrainHeight(double h)
    {
        if (!double.IsNaN(Height)) h = Height;
        return Math.Max(0, Math.Max(MinHeight, Math.Min(MaxHeight, h)));
    }

    internal override object? GetDefault(DependencyProperty dp)
    {
        if (IsInherited(dp.Name))
        {
            if (VisualParent is FrameworkElement p) return p.GetValue(dp);
            if (TemplatedParent != null && !ReferenceEquals(TemplatedParent, VisualParent)) return TemplatedParent.GetValue(dp);
            return dp.DefaultFor(GetType());
        }
        return base.GetDefault(dp);
    }

    internal void EnsureInitialized()
    {
        if (!_initialized)
        {
            _initialized = true;
            ApplyStyle();
        }
        else if (_appliedStyle == null && Style == null)
        {
            var implicitStyle = FindImplicitStyle();
            if (implicitStyle != null) ApplyStyle();
        }
        OnEnsureInitialized();
    }

    internal virtual void OnEnsureInitialized() { }

    private Style? FindImplicitStyle()
    {
        // Implicit styles apply to the exact type in WPF. Also allow derived custom controls to use base styles
        // only when the derived type is a standard control.
        for (var t = GetType(); t != null && t != typeof(FrameworkElement); t = t.BaseType)
        {
            if (TryFindResource(t) is Style s) return s;
            if (t.Namespace?.StartsWith("System.Windows", StringComparison.Ordinal) == true && t != GetType()) break;
        }
        return null;
    }

    internal void ApplyStyle()
    {
        var style = Style ?? FindImplicitStyle();
        if (ReferenceEquals(style, _appliedStyle) && _appliedStyle != null) return;
        if (Slots != null)
        {
            foreach (var dp in Slots.Keys.ToArray())
            {
                Remove(dp, ValuePriority.Style);
                Remove(dp, ValuePriority.StyleTrigger);
            }
        }
        _appliedStyle = style;
        if (style != null)
        {
            foreach (var setter in style.AllSetters())
                PropertyAccess.Set(this, setter.PropertyName, setter.Value, ValuePriority.Style);
        }
        ApplyTriggers();
    }

    internal override void PropertyChangedInternal(DependencyProperty dp, object? oldValue, object? newValue)
    {
        if (dp == StyleProperty)
        {
            _initialized = true;
            ApplyStyle();
        }
        if (dp == DataContextProperty)
            RefreshDataContext();
        NotifyBindings();
    }

    internal void RefreshDataContext()
    {
        RefreshBindings();
        foreach (var c in VisualChildren.ToArray())
        {
            if (!c.Has(DataContextProperty, ValuePriority.Local))
                (c as FrameworkElement)?.RefreshDataContext();
        }
    }

    internal List<DependencyProperty>? TemplateLinks;
    internal List<Data.BindingExpression>? Bindings;

    internal void AddBinding(Data.BindingExpression b)
    {
        Bindings ??= new();
        Bindings.Add(b);
    }

    internal void RefreshBindings()
    {
        if (Bindings == null) return;
        foreach (var b in Bindings.ToArray()) b.UpdateTarget();
    }

    private bool _notifying;
    internal void NotifyBindings()
    {
        if (_notifying) return;
        _notifying = true;
        try
        {
            if (DependentBindings != null)
                foreach (var b in DependentBindings.ToArray()) b.UpdateTarget();
        }
        finally { _notifying = false; }
    }

    internal List<Data.BindingExpression>? DependentBindings;

    internal void ApplyTriggers()
    {
        if (_appliedStyle != null)
            ApplyTriggerSet(this, _appliedStyle.AllTriggers(), null, ValuePriority.StyleTrigger);
        if (this is Controls.Control control && control.ActiveTemplate is { } template)
            ApplyTriggerSet(this, template.Triggers, control.TemplateNames, ValuePriority.TemplateTrigger);
        if (DataTriggers != null)
            ApplyTriggerSet(this, DataTriggers, DataTriggerNames, ValuePriority.TemplateTrigger);
    }

    internal Collection<TriggerBase>? DataTriggers;
    internal Dictionary<string, object>? DataTriggerNames;

    private static void ApplyTriggerSet(FrameworkElement owner, IEnumerable<TriggerBase> triggers, Dictionary<string, object>? names, ValuePriority priority)
    {
        Dictionary<(DependencyObject, string), Setter>? active = null;
        List<(DependencyObject Target, Setter Setter)>? all = null;
        foreach (var trigger in triggers)
        {
            bool match = trigger.Matches(owner);
            foreach (var setter in trigger.Setters)
            {
                DependencyObject? target = owner;
                if (!string.IsNullOrEmpty(setter.TargetName))
                {
                    target = null;
                    if (names != null && names.TryGetValue(setter.TargetName, out var found))
                        target = found as DependencyObject;
                }
                if (target == null) continue;
                all ??= new();
                all.Add((target, setter));
                if (match)
                {
                    active ??= new();
                    active[(target, setter.PropertyName)] = setter;
                }
            }
        }
        if (all == null) return;
        foreach (var (target, setter) in all)
        {
            if (active != null && active.TryGetValue((target, setter.PropertyName), out var chosen))
            {
                if (ReferenceEquals(chosen, setter))
                    PropertyAccess.Set(target, setter.PropertyName, setter.Value, priority);
            }
            else PropertyAccess.Clear(target, setter.PropertyName, priority);
        }
    }

    public object FindResource(object key) =>
        TryFindResource(key) ?? throw new InvalidOperationException($"Cannot find resource '{key}'.");

    public object? TryFindResource(object key)
    {
        for (UIElement? e = this; e != null; e = e.VisualParent)
        {
            if (e is FrameworkElement f && f._resources != null && f._resources.TryGet(key, out var v))
                return v;
        }
        if (TemplatedParent != null)
        {
            // Avoid cycles through template parents.
            for (UIElement? e = TemplatedParent; e != null; e = e.VisualParent)
                if (e is FrameworkElement f && f._resources != null && f._resources.TryGet(key, out var v))
                    return v;
        }
        return Application.Current?.TryFindResource(key);
    }

    public void SetResourceReference(DependencyProperty dp, object key) => SetValue(dp, new DynamicResourceValue(key));

    public Data.BindingExpressionBase SetBinding(DependencyProperty dp, Data.Binding binding)
    {
        var expression = new Data.BindingExpression(binding, this, dp);
        SetValue(dp, expression);
        return expression.Expression;
    }

    public object? FindName(string name)
    {
        if (NameScope != null && NameScope.TryGetValue(name, out var v)) return v;
        return null;
    }

    internal override void UpdateToolTip()
    {
        var tip = ToolTip;
        if (tip == null)
        {
            Avalonia.Controls.ToolTip.SetTip(Host, null);
            return;
        }
        if (tip is UIElement element)
        {
            Avalonia.Controls.ToolTip.SetTip(Host, element.Host);
            return;
        }
        var border = new Controls.Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 6, 10, 6),
            Child = new Controls.TextBlock { Text = tip.ToString() ?? "", TextWrapping = TextWrapping.Wrap, MaxWidth = 500 }
        };
        border.SetResourceReference(Controls.Border.BackgroundProperty, "ToastBrush");
        border.SetResourceReference(Controls.Border.BorderBrushProperty, "LineBrush");
        border.Host.IsRoot = true;
        var wrapper = new ToolTipHost(border);
        Avalonia.Controls.ToolTip.SetTip(Host, wrapper);
    }

    internal virtual void ArrangeNative() { }
}

internal sealed class ToolTipHost : Avalonia.Controls.Panel
{
    private readonly UIElement _element;
    public ToolTipHost(UIElement element)
    {
        _element = element;
        Children.Add(element.Host);
    }
    protected override Avalonia.Size MeasureOverride(Avalonia.Size availableSize)
    {
        _element.Measure(new Size(availableSize.Width, availableSize.Height));
        return new Avalonia.Size(_element.DesiredSize.Width, _element.DesiredSize.Height);
    }
    protected override Avalonia.Size ArrangeOverride(Avalonia.Size finalSize)
    {
        _element.Arrange(new Rect(new Size(finalSize.Width, finalSize.Height)));
        return finalSize;
    }
}

public static class LogicalTreeHelper
{
    public static DependencyObject? GetParent(DependencyObject d) => (d as UIElement)?.VisualParent;
}
