using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Windows.Media;

namespace System.Windows;

internal static class ConvertValue
{
    public static object? To(object? value, Type type)
    {
        if (value == null)
            return type.IsValueType && Nullable.GetUnderlyingType(type) == null ? Activator.CreateInstance(type) : null;
        if (ReferenceEquals(value, DependencyObject.UnsetValue)) return value;
        if (type == typeof(object) || type.IsInstanceOfType(value)) return value;
        var underlying = Nullable.GetUnderlyingType(type);
        if (underlying != null)
        {
            if (value is string ns && ns.Length == 0) return null;
            type = underlying;
        }
        var c = CultureInfo.InvariantCulture;
        if (value is string s)
        {
            s = s.Trim();
            if (type == typeof(string)) return value;
            if (type == typeof(double))
                return s.Equals("Auto", StringComparison.OrdinalIgnoreCase) ? double.NaN : Parse.D(s);
            if (type == typeof(int)) return int.Parse(s, c);
            if (type == typeof(bool)) return bool.Parse(s);
            if (type == typeof(Thickness))
            {
                var a = Parse.List(s);
                return a.Length switch
                {
                    1 => new Thickness(a[0]),
                    2 => new Thickness(a[0], a[1], a[0], a[1]),
                    4 => new Thickness(a[0], a[1], a[2], a[3]),
                    _ => throw new FormatException("Invalid thickness: " + s)
                };
            }
            if (type == typeof(CornerRadius))
            {
                var a = Parse.List(s);
                return a.Length == 1 ? new CornerRadius(a[0]) : new CornerRadius(a[0], a[1], a[2], a[3]);
            }
            if (type == typeof(GridLength))
            {
                if (s.Equals("Auto", StringComparison.OrdinalIgnoreCase)) return GridLength.Auto;
                if (s.EndsWith('*')) return new GridLength(s.Length == 1 ? 1 : Parse.D(s[..^1]), GridUnitType.Star);
                return new GridLength(Parse.D(s));
            }
            if (type == typeof(Point)) { var a = Parse.List(s); return new Point(a[0], a[1]); }
            if (type == typeof(Color)) return ColorConverter.Parse(s);
            if (type == typeof(Brush) || type == typeof(SolidColorBrush))
            {
                if (s.Length == 0) return null;
                return Brushes.Named(s);
            }
            if (type == typeof(FontFamily)) return new FontFamily(s);
            if (type == typeof(Input.Cursor)) return Input.Cursors.FromName(s);
            if (type == typeof(Uri)) return new Uri(s, UriKind.RelativeOrAbsolute);
            if (type == typeof(Type)) return XamlTypes.Find(s);
            if (type == typeof(Geometry)) return Geometry.Parse(s);
            if (type == typeof(ImageSource)) return Media.Imaging.BitmapImage.LoadUri(s);
            if (type.IsEnum) return Enum.Parse(type, s, true);
            if (typeof(Input.ICommand).IsAssignableFrom(type) || type.Name == "ICommand")
                return new Input.NamedCommand(s);
            if (type == typeof(Media.Imaging.BitmapSource)) return Media.Imaging.BitmapImage.LoadUri(s);
        }
        if (type == typeof(string))
        {
            if (value is IFormattable f) return f.ToString(null, CultureInfo.CurrentCulture);
            return value.ToString();
        }
        if (type.IsEnum)
        {
            if (value is IConvertible) return Enum.ToObject(type, value);
        }
        if (typeof(Brush).IsAssignableFrom(type) && value is Color color) return new SolidColorBrush(color);
        if (value is IConvertible && (type.IsPrimitive || type == typeof(decimal)))
            return Convert.ChangeType(value, type, c);
        return value;
    }

    public static bool Matches(object? actual, object? expected)
    {
        if (Equals(actual, expected)) return true;
        if (actual == null || expected == null) return false;
        if (expected is string s)
        {
            if (actual is bool b) return bool.TryParse(s, out var eb) && b == eb;
            if (actual is Enum) return string.Equals(actual.ToString(), s, StringComparison.OrdinalIgnoreCase);
            if (actual is double d && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var ed)) return d == ed;
            return string.Equals(Convert.ToString(actual, CultureInfo.InvariantCulture), s, StringComparison.Ordinal);
        }
        if (actual is string a) return string.Equals(a, Convert.ToString(expected, CultureInfo.InvariantCulture), StringComparison.Ordinal);
        return false;
    }
}

internal static class PropertyAccess
{
    public static object? Get(object target, string name)
    {
        if (target is DependencyObject d)
        {
            if (d is FrameworkElement f)
            {
                if (name == "ActualWidth") return f.ActualWidth;
                if (name == "ActualHeight") return f.ActualHeight;
            }
            var dp = DependencyProperty.Find(target.GetType(), name);
            if (dp != null)
            {
                var prop = XamlTypes.Property(target.GetType(), name);
                if (prop != null && prop.CanRead)
                {
                    // Use CLR getters so computed properties remain consistent.
                    return prop.GetValue(target);
                }
                return d.GetValue(dp);
            }
        }
        var p = XamlTypes.Property(target.GetType(), name);
        if (p != null) return p.GetValue(target);
        if (name.Contains('.'))
        {
            var last = name[(name.LastIndexOf('.') + 1)..];
            p = XamlTypes.Property(target.GetType(), last);
            if (p != null) return p.GetValue(target);
        }
        return null;
    }

    public static void Set(object target, string name, object? value, ValuePriority priority)
    {
        var type = target.GetType();
        PropertyInfo? prop = XamlTypes.Property(type, name);
        string lookup = name;

        if (target is DependencyObject d)
        {
            XamlTypes.Initialize(type);
            DependencyProperty? dp = null;
            if (name.Contains('.'))
            {
                var parts = name.Split('.');
                if (DependencyProperty.ByName.TryGetValue(name, out var attached)) dp = attached;
                else
                {
                    var owner = XamlTypes.Find(parts[0]);
                    if (owner != null)
                    {
                        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(owner.TypeHandle);
                        DependencyProperty.ByName.TryGetValue(name, out dp);
                    }
                    if (dp == null)
                    {
                        prop = XamlTypes.Property(type, parts[^1]);
                        lookup = parts[^1];
                    }
                }
            }
            if (dp == null && prop != null)
            {
                DependencyProperty.ByName.TryGetValue(lookup, out dp);
                if (dp != null && !IsCompatible(dp, prop)) dp = null;
            }
            if (dp == null && prop == null)
                DependencyProperty.ByName.TryGetValue(lookup, out dp);

            if (dp != null)
            {
                object? converted = value;
                if (value is Data.Binding binding)
                {
                    if (priority == ValuePriority.Local && d.Slots != null &&
                        d.Slots.TryGetValue(dp, out var slot) && slot.TryGet(priority, out var existing) &&
                        existing is Data.BindingExpression be && ReferenceEquals(be.Binding, binding))
                        return;
                    converted = new Data.BindingExpression(binding, d, dp);
                }
                else if (value is Data.TemplateBindingExtension tb)
                    converted = new Data.TemplateBindingValue(tb.Property);
                else if (value is not DeferredValue)
                    converted = ConvertValue.To(value, prop?.PropertyType ?? dp.PropertyType);

                if (priority != ValuePriority.Local && converted is DeferredValue &&
                    d.Slots != null && d.Slots.TryGetValue(dp, out var current) &&
                    current.TryGet(priority, out var old) && SameDeferred(old, converted, value))
                    return;

                d.Put(dp, priority, converted);
                return;
            }
        }

        if (prop != null && prop.CanWrite)
        {
            if (value is DeferredValue dv && target is DependencyObject dd)
                value = dv.Evaluate(dd, DependencyProperty.Register(name, prop.PropertyType, type));
            if (value is Data.Binding b && target is DependencyObject d2)
            {
                var dp = DependencyProperty.Register(name, prop.PropertyType, type);
                value = b.Evaluate(d2, dp);
                if (ReferenceEquals(value, DependencyObject.UnsetValue)) return;
            }
            prop.SetValue(target, ConvertValue.To(value, prop.PropertyType));
            return;
        }
        if (prop != null && value != null)
        {
            var collection = prop.GetValue(target);
            if (collection is IList list)
            {
                list.Add(value);
                return;
            }
        }
        if (Ignored.Contains(name)) return;
        throw new InvalidOperationException($"Cannot set {type.Name}.{name}.");
    }

    private static bool SameDeferred(object? old, object? converted, object? original)
    {
        if (old is DynamicResourceValue a && converted is DynamicResourceValue b) return Equals(a.Key, b.Key);
        if (old is Data.TemplateBindingValue t && converted is Data.TemplateBindingValue u) return t.Property == u.Property;
        if (old is Data.BindingExpression e && original is Data.Binding binding) return ReferenceEquals(e.Binding, binding);
        return false;
    }

    private static bool IsCompatible(DependencyProperty dp, PropertyInfo prop)
    {
        if (dp.PropertyType == prop.PropertyType) return true;
        if (dp.PropertyType == typeof(object)) return true;
        if (dp.PropertyType.IsAssignableFrom(prop.PropertyType) || prop.PropertyType.IsAssignableFrom(dp.PropertyType)) return true;
        return false;
    }

    public static void Clear(object target, string name, ValuePriority priority)
    {
        if (target is not DependencyObject d) return;
        var dp = DependencyProperty.Find(target.GetType(), name);
        if (dp != null) d.Remove(dp, priority);
    }

    internal static readonly HashSet<string> Ignored = new(StringComparer.Ordinal)
    {
        "TextOptions.TextFormattingMode", "TextOptions.TextRenderingMode", "KeyboardNavigation.DirectionalNavigation",
        "VirtualizingPanel.IsVirtualizing", "VirtualizingPanel.VirtualizationMode", "VirtualizingPanel.ScrollUnit",
        "RenderOptions.BitmapScalingMode", "Panel.ZIndex"
    };
}
