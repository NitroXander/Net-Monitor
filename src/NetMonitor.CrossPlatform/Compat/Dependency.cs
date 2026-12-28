using System.Collections;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace System.Windows;

public class DependencyObject
{
    internal Dictionary<DependencyProperty, PropertySlot>? Slots;
    internal Dictionary<string, object?>? AttachedValues;

    public object? GetValue(DependencyProperty dp) => Resolve(dp);

    public void SetValue(DependencyProperty dp, object? value) => Put(dp, ValuePriority.Local, value);

    public void ClearValue(DependencyProperty dp) => Remove(dp, ValuePriority.Local);

    public object? ReadLocalValue(DependencyProperty dp) =>
        Slots != null && Slots.TryGetValue(dp, out var s) && s.TryGet(ValuePriority.Local, out var v) ? v : UnsetValue;

    public static readonly object UnsetValue = new();

    internal T Get<T>(DependencyProperty dp)
    {
        var v = Resolve(dp);
        if (v is T t) return t;
        if (v is null) return default!;
        return (T)ConvertValue.To(v, typeof(T))!;
    }

    internal void Put(DependencyProperty dp, ValuePriority priority, object? value)
    {
        Slots ??= new();
        if (!Slots.TryGetValue(dp, out var slot)) Slots[dp] = slot = new PropertySlot();
        var old = Resolve(dp);
        if (slot.TryGet(priority, out var existing) && Equals(existing, value) && value is not DeferredValue)
            return;
        slot.Set(priority, value);
        if (value is DeferredValue d) d.Attach(this, dp);
        var now = Resolve(dp);
        OnDependencyChanged(dp, old, now);
    }

    internal void Remove(DependencyProperty dp, ValuePriority priority)
    {
        if (Slots == null || !Slots.TryGetValue(dp, out var slot) || !slot.TryGet(priority, out _)) return;
        var old = Resolve(dp);
        slot.Remove(priority);
        OnDependencyChanged(dp, old, Resolve(dp));
    }

    internal bool Has(DependencyProperty dp, ValuePriority priority) =>
        Slots != null && Slots.TryGetValue(dp, out var s) && s.TryGet(priority, out _);

    internal void Refresh(DependencyProperty dp)
    {
        var v = Resolve(dp);
        OnDependencyChanged(dp, v, v);
    }

    internal object? Resolve(DependencyProperty dp)
    {
        if (Slots != null && Slots.TryGetValue(dp, out var slot))
        {
            for (int i = slot.Count - 1; i >= 0; i--)
            {
                var raw = slot.Values[i];
                if (raw is DeferredValue d)
                {
                    var v = d.Evaluate(this, dp);
                    if (ReferenceEquals(v, UnsetValue)) continue;
                    return v;
                }
                return raw;
            }
        }
        return GetDefault(dp);
    }

    internal virtual object? GetDefault(DependencyProperty dp) => dp.DefaultFor(GetType());

    internal virtual void OnDependencyChanged(DependencyProperty dp, object? oldValue, object? newValue)
    {
        dp.Metadata?.PropertyChangedCallback?.Invoke(this, new DependencyPropertyChangedEventArgs(dp, oldValue, newValue));
    }

    public Threading.Dispatcher Dispatcher => Threading.Dispatcher.CurrentDispatcher;
}

internal enum ValuePriority
{
    DefaultStyle = 0,
    Style = 1,
    Template = 2,
    TemplateTrigger = 3,
    StyleTrigger = 4,
    Local = 5,
    Animation = 6
}

internal sealed class PropertySlot
{
    public ValuePriority[] Priorities = new ValuePriority[1];
    public object?[] Values = new object?[1];
    public int Count;

    public bool TryGet(ValuePriority p, out object? value)
    {
        for (int i = 0; i < Count; i++)
            if (Priorities[i] == p) { value = Values[i]; return true; }
        value = null;
        return false;
    }

    public void Set(ValuePriority p, object? value)
    {
        int i = 0;
        while (i < Count && Priorities[i] < p) i++;
        if (i < Count && Priorities[i] == p) { Values[i] = value; return; }
        if (Count == Values.Length)
        {
            Array.Resize(ref Priorities, Count * 2);
            Array.Resize(ref Values, Count * 2);
        }
        Array.Copy(Priorities, i, Priorities, i + 1, Count - i);
        Array.Copy(Values, i, Values, i + 1, Count - i);
        Priorities[i] = p; Values[i] = value; Count++;
    }

    public void Remove(ValuePriority p)
    {
        for (int i = 0; i < Count; i++)
        {
            if (Priorities[i] != p) continue;
            Array.Copy(Priorities, i + 1, Priorities, i, Count - i - 1);
            Array.Copy(Values, i + 1, Values, i, Count - i - 1);
            Count--;
            Values[Count] = null;
            return;
        }
    }
}

internal abstract class DeferredValue
{
    public abstract object? Evaluate(DependencyObject target, DependencyProperty dp);
    public virtual void Attach(DependencyObject target, DependencyProperty dp) { }
}

public delegate void PropertyChangedCallback(DependencyObject d, DependencyPropertyChangedEventArgs e);

public readonly struct DependencyPropertyChangedEventArgs
{
    public DependencyProperty Property { get; }
    public object? OldValue { get; }
    public object? NewValue { get; }
    public DependencyPropertyChangedEventArgs(DependencyProperty p, object? o, object? n) { Property = p; OldValue = o; NewValue = n; }
}

public class PropertyMetadata
{
    public object? DefaultValue { get; set; }
    public PropertyChangedCallback? PropertyChangedCallback { get; set; }
    public PropertyMetadata() { }
    public PropertyMetadata(object? defaultValue) { DefaultValue = defaultValue; }
    public PropertyMetadata(object? defaultValue, PropertyChangedCallback callback) { DefaultValue = defaultValue; PropertyChangedCallback = callback; }
    public PropertyMetadata(PropertyChangedCallback callback) { PropertyChangedCallback = callback; }
}

[Flags]
public enum FrameworkPropertyMetadataOptions { None = 0, AffectsMeasure = 1, AffectsArrange = 2, AffectsParentMeasure = 4, AffectsParentArrange = 8, AffectsRender = 16, Inherits = 32, BindsTwoWayByDefault = 64 }

public class FrameworkPropertyMetadata : PropertyMetadata
{
    public FrameworkPropertyMetadataOptions Options { get; }
    public FrameworkPropertyMetadata() { }
    public FrameworkPropertyMetadata(object? value) : base(value) { }
    public FrameworkPropertyMetadata(object? value, FrameworkPropertyMetadataOptions options) : base(value) { Options = options; }
    public FrameworkPropertyMetadata(object? value, FrameworkPropertyMetadataOptions options, PropertyChangedCallback cb) : base(value, cb) { Options = options; }
}

public sealed class DependencyProperty
{
    private static readonly object Gate = new();
    internal static readonly Dictionary<string, DependencyProperty> ByName = new(StringComparer.Ordinal);
    public string Name { get; }
    public Type PropertyType { get; internal set; }
    public Type OwnerType { get; }
    public PropertyMetadata? Metadata { get; internal set; }
    internal Dictionary<Type, object?>? TypeDefaults;

    private DependencyProperty(string name, Type type, Type owner, PropertyMetadata? metadata)
    {
        Name = name; PropertyType = type; OwnerType = owner; Metadata = metadata;
    }

    public static DependencyProperty Register(string name, Type propertyType, Type ownerType, PropertyMetadata? typeMetadata = null)
    {
        lock (Gate)
        {
            if (ByName.TryGetValue(name, out var existing))
            {
                if (typeMetadata?.PropertyChangedCallback != null)
                {
                    existing.Metadata ??= new PropertyMetadata();
                    existing.Metadata.PropertyChangedCallback += typeMetadata.PropertyChangedCallback;
                }
                if (typeMetadata != null && existing.OwnerType != ownerType)
                {
                    existing.TypeDefaults ??= new();
                    existing.TypeDefaults[ownerType] = typeMetadata.DefaultValue;
                }
                return existing;
            }
            var dp = new DependencyProperty(name, propertyType, ownerType, typeMetadata);
            ByName[name] = dp;
            return dp;
        }
    }

    public static DependencyProperty RegisterAttached(string name, Type propertyType, Type ownerType, PropertyMetadata? defaultMetadata = null)
        => Register(ownerType.Name + "." + name, propertyType, ownerType, defaultMetadata);

    internal object? DefaultFor(Type type)
    {
        if (TypeDefaults != null)
            for (var t = type; t != null; t = t.BaseType)
                if (TypeDefaults.TryGetValue(t, out var v)) return v;
        if (Metadata != null) return Metadata.DefaultValue;
        return PropertyType.IsValueType ? Activator.CreateInstance(PropertyType) : null;
    }

    internal static DependencyProperty? Find(Type type, string name)
    {
        name = name.Trim('(', ')');
        XamlTypes.Initialize(type);
        if (ByName.TryGetValue(name, out var dp)) return dp;
        if (name.Contains('.'))
        {
            var parts = name.Split('.');
            var owner = XamlTypes.Find(parts[0]);
            if (owner != null) RuntimeHelpers.RunClassConstructor(owner.TypeHandle);
            if (ByName.TryGetValue(name, out dp)) return dp;
            var shortName = parts[^1];
            if (ByName.TryGetValue(shortName, out dp)) return dp;
        }
        return null;
    }

    public override string ToString() => Name;
}

public class Freezable : DependencyObject
{
    public bool IsFrozen { get; private set; }
    public void Freeze() => IsFrozen = true;
    public Freezable Clone() => (Freezable)MemberwiseClone();
}

internal static class XamlTypes
{
    private static readonly ConcurrentDictionary<string, Type?> Cache = new();
    private static readonly string[] Namespaces =
    [
        "System.Windows.Controls", "System.Windows", "System.Windows.Controls.Primitives", "System.Windows.Media",
        "System.Windows.Media.Effects", "System.Windows.Shapes", "System.Windows.Documents", "System.Windows.Shell",
        "System.Windows.Data", "System.Windows.Input", "System.Windows.Automation", "System"
    ];

    public static Type? Find(string name, string? ns = null)
    {
        return Cache.GetOrAdd((ns ?? "") + "|" + name, _ =>
        {
            var asm = typeof(XamlTypes).Assembly;
            if (!string.IsNullOrEmpty(ns))
            {
                var t = asm.GetType(ns + "." + name) ?? Type.GetType(ns + "." + name);
                if (t != null) return t;
            }
            foreach (var n in Namespaces)
            {
                var t = asm.GetType(n + "." + name) ?? Type.GetType(n + "." + name);
                if (t != null) return t;
            }
            return null;
        });
    }

    private static readonly ConcurrentDictionary<Type, bool> Initialized = new();
    public static void Initialize(Type type)
    {
        if (Initialized.ContainsKey(type)) return;
        for (var t = type; t != null && typeof(DependencyObject).IsAssignableFrom(t); t = t.BaseType)
            RuntimeHelpers.RunClassConstructor(t.TypeHandle);
        Initialized[type] = true;
    }

    private static readonly ConcurrentDictionary<(Type, string), PropertyInfo?> Props = new();
    public static PropertyInfo? Property(Type type, string name) => Props.GetOrAdd((type, name), k =>
    {
        for (var t = k.Item1; t != null; t = t.BaseType)
        {
            var p = t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .FirstOrDefault(x => x.Name == k.Item2 && x.GetIndexParameters().Length == 0);
            if (p != null) return p;
        }
        return null;
    });

    public static EventInfo? Event(Type type, string name)
    {
        for (var t = type; t != null; t = t.BaseType)
        {
            var e = t.GetEvent(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (e != null) return e;
        }
        return null;
    }
}
