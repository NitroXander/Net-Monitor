using System.Collections;
using System.Reflection;
using System.Text;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using System.Xml.Linq;

namespace System.Windows;

internal sealed class XamlScope
{
    public object? Root;
    public Dictionary<string, object> Names = new(StringComparer.Ordinal);
    public List<ResourceDictionary> Resources = new();
    public FrameworkElement? TemplatedParent;
    public Type? TargetType;
    public bool InTemplate;

    public XamlScope Child() => new()
    {
        InTemplate = InTemplate,
        Root = Root,
        Names = new Dictionary<string, object>(StringComparer.Ordinal),
        Resources = new List<ResourceDictionary>(Resources),
        TemplatedParent = TemplatedParent,
        TargetType = TargetType
    };

    public XamlScope Snapshot() => new()
    {
        InTemplate = InTemplate,
        Root = Root,
        Names = Names,
        Resources = new List<ResourceDictionary>(Resources),
        TemplatedParent = TemplatedParent,
        TargetType = TargetType
    };
}

internal static class XamlLoader
{
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void RegisterPackScheme()
    {
        if (!UriParser.IsKnownScheme("pack"))
            UriParser.Register(new GenericUriParser(GenericUriParserOptions.GenericAuthority), "pack", -1);
    }

    internal static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly Dictionary<string, XDocument> Documents = new(StringComparer.OrdinalIgnoreCase);

    internal static string Normalize(string path)
    {
        path = path.Replace('\\', '/');
        var idx = path.IndexOf(",,,/", StringComparison.Ordinal);
        if (idx >= 0) path = path[(idx + 4)..];
        idx = path.IndexOf(";component/", StringComparison.Ordinal);
        if (idx >= 0) path = path[(idx + 11)..];
        return path.TrimStart('/');
    }

    internal static Stream? OpenResource(string path)
    {
        path = Normalize(path);
        return typeof(XamlLoader).Assembly.GetManifestResourceStream("NetMonitor/" + path);
    }

    internal static XDocument Document(string path)
    {
        path = Normalize(path);
        lock (Documents)
        {
            if (Documents.TryGetValue(path, out var d)) return d;
            using var s = OpenResource(path) ?? throw new FileNotFoundException("XAML resource not found: " + path);
            d = XDocument.Load(s);
            LinuxWording.Apply(d);
            Documents[path] = d;
            return d;
        }
    }

    public static ResourceDictionary LoadResourceDictionary(string path)
    {
        var doc = Document(path);
        return (ResourceDictionary)Create(doc.Root!, new XamlScope());
    }

    public static void LoadComponent(object component, string path)
    {
        var doc = Document(path);
        var scope = new XamlScope { Root = component };
        if (component is FrameworkElement f) f.NameScope = scope.Names;
        Populate(doc.Root!, component, scope);
        foreach (var (name, value) in scope.Names)
        {
            for (var t = component.GetType(); t != null; t = t.BaseType)
            {
                var field = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (field != null && field.FieldType.IsInstanceOfType(value))
                {
                    field.SetValue(component, value);
                    break;
                }
            }
        }
    }

    private static Type ResolveType(XElement e)
    {
        var ns = e.Name.NamespaceName;
        string? clr = null;
        if (ns.StartsWith("clr-namespace:", StringComparison.Ordinal))
            clr = ns[14..].Split(';')[0];
        return XamlTypes.Find(e.Name.LocalName, clr)
            ?? throw new InvalidOperationException($"Unsupported XAML element {e.Name}.");
    }

    private static Type? ResolveTypeName(string name, XElement context)
    {
        name = name.Trim();
        if (name.StartsWith("{x:Type ", StringComparison.Ordinal))
            name = name[8..^1].Trim();
        var colon = name.IndexOf(':');
        if (colon > 0)
        {
            var prefix = name[..colon];
            var ns = context.GetNamespaceOfPrefix(prefix)?.NamespaceName;
            if (ns != null && ns.StartsWith("clr-namespace:", StringComparison.Ordinal))
                return XamlTypes.Find(name[(colon + 1)..], ns[14..].Split(';')[0]);
            name = name[(colon + 1)..];
        }
        return XamlTypes.Find(name);
    }

    public static object Create(XElement e, XamlScope scope)
    {
        var type = ResolveType(e);
        object obj;
        var text = string.Concat(e.Nodes().OfType<XText>().Select(t => t.Value)).Trim();

        if (type == typeof(FontFamily)) obj = new FontFamily(text);
        else if (type == typeof(CornerRadius)) return ConvertValue.To(text, type)!;
        else if (type == typeof(GridLength)) return ConvertValue.To(text, type)!;
        else if (type == typeof(string)) return text;
        else obj = Activator.CreateInstance(type)!;

        if (obj is FrameworkElement fe && scope.TemplatedParent != null)
            fe.TemplatedParent = scope.TemplatedParent;

        Populate(e, obj, scope);
        return obj;
    }

    private static void Populate(XElement e, object obj, XamlScope scope)
    {
        var type = obj.GetType();
        var previousTarget = scope.TargetType;
        int resourceCount = scope.Resources.Count;

        var name = (string?)e.Attribute(X + "Name") ?? (string?)e.Attribute("Name");
        if (!string.IsNullOrEmpty(name))
        {
            scope.Names[name] = obj;
            if (obj is FrameworkElement f) f.Name = name;
            else if (obj is Inline inline) inline.Name = name;
        }

        // Resources must be available before resolving static references.
        foreach (var child in e.Elements())
        {
            if (child.Name.LocalName.EndsWith(".Resources", StringComparison.Ordinal))
            {
                ResourceDictionary dict;
                var direct = child.Elements().FirstOrDefault();
                if (direct != null && direct.Name.LocalName == "ResourceDictionary")
                    dict = (ResourceDictionary)Create(direct, scope);
                else
                {
                    dict = new ResourceDictionary();
                    scope.Resources.Add(dict);
                    foreach (var r in child.Elements()) AddResource(dict, r, scope);
                }
                if (obj is FrameworkElement f) f.Resources = dict;
                else if (obj is Application app) app.Resources = dict;
                scope.Resources.Add(dict);
            }
        }
        if (obj is ResourceDictionary rd) scope.Resources.Add(rd);

        foreach (var attr in e.Attributes())
        {
            if (attr.IsNamespaceDeclaration) continue;
            if (attr.Name.Namespace == X) continue;
            var an = attr.Name.LocalName;
            if (an == "Name") continue;
            if (attr.Name.NamespaceName == XNamespace.Xml) continue;

            try
            {
                if (an is "TargetType" or "DataType")
                {
                    var t = ResolveTypeName(attr.Value, e);
                    if (an == "TargetType")
                    {
                        scope.TargetType = t;
                        PropertyAccess.Set(obj, an, t, ValuePriority.Local);
                    }
                    else PropertyAccess.Set(obj, an, t, ValuePriority.Local);
                    continue;
                }

                var ev = XamlTypes.Event(type, an);
                if (ev != null)
                {
                    AttachEvent(obj, ev, attr.Value, scope);
                    continue;
                }

                object? value = ParseValue(attr.Value, e, scope);
                if (obj is Setter setter && an == "Property")
                {
                    setter.Property = attr.Value;
                    continue;
                }
                if (obj is Trigger trigger && an == "Property")
                {
                    trigger.Property = attr.Value;
                    continue;
                }
                if ((obj is Setter || obj is Trigger || obj is DataTrigger) && an == "Value")
                {
                    XamlTypes.Property(type, "Value")!.SetValue(obj, value);
                    continue;
                }
                if (obj is ResourceDictionary dictionary)
                {
                    if (an == "Source")
                        dictionary.Source = (Uri)ConvertValue.To(value, typeof(Uri))!;
                    continue;
                }
                PropertyAccess.Set(obj, an, value,
                    scope.InTemplate && obj is UIElement ? ValuePriority.Template : ValuePriority.Local);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Error loading <{e.Name.LocalName} {an}=\"{attr.Value}\">: {ex.Message}", ex);
            }
        }

        foreach (var child in e.Elements())
        {
            var cn = child.Name.LocalName;
            if (cn.EndsWith(".Resources", StringComparison.Ordinal)) continue;
            if (cn.Contains('.'))
            {
                var pn = cn[(cn.IndexOf('.') + 1)..];
                var ownerName = cn[..cn.IndexOf('.')];
                if (obj is ResourceDictionary dict && pn == "MergedDictionaries")
                {
                    foreach (var m in child.Elements())
                        dict.MergedDictionaries.Add((ResourceDictionary)Create(m, scope));
                    continue;
                }

                var ownerType = XamlTypes.Find(ownerName);
                if (ownerType != null && !ownerType.IsInstanceOfType(obj))
                {
                    var first = child.Elements().FirstOrDefault();
                    object? attachedValue = first != null ? Create(first, scope) : child.Value;
                    SetAttached(obj, ownerType, pn, attachedValue);
                    continue;
                }

                var prop = XamlTypes.Property(type, pn);
                if (prop == null) throw new InvalidOperationException($"Unsupported XAML property {cn}.");
                var existing = prop.GetValue(obj);
                if (existing != null && !prop.PropertyType.IsArray && IsCollection(existing))
                {
                    foreach (var item in child.Elements()) AddToCollection(existing, Create(item, scope));
                }
                else
                {
                    var first = child.Elements().FirstOrDefault();
                    object? value = first != null ? Create(first, scope) : ConvertValue.To(child.Value, prop.PropertyType);
                    PropertyAccess.Set(obj, pn, value,
                        scope.InTemplate && obj is UIElement ? ValuePriority.Template : ValuePriority.Local);
                }
                continue;
            }

            if (obj is ResourceDictionary resources)
            {
                AddResource(resources, child, scope);
                continue;
            }
            if (obj is FrameworkTemplate template)
            {
                template.Root = new XElement(child);
                // Preserve namespace prefixes declared by ancestors of the detached template.
                foreach (var ancestor in e.AncestorsAndSelf())
                {
                    foreach (var declaration in ancestor.Attributes().Where(a => a.IsNamespaceDeclaration))
                        if (template.Root.Attribute(declaration.Name) == null)
                            template.Root.Add(new XAttribute(declaration));
                }
                template.Scope = scope.Snapshot();
                continue;
            }
            AddChild(obj, Create(child, scope));
        }

        if (obj is not FrameworkTemplate)
        {
            if (obj is TextBlock tb)
            {
                foreach (var node in e.Nodes())
                {
                    if (node is XText xt && !string.IsNullOrWhiteSpace(xt.Value))
                    {
                        if (tb.Inlines.Count == 0 && !e.Elements().Any(c => !c.Name.LocalName.Contains('.')))
                        {
                            if (e.Attribute("Text") == null) tb.Text = xt.Value.Trim();
                        }
                        else tb.Inlines.Add(new Run(xt.Value));
                    }
                }
            }
            else if (obj is Span span)
            {
                foreach (var node in e.Nodes().OfType<XText>())
                    if (!string.IsNullOrEmpty(node.Value)) span.Inlines.Add(new Run(node.Value));
            }
            else if (obj is Run run)
            {
                if (e.Attribute("Text") == null) run.Text = string.Concat(e.Nodes().OfType<XText>().Select(t => t.Value));
            }
            else
            {
                var content = string.Concat(e.Nodes().OfType<XText>().Select(t => t.Value));
                if (!string.IsNullOrWhiteSpace(content))
                {
                    if (obj is ContentControl cc) cc.Content = content.Trim();
                    else if (obj is Setter s) s.Value = content.Trim();
                }
            }
        }

        if (obj is Style || obj is ControlTemplate) scope.TargetType = previousTarget;
        if (scope.Resources.Count > resourceCount)
            scope.Resources.RemoveRange(resourceCount, scope.Resources.Count - resourceCount);
    }

    private static void SetAttached(object obj, Type owner, string property, object? value)
    {
        var setter = owner.GetMethod("Set" + property, BindingFlags.Public | BindingFlags.Static);
        if (setter != null)
        {
            var ps = setter.GetParameters();
            setter.Invoke(null, [obj, ConvertValue.To(value, ps[1].ParameterType)]);
            return;
        }
        PropertyAccess.Set(obj, owner.Name + "." + property, value, ValuePriority.Local);
    }

    private static bool IsCollection(object value) =>
        value is IList || value.GetType().GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(ICollection<>));

    private static void AddToCollection(object collection, object item)
    {
        if (collection is IList list) { list.Add(item); return; }
        var add = collection.GetType().GetMethods().First(m => m.Name == "Add" && m.GetParameters().Length == 1);
        add.Invoke(collection, [item]);
    }

    private static void AddResource(ResourceDictionary dict, XElement e, XamlScope scope)
    {
        var value = Create(e, scope);
        var keyAttr = e.Attribute(X + "Key");
        object? key = null;
        if (keyAttr != null)
            key = keyAttr.Value.StartsWith('{') ? ParseValue(keyAttr.Value, e, scope) : keyAttr.Value;
        else if (value is Style st) key = st.TargetType;
        else if (value is DataTemplate dt) key = dt.DataType;
        if (key == null) throw new InvalidOperationException("Resource without a key: " + e.Name);
        dict.Add(key, value);
    }

    private static void AddChild(object parent, object child)
    {
        switch (parent)
        {
            case Panel p: p.Children.Add((UIElement)child); return;
            case Border b: b.Child = (UIElement)child; return;
            case Controls.Primitives.Popup popup: popup.Child = (UIElement)child; return;
            case ScrollViewer sv: sv.Content = child; return;
            case ItemsControl ic: ic.Items.Add(child); return;
            case ContentControl cc: cc.Content = child; return;
            case TextBlock tb when child is Inline inline: tb.Inlines.Add(inline); return;
            case Span sp when child is Inline inline: sp.Inlines.Add(inline); return;
            case Style st when child is Setter s: st.Setters.Add(s); return;
            case TriggerBase tr when child is Setter s: tr.Setters.Add(s); return;
            case GradientBrush gb when child is GradientStop gs: gb.GradientStops.Add(gs); return;
            default:
                throw new InvalidOperationException($"Cannot add {child.GetType().Name} to {parent.GetType().Name}.");
        }
    }

    private static void AttachEvent(object obj, EventInfo ev, string handler, XamlScope scope)
    {
        if (scope.Root == null) throw new InvalidOperationException("No event handler root for " + handler);
        MethodInfo? method = null;
        for (var t = scope.Root.GetType(); t != null && method == null; t = t.BaseType)
            method = t.GetMethod(handler, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        if (method == null) throw new InvalidOperationException($"Event handler {handler} not found on {scope.Root.GetType().Name}.");
        var d = Delegate.CreateDelegate(ev.EventHandlerType!, scope.Root, method);
        ev.AddEventHandler(obj, d);
    }

    private static List<string> SplitArgs(string text)
    {
        var result = new List<string>();
        int depth = 0;
        var sb = new StringBuilder();
        foreach (var ch in text)
        {
            if (ch == '{') depth++;
            if (ch == '}') depth--;
            if (ch == ',' && depth == 0)
            {
                result.Add(sb.ToString().Trim());
                sb.Clear();
            }
            else sb.Append(ch);
        }
        if (sb.Length > 0 || result.Count > 0) result.Add(sb.ToString().Trim());
        return result;
    }

    internal static object? ParseValue(string value, XElement context, XamlScope scope)
    {
        if (value.StartsWith("{}", StringComparison.Ordinal)) return value[2..];
        if (!value.StartsWith('{') || !value.EndsWith('}')) return value;
        var inner = value[1..^1].Trim();
        int space = inner.IndexOf(' ');
        var kind = space < 0 ? inner : inner[..space];
        var rest = space < 0 ? "" : inner[(space + 1)..].Trim();

        switch (kind)
        {
            case "StaticResource":
            {
                object? key = rest.StartsWith('{') ? ParseValue(rest, context, scope) : rest;
                if (key != null)
                {
                    for (int i = scope.Resources.Count - 1; i >= 0; i--)
                        if (scope.Resources[i].TryGet(key, out var found)) return found;
                    var app = Application.Current?.TryFindResource(key);
                    if (app != null) return app;
                }
                throw new InvalidOperationException($"Static resource '{key}' was not found.");
            }
            case "DynamicResource":
                return new DynamicResourceValue(rest);
            case "TemplateBinding":
                return new TemplateBindingExtension(rest);
            case "Binding":
            {
                var b = new Binding();
                if (rest.Length == 0) return b;
                foreach (var arg in SplitArgs(rest))
                {
                    int eq = arg.IndexOf('=');
                    if (eq < 0) { b.Path = arg; continue; }
                    var k = arg[..eq].Trim();
                    var v = arg[(eq + 1)..].Trim();
                    switch (k)
                    {
                        case "Path": b.Path = v; break;
                        case "Mode": b.Mode = Enum.Parse<BindingMode>(v); break;
                        case "Converter": b.Converter = (IValueConverter)ParseValue(v, context, scope)!; break;
                        case "ConverterParameter": b.ConverterParameter = v; break;
                        case "RelativeSource": b.RelativeSource = (RelativeSource)ParseValue(v, context, scope)!; break;
                        case "ElementName": b.ElementName = v; break;
                        case "StringFormat": b.StringFormat = v; break;
                        case "Source": b.Source = ParseValue(v, context, scope); break;
                        default: throw new InvalidOperationException("Unsupported binding option " + k);
                    }
                }
                return b;
            }
            case "RelativeSource":
                return new RelativeSource(Enum.Parse<RelativeSourceMode>(rest));
            case "x:Type":
                return ResolveTypeName(rest, context);
            case "x:Static":
            {
                var dot = rest.LastIndexOf('.');
                var t = ResolveTypeName(rest[..dot], context) ?? throw new InvalidOperationException("Unknown static type " + rest);
                var member = rest[(dot + 1)..];
                var p = t.GetProperty(member, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (p != null) return p.GetValue(null);
                var f = t.GetField(member, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (f != null) return f.GetValue(null);
                throw new InvalidOperationException("Unknown static member " + rest);
            }
            case "x:Null":
                return null;
            default:
                throw new InvalidOperationException("Unsupported markup extension " + value);
        }
    }
}
