using System.Collections;
using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Windows.Media;

namespace System.Windows.Data;

public enum BindingMode { Default, TwoWay, OneWay, OneTime, OneWayToSource }
public enum RelativeSourceMode { PreviousData, TemplatedParent, Self, FindAncestor }

public interface IValueConverter
{
    object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture);
    object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture);
}

public sealed class RelativeSource
{
    public RelativeSourceMode Mode { get; set; }
    public Type? AncestorType { get; set; }
    public RelativeSource() { }
    public RelativeSource(RelativeSourceMode mode) { Mode = mode; }
    public static RelativeSource Self => new(RelativeSourceMode.Self);
    public static RelativeSource TemplatedParent => new(RelativeSourceMode.TemplatedParent);
}

public class Binding
{
    public string Path { get; set; } = "";
    public object? Source { get; set; }
    public RelativeSource? RelativeSource { get; set; }
    public string? ElementName { get; set; }
    public BindingMode Mode { get; set; }
    public IValueConverter? Converter { get; set; }
    public object? ConverterParameter { get; set; }
    public string? StringFormat { get; set; }
    public object? FallbackValue { get; set; }
    public Binding() { }
    public Binding(string path) { Path = path; }

    internal object? GetSource(DependencyObject target)
    {
        if (Source != null) return Source;
        if (RelativeSource != null)
        {
            switch (RelativeSource.Mode)
            {
                case RelativeSourceMode.Self: return target;
                case RelativeSourceMode.TemplatedParent:
                    for (UIElement? e = target as UIElement; e != null; e = e.VisualParent)
                        if (e.TemplatedParent != null) return e.TemplatedParent;
                    return null;
                case RelativeSourceMode.FindAncestor:
                    for (UIElement? e = (target as UIElement)?.VisualParent; e != null; e = e.VisualParent)
                        if (RelativeSource.AncestorType == null || RelativeSource.AncestorType.IsInstanceOfType(e)) return e;
                    return null;
            }
        }
        if (ElementName != null && target is FrameworkElement f)
        {
            for (UIElement? e = f; e != null; e = e.VisualParent)
                if (e is FrameworkElement fe && fe.NameScope != null && fe.NameScope.TryGetValue(ElementName, out var found))
                    return found;
        }
        return (target as FrameworkElement)?.DataContext;
    }

    internal object? Evaluate(DependencyObject target, DependencyProperty? dp)
    {
        var source = GetSource(target);
        if (source == null) return FallbackValue ?? DependencyObject.UnsetValue;
        object? value = source;
        if (!string.IsNullOrEmpty(Path) && Path != ".")
        {
            foreach (var part in Path.Split('.'))
            {
                if (value == null) break;
                value = PropertyAccess.Get(value, part);
            }
        }
        if (Converter != null)
            value = Converter.Convert(value, dp?.PropertyType ?? typeof(object), ConverterParameter, CultureInfo.CurrentCulture);
        if (StringFormat != null && value != null)
            value = string.Format(CultureInfo.CurrentCulture, StringFormat.Contains('{') ? StringFormat : "{0:" + StringFormat + "}", value);
        if (dp != null) value = ConvertValue.To(value, dp.PropertyType);
        return value;
    }
}

public sealed class TemplateBindingExtension
{
    public string Property { get; }
    public TemplateBindingExtension(string property) { Property = property; }
}

public abstract class BindingExpressionBase
{
    public abstract void UpdateTarget();
    public abstract void UpdateSource();
}

internal sealed class BindingExpression : DeferredValue
{
    // Binding expressions are stored directly as deferred property values.
    public Binding Binding { get; }
    private readonly DependencyObject _target;
    private readonly DependencyProperty _property;
    private object? _source;
    private bool _attached;
    private readonly Wrapper _wrapper;

    public BindingExpression(Binding binding, DependencyObject target, DependencyProperty property)
    {
        Binding = binding; _target = target; _property = property;
        _wrapper = new Wrapper(this);
    }

    public BindingExpressionBase Expression => _wrapper;

    public override void Attach(DependencyObject target, DependencyProperty dp)
    {
        if (_attached) return;
        _attached = true;
        (target as FrameworkElement)?.AddBinding(this);
        Subscribe();
    }

    private void Subscribe()
    {
        var source = Binding.GetSource(_target);
        if (ReferenceEquals(source, _source)) return;
        if (_source is INotifyPropertyChanged old) old.PropertyChanged -= Changed;
        if (_source is FrameworkElement oldF) oldF.DependentBindings?.Remove(this);
        _source = source;
        if (source is INotifyPropertyChanged n) n.PropertyChanged += Changed;
        if (source is FrameworkElement f)
        {
            f.DependentBindings ??= new();
            f.DependentBindings.Add(this);
        }
    }

    private void Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) || Binding.Path == e.PropertyName ||
            Binding.Path.StartsWith(e.PropertyName + ".", StringComparison.Ordinal))
        {
            if (Threading.Dispatcher.CurrentDispatcher.CheckAccess()) UpdateTarget();
            else Threading.Dispatcher.UI.BeginInvoke(UpdateTarget);
        }
    }

    private object? _last;
    private bool _hasLast;

    public override object? Evaluate(DependencyObject target, DependencyProperty dp)
    {
        Subscribe();
        var v = Binding.Evaluate(target, dp);
        _last = v; _hasLast = true;
        return v;
    }

    public void UpdateTarget()
    {
        Subscribe();
        var previous = _last;
        var had = _hasLast;
        var now = Binding.Evaluate(_target, _property);
        if (!had || !Equals(previous, now))
        {
            _last = now; _hasLast = true;
            _target.OnDependencyChanged(_property, previous, now);
        }
    }

    public void UpdateSource(object? value)
    {
        if (Binding.Mode != BindingMode.TwoWay) return;
        var source = Binding.GetSource(_target);
        if (source == null) return;
        if (Binding.Converter != null)
            value = Binding.Converter.ConvertBack(value, typeof(object), Binding.ConverterParameter, CultureInfo.CurrentCulture);
        PropertyAccess.Set(source, Binding.Path, value, ValuePriority.Local);
    }

    private sealed class Wrapper : BindingExpressionBase
    {
        private readonly BindingExpression _e;
        public Wrapper(BindingExpression e) { _e = e; }
        public override void UpdateTarget() => _e.UpdateTarget();
        public override void UpdateSource() => _e.UpdateSource(_e._target.GetValue(_e._property));
    }
}

internal sealed class TemplateBindingValue : DeferredValue
{
    public string Property { get; }
    public TemplateBindingValue(string property) { Property = property; }
    private BindingExpression? _unused;

    public override object? Evaluate(DependencyObject target, DependencyProperty dp)
    {
        FrameworkElement? parent = null;
        for (UIElement? e = target as UIElement; e != null; e = e.VisualParent)
            if (e.TemplatedParent != null) { parent = e.TemplatedParent; break; }
        if (parent == null) return DependencyObject.UnsetValue;
        var v = PropertyAccess.Get(parent, Property);
        return ConvertValue.To(v, dp.PropertyType);
    }

    public override void Attach(DependencyObject target, DependencyProperty dp)
    {
        if (target is FrameworkElement f)
        {
            f.TemplateLinks ??= new();
            if (!f.TemplateLinks.Contains(dp)) f.TemplateLinks.Add(dp);
        }
    }
}

public static class BindingOperations
{
    public static BindingExpressionBase SetBinding(DependencyObject target, DependencyProperty dp, Binding binding)
    {
        var e = new BindingExpression(binding, target, dp);
        target.SetValue(dp, e);
        return e.Expression;
    }
}
