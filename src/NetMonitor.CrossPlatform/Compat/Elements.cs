using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace System.Windows;

public enum RoutingStrategy { Tunnel, Bubble, Direct }

public sealed class RoutedEvent
{
    public string Name { get; }
    public RoutingStrategy RoutingStrategy { get; }
    public RoutedEvent(string name, RoutingStrategy strategy = RoutingStrategy.Bubble) { Name = name; RoutingStrategy = strategy; }
    public override string ToString() => Name;
}

public class RoutedEventArgs : EventArgs
{
    public RoutedEvent? RoutedEvent { get; set; }
    public object? Source { get; set; }
    public object? OriginalSource { get; internal set; }
    public bool Handled { get; set; }
    public RoutedEventArgs() { }
    public RoutedEventArgs(RoutedEvent routedEvent) { RoutedEvent = routedEvent; }
    public RoutedEventArgs(RoutedEvent routedEvent, object source) { RoutedEvent = routedEvent; Source = source; }
    public static RoutedEventArgs Empty => new();
}

public delegate void RoutedEventHandler(object sender, RoutedEventArgs e);

public class RoutedPropertyChangedEventArgs<T> : RoutedEventArgs
{
    public T OldValue { get; }
    public T NewValue { get; }
    public RoutedPropertyChangedEventArgs(T oldValue, T newValue) { OldValue = oldValue; NewValue = newValue; }
}
public delegate void RoutedPropertyChangedEventHandler<T>(object sender, RoutedPropertyChangedEventArgs<T> e);

public class UIElement : Visual
{
    internal ElementHost Host { get; }
    internal UIElement? VisualParent { get; private set; }
    internal List<UIElement> VisualChildren { get; } = new();
    internal FrameworkElement? TemplatedParent { get; set; }

    public UIElement()
    {
        Host = new ElementHost(this);
    }

    internal static DependencyProperty P(string name, Type type, object? def, Type? owner = null) =>
        DependencyProperty.Register(name, type, owner ?? typeof(UIElement), new PropertyMetadata(def));

    public static readonly DependencyProperty VisibilityProperty = P("Visibility", typeof(Visibility), Visibility.Visible);
    public static readonly DependencyProperty OpacityProperty = P("Opacity", typeof(double), 1.0);
    public static readonly DependencyProperty IsEnabledProperty = P("IsEnabled", typeof(bool), true);
    public static readonly DependencyProperty IsHitTestVisibleProperty = P("IsHitTestVisible", typeof(bool), true);
    public static readonly DependencyProperty FocusableProperty = P("Focusable", typeof(bool), false);
    public static readonly DependencyProperty ClipToBoundsProperty = P("ClipToBounds", typeof(bool), false);
    public static readonly DependencyProperty RenderTransformProperty = P("RenderTransform", typeof(Transform), null);
    public static readonly DependencyProperty RenderTransformOriginProperty = P("RenderTransformOrigin", typeof(Point), new Point());
    public static readonly DependencyProperty EffectProperty = P("Effect", typeof(Effect), null);
    public static readonly DependencyProperty IsMouseOverProperty = P("IsMouseOver", typeof(bool), false);
    public static readonly DependencyProperty SnapsToDevicePixelsProperty = P("SnapsToDevicePixels", typeof(bool), false);
    public static readonly DependencyProperty ClipProperty = P("Clip", typeof(Geometry), null);

    public Visibility Visibility { get => Get<Visibility>(VisibilityProperty); set => SetValue(VisibilityProperty, value); }
    public double Opacity { get => Get<double>(OpacityProperty); set => SetValue(OpacityProperty, value); }
    public bool IsEnabled
    {
        get
        {
            if (!Get<bool>(IsEnabledProperty)) return false;
            return VisualParent?.IsEnabled ?? true;
        }
        set => SetValue(IsEnabledProperty, value);
    }
    public bool IsHitTestVisible { get => Get<bool>(IsHitTestVisibleProperty); set => SetValue(IsHitTestVisibleProperty, value); }
    public bool Focusable { get => Get<bool>(FocusableProperty); set => SetValue(FocusableProperty, value); }
    public bool ClipToBounds { get => Get<bool>(ClipToBoundsProperty); set => SetValue(ClipToBoundsProperty, value); }
    public Transform? LayoutTransform
    {
        get => RenderTransform;
        set => RenderTransform = value;
    }
    public Transform? RenderTransform { get => Get<Transform?>(RenderTransformProperty); set => SetValue(RenderTransformProperty, value); }
    public Point RenderTransformOrigin { get => Get<Point>(RenderTransformOriginProperty); set => SetValue(RenderTransformOriginProperty, value); }
    public Effect? Effect { get => Get<Effect?>(EffectProperty); set => SetValue(EffectProperty, value); }
    public Geometry? Clip { get => Get<Geometry?>(ClipProperty); set => SetValue(ClipProperty, value); }
    public bool SnapsToDevicePixels { get => Get<bool>(SnapsToDevicePixelsProperty); set => SetValue(SnapsToDevicePixelsProperty, value); }
    public bool IsMouseOver => Get<bool>(IsMouseOverProperty);
    public bool IsMouseCaptured => Mouse.Captured == this;
    public bool IsKeyboardFocused => Host.IsFocused || NativeFocused;
    public bool IsFocused => IsKeyboardFocused;
    public bool IsKeyboardFocusWithin => Host.IsKeyboardFocusWithin;
    internal virtual bool NativeFocused => false;
    public bool IsVisible
    {
        get
        {
            if (Visibility != Visibility.Visible) return false;
            if (this is Window w) return w.WindowShown;
            return VisualParent?.IsVisible ?? false;
        }
    }

    public Size DesiredSize { get; internal set; }
    public Size RenderSize { get; internal set; }
    internal Rect LayoutRect;
    private Size _lastConstraint;
    private bool _measureValid;
    private bool _arrangeValid;
    internal bool IsLoadedInternal;

    internal void AddVisual(UIElement? child, int index = -1)
    {
        if (child == null) return;
        if (ReferenceEquals(child, this)) throw new InvalidOperationException("An element cannot contain itself.");
        if (child.VisualParent != null)
        {
            if (ReferenceEquals(child.VisualParent, this) && VisualChildren.Contains(child)) return;
            child.VisualParent.RemoveVisual(child);
        }
        child.VisualParent = this;
        if (index < 0 || index > VisualChildren.Count) VisualChildren.Add(child);
        else VisualChildren.Insert(index, child);
        AttachHost(child);
        child.OnAttachedTree();
        InvalidateMeasure();
    }

    internal virtual void AttachHost(UIElement child)
    {
        if (child is Controls.Primitives.Popup) return;
        var i = VisualChildren.IndexOf(child);
        int hostIndex = Host.Layer != null ? 1 : 0;
        for (int j = 0; j < i; j++)
            if (Host.Children.Contains(VisualChildren[j].Host)) hostIndex++;
        Host.Children.Insert(Math.Min(hostIndex, Host.Children.Count), child.Host);
    }

    internal void RemoveVisual(UIElement? child)
    {
        if (child == null || !VisualChildren.Remove(child)) return;
        child.OnDetachedTree();
        Host.Children.Remove(child.Host);
        child.VisualParent = null;
        InvalidateMeasure();
    }

    internal void SetSingleVisual(UIElement? child)
    {
        if (VisualChildren.Count == 1 && ReferenceEquals(VisualChildren[0], child)) return;
        foreach (var old in VisualChildren.ToArray()) RemoveVisual(old);
        if (child != null) AddVisual(child);
    }

    internal void SetVisuals(IEnumerable<UIElement> children)
    {
        var list = children.ToList();
        if (VisualChildren.SequenceEqual(list)) return;
        foreach (var old in VisualChildren.ToArray())
            if (!list.Contains(old)) RemoveVisual(old);
        for (int i = 0; i < list.Count; i++)
        {
            var c = list[i];
            if (!VisualChildren.Contains(c)) AddVisual(c, i);
            else if (VisualChildren.IndexOf(c) != i)
            {
                VisualChildren.Remove(c);
                VisualChildren.Insert(i, c);
            }
        }
        // Keep host order consistent.
        int h = Host.Layer != null ? 1 : 0;
        foreach (var c in VisualChildren)
        {
            if (c is Controls.Primitives.Popup) continue;
            var current = Host.Children.IndexOf(c.Host);
            if (current >= 0 && current != h && h < Host.Children.Count)
                Host.Children.Move(current, h);
            h++;
        }
        InvalidateMeasure();
    }

    internal virtual void OnAttachedTree()
    {
        if (this is FrameworkElement f) f.EnsureInitialized();
        UpdateTriggers();
        foreach (var c in VisualChildren.ToArray()) c.OnAttachedTree();
        if (IsConnected && !IsLoadedInternal)
        {
            IsLoadedInternal = true;
            Dispatcher.BeginInvoke(() =>
            {
                if (IsLoadedInternal) RaiseDirect("Loaded");
            });
        }
        InvalidateMeasure();
        Host.Redraw();
    }

    internal void OnDetachedTree()
    {
        if (IsLoadedInternal)
        {
            IsLoadedInternal = false;
            RaiseDirect("Unloaded");
        }
        foreach (var c in VisualChildren.ToArray()) c.OnDetachedTree();
    }

    internal bool IsConnected
    {
        get
        {
            UIElement e = this;
            while (e.VisualParent != null) e = e.VisualParent;
            if (e is Window w) return w.WindowShown;
            if (e is Controls.Primitives.Popup p) return p.IsOpen;
            return false;
        }
    }

    public void InvalidateVisual() => Host.Redraw();

    public void InvalidateMeasure()
    {
        _measureValid = false;
        _arrangeValid = false;
        Host.InvalidateMeasure();
        for (var p = VisualParent; p != null; p = p.VisualParent)
        {
            if (!p._measureValid && !p._arrangeValid)
            {
                // Continue only if needed; parents may already be invalid.
            }
            p._measureValid = false;
            p._arrangeValid = false;
        }
        VisualParent?.Host.InvalidateMeasure();
        ScheduleRootLayout();
    }

    public void InvalidateArrange()
    {
        for (UIElement? e = this; e != null; e = e.VisualParent)
        {
            e._arrangeValid = false;
            if (e == this) e.Host.InvalidateArrange();
        }
        ScheduleRootLayout();
    }

    private void ScheduleRootLayout()
    {
        UIElement root = this;
        while (root.VisualParent != null) root = root.VisualParent;
        if (root is Window window && window.WindowShown)
            window.QueueLayout();
        else if (root is Controls.Primitives.Popup popup && popup.IsOpen)
            popup.Host.InvalidateArrange();
    }

    public void UpdateLayout()
    {
        InvalidateMeasure();
        if (this is Window w) w.LayoutWindow();
        else Host.UpdateLayout();
    }

    protected virtual Size MeasureCore(Size availableSize) => MeasureOverride(availableSize);
    protected virtual Size MeasureOverride(Size availableSize)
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

    protected virtual Size ArrangeOverride(Size finalSize)
    {
        foreach (var c in VisualChildren) c.Arrange(new Rect(finalSize));
        return finalSize;
    }

    protected virtual void OnRender(DrawingContext dc) { }

    public void Measure(Size availableSize)
    {
        if (Visibility == Visibility.Collapsed)
        {
            DesiredSize = new Size(0, 0);
            return;
        }
        if (this is FrameworkElement fe) fe.EnsureInitialized();
        if (_measureValid && _lastConstraint.Equals(availableSize)) return;
        _lastConstraint = availableSize;
        _measureValid = true;

        var f = this as FrameworkElement;
        var m = f?.Margin ?? default;
        double aw = Math.Max(0, availableSize.Width - m.Horizontal);
        double ah = Math.Max(0, availableSize.Height - m.Vertical);
        if (f != null)
        {
            aw = f.ConstrainWidth(aw);
            ah = f.ConstrainHeight(ah);
        }
        var child = MeasureCore(new Size(aw, ah));
        double w = child.Width, h = child.Height;
        if (double.IsNaN(w)) w = 0;
        if (double.IsNaN(h)) h = 0;
        if (f != null)
        {
            if (!double.IsNaN(f.Width)) w = f.Width;
            if (!double.IsNaN(f.Height)) h = f.Height;
            w = Math.Max(f.MinWidth, Math.Min(f.MaxWidth, w));
            h = Math.Max(f.MinHeight, Math.Min(f.MaxHeight, h));
        }
        w = Math.Min(w, Math.Max(0, availableSize.Width - m.Horizontal));
        h = Math.Min(h, Math.Max(0, availableSize.Height - m.Vertical));
        var desired = new Size(Math.Max(0, w + m.Horizontal), Math.Max(0, h + m.Vertical));
        DesiredSize = desired;
        _arrangeValid = false;
    }

    public void Arrange(Rect finalRect)
    {
        if (Visibility == Visibility.Collapsed)
        {
            Host.IsVisible = false;
            return;
        }
        var f = this as FrameworkElement;
        var m = f?.Margin ?? default;
        double x = finalRect.X + m.Left, y = finalRect.Y + m.Top;
        double w = Math.Max(0, finalRect.Width - m.Horizontal);
        double h = Math.Max(0, finalRect.Height - m.Vertical);

        if (f != null && this is not Window)
        {
            double dw = Math.Max(0, DesiredSize.Width - m.Horizontal);
            double dh = Math.Max(0, DesiredSize.Height - m.Vertical);
            double fw = w, fh = h;
            if (!double.IsNaN(f.Width)) fw = f.Width;
            else if (f.HorizontalAlignment != HorizontalAlignment.Stretch) fw = dw;
            if (!double.IsNaN(f.Height)) fh = f.Height;
            else if (f.VerticalAlignment != VerticalAlignment.Stretch) fh = dh;
            fw = Math.Max(f.MinWidth, Math.Min(f.MaxWidth, fw));
            fh = Math.Max(f.MinHeight, Math.Min(f.MaxHeight, fh));
            fw = Math.Min(fw, w);
            fh = Math.Min(fh, h);

            if (f.HorizontalAlignment == HorizontalAlignment.Center ||
                (f.HorizontalAlignment == HorizontalAlignment.Stretch && !double.IsNaN(f.Width)))
                x += (w - fw) / 2;
            else if (f.HorizontalAlignment == HorizontalAlignment.Right)
                x += w - fw;
            if (f.VerticalAlignment == VerticalAlignment.Center ||
                (f.VerticalAlignment == VerticalAlignment.Stretch && !double.IsNaN(f.Height)))
                y += (h - fh) / 2;
            else if (f.VerticalAlignment == VerticalAlignment.Bottom)
                y += h - fh;
            w = fw; h = fh;
        }

        var old = RenderSize;
        RenderSize = new Size(w, h);
        LayoutRect = new Rect(x, y, w, h);
        Host.IsVisible = Visibility == Visibility.Visible;
        Host.Place(LayoutRect);
        _arrangeValid = true;
        ArrangeOverride(RenderSize);
        if (!old.Equals(RenderSize))
        {
            Host.Redraw();
            if (f != null) f.RaiseSizeChanged(old, RenderSize);
            UpdateTriggers();
        }
    }

    internal Size HostMeasure(Size available)
    {
        if (this is Window window)
        {
            if (window.SizeToContent == SizeToContent.Manual) return available;
            window.EnsureInitialized();
            var constraint = new Size(
                window.SizeToContent is SizeToContent.Width or SizeToContent.WidthAndHeight ? double.PositiveInfinity :
                    !double.IsNaN(window.Width) ? window.Width : available.Width,
                window.SizeToContent is SizeToContent.Height or SizeToContent.WidthAndHeight ? double.PositiveInfinity :
                    !double.IsNaN(window.Height) ? window.Height : available.Height);
            double w = 0, h = 0;
            foreach (var c in VisualChildren)
            {
                c.Measure(constraint);
                w = Math.Max(w, c.DesiredSize.Width);
                h = Math.Max(h, c.DesiredSize.Height);
            }
            return new Size(
                window.SizeToContent is SizeToContent.Width or SizeToContent.WidthAndHeight ? Math.Ceiling(w) :
                    double.IsInfinity(constraint.Width) ? w : constraint.Width,
                window.SizeToContent is SizeToContent.Height or SizeToContent.WidthAndHeight ? Math.Ceiling(h) :
                    double.IsInfinity(constraint.Height) ? h : constraint.Height);
        }
        Measure(available);
        return DesiredSize;
    }

    internal void RenderHost(Avalonia.Media.DrawingContext context)
    {
        var dc = new DrawingContext(context);
        try
        {
            if (Clip != null) dc.PushClip(Clip);
            OnRender(dc);
        }
        catch (Exception ex) when (Environment.GetEnvironmentVariable("NETMONITOR_DEBUG") == "1")
        {
            Console.Error.WriteLine($"Render error in {GetType().Name}: {ex}");
            throw;
        }
        finally { dc.Finish(); }
    }

    public bool Focus()
    {
        return Host.Focus();
    }

    public bool CaptureMouse()
    {
        Mouse.Captured = this;
        Mouse.Pointer?.Capture(Host);
        return true;
    }

    public void ReleaseMouseCapture()
    {
        if (Mouse.Captured == this)
        {
            Mouse.Captured = null;
            Mouse.Pointer?.Capture(null);
        }
    }

    public Point TranslatePoint(Point point, UIElement relativeTo)
    {
        var p = Avalonia.VisualExtensions.TranslatePoint(Host, point.Av, relativeTo.Host);
        return p is { } v ? new Point(v.X, v.Y) : point;
    }

    public Point PointToScreen(Point point)
    {
        var p = Avalonia.VisualExtensions.PointToScreen(Host, point.Av);
        return new Point(p.X, p.Y);
    }

    public Point PointFromScreen(Point point)
    {
        var p = Avalonia.VisualExtensions.PointToClient(Host, new Avalonia.PixelPoint((int)point.X, (int)point.Y));
        return new Point(p.X, p.Y);
    }

    public void BringIntoView()
    {
        for (var p = VisualParent; p != null; p = p.VisualParent)
            if (p is Controls.ScrollViewer sv) sv.ScrollIntoView(this);
    }

    internal override void OnDependencyChanged(DependencyProperty dp, object? oldValue, object? newValue)
    {
        base.OnDependencyChanged(dp, oldValue, newValue);
        switch (dp.Name)
        {
            case "Visibility":
                Host.IsVisible = Visibility == Visibility.Visible;
                break;
            case "Opacity":
                Host.Opacity = Math.Clamp(Opacity, 0, 1);
                break;
            case "IsEnabled":
                Host.IsEnabled = Get<bool>(IsEnabledProperty);
                break;
            case "IsHitTestVisible":
                Host.IsHitTestVisible = IsHitTestVisible;
                break;
            case "Focusable":
                Host.Focusable = Focusable;
                break;
            case "ClipToBounds":
                Host.ClipToBounds = ClipToBounds;
                break;
            case "Cursor":
                Host.Cursor = (newValue as Cursor)?.ToAvalonia();
                break;
            case "RenderTransform":
            case "RenderTransformOrigin":
                if (oldValue is Transform ot) ot.Changed -= UpdateTransform;
                if (RenderTransform is { } rt) rt.Changed = UpdateTransform;
                UpdateTransform();
                break;
            case "Effect":
                Host.Effect = Effect?.ToAvalonia();
                break;
            case "ToolTip":
                UpdateToolTip();
                break;
        }
        PropertyChangedInternal(dp, oldValue, newValue);
        if (dp.Name is "IsMouseOver" or "Opacity" or "Foreground" or "Background" or "BorderBrush" or "Fill" or "Stroke" or "StrokeThickness")
        {
            Host.Redraw();
            if (dp.Name is "Foreground") InvalidateVisualTree();
        }
        else if (dp.Name is not ("IsPressed" or "IsKeyboardFocused"))
        {
            InvalidateMeasure();
            Host.Redraw();
        }
        if (IsInherited(dp.Name))
            foreach (var c in VisualChildren) c.InvalidateInherited();
        UpdateTriggers();
        TemplatedParent?.UpdateTriggers();
    }

    internal static bool IsInherited(string name) =>
        name is "Foreground" or "FontFamily" or "FontSize" or "FontWeight" or "FontStyle" or "DataContext" or "TextAlignment";

    internal void InvalidateInherited()
    {
        InvalidateMeasure();
        Host.Redraw();
    }

    internal void InvalidateVisualTree()
    {
        Host.Redraw();
        foreach (var c in VisualChildren) c.InvalidateVisualTree();
    }

    internal virtual void PropertyChangedInternal(DependencyProperty dp, object? oldValue, object? newValue) { }

    private void UpdateTransform()
    {
        var t = RenderTransform;
        Host.RenderTransform = t == null ? null : new Avalonia.Media.MatrixTransform(t.Value);
        var o = RenderTransformOrigin;
        Host.RenderTransformOrigin = new Avalonia.RelativePoint(o.X, o.Y, Avalonia.RelativeUnit.Relative);
        Host.Redraw();
    }

    internal virtual void UpdateToolTip() { }
    internal virtual void ArrangeNative() { }

    private bool _updatingTriggers;
    internal void UpdateTriggers()
    {
        if (_updatingTriggers) return;
        _updatingTriggers = true;
        try
        {
            if (this is FrameworkElement f) f.ApplyTriggers();
        }
        finally { _updatingTriggers = false; }
    }

    // Events
    private Dictionary<string, Delegate?>? _events;

    internal void AddEvent(string name, Delegate? handler)
    {
        _events ??= new();
        _events.TryGetValue(name, out var existing);
        _events[name] = Delegate.Combine(existing, handler);
    }

    internal void RemoveEvent(string name, Delegate? handler)
    {
        if (_events == null) return;
        if (_events.TryGetValue(name, out var existing))
            _events[name] = Delegate.Remove(existing, handler);
    }

    internal bool HasEvent(string name) => _events != null && _events.TryGetValue(name, out var d) && d != null;

    internal void InvokeEvent(string name, RoutedEventArgs e)
    {
        if (_events != null && _events.TryGetValue(name, out var d) && d != null)
        {
            foreach (var h in d.GetInvocationList())
            {
                if (h is RoutedEventHandler r) r(this, e);
                else if (h is EventHandler eh) eh(this, e);
                else h.DynamicInvoke(this, e);
            }
        }
        OnRoutedEvent(name, e);
    }

    internal virtual void OnRoutedEvent(string name, RoutedEventArgs e) { }

    internal void RaiseDirect(string name, RoutedEventArgs? e = null)
    {
        e ??= new RoutedEventArgs();
        e.Source ??= this;
        e.OriginalSource ??= this;
        InvokeEvent(name, e);
    }

    internal void RaiseBubble(string name, RoutedEventArgs? e = null)
    {
        e ??= new RoutedEventArgs();
        e.Source ??= this;
        e.OriginalSource ??= this;
        for (UIElement? current = this; current != null; current = current.VisualParent)
        {
            current.InvokeEvent(name, e);
            if (e.Handled) break;
        }
    }

    internal void RaiseTunnel(string name, RoutedEventArgs e)
    {
        var path = new List<UIElement>();
        for (UIElement? current = this; current != null; current = current.VisualParent) path.Add(current);
        e.Source ??= this;
        e.OriginalSource ??= this;
        for (int i = path.Count - 1; i >= 0; i--)
        {
            path[i].InvokeEvent(name, e);
            if (e.Handled) break;
        }
    }

    public void RaiseEvent(RoutedEventArgs e)
    {
        var name = e.RoutedEvent?.Name ?? "";
        if (e.RoutedEvent?.RoutingStrategy == RoutingStrategy.Direct) RaiseDirect(name, e);
        else if (e.RoutedEvent?.RoutingStrategy == RoutingStrategy.Tunnel) RaiseTunnel(name, e);
        else RaiseBubble(name, e);
    }

    public void AddHandler(RoutedEvent routedEvent, Delegate handler) => AddEvent(routedEvent.Name, handler);
    public void AddHandler(RoutedEvent routedEvent, Delegate handler, bool handledEventsToo) => AddEvent(routedEvent.Name, handler);
    public void RemoveHandler(RoutedEvent routedEvent, Delegate handler) => RemoveEvent(routedEvent.Name, handler);

    public event MouseEventHandler MouseMove { add => AddEvent("MouseMove", value); remove => RemoveEvent("MouseMove", value); }
    public event MouseEventHandler MouseEnter { add => AddEvent("MouseEnter", value); remove => RemoveEvent("MouseEnter", value); }
    public event MouseEventHandler MouseLeave { add => AddEvent("MouseLeave", value); remove => RemoveEvent("MouseLeave", value); }
    public event MouseButtonEventHandler MouseLeftButtonDown { add => AddEvent("MouseLeftButtonDown", value); remove => RemoveEvent("MouseLeftButtonDown", value); }
    public event MouseButtonEventHandler MouseLeftButtonUp { add => AddEvent("MouseLeftButtonUp", value); remove => RemoveEvent("MouseLeftButtonUp", value); }
    public event MouseButtonEventHandler MouseRightButtonDown { add => AddEvent("MouseRightButtonDown", value); remove => RemoveEvent("MouseRightButtonDown", value); }
    public event MouseButtonEventHandler MouseRightButtonUp { add => AddEvent("MouseRightButtonUp", value); remove => RemoveEvent("MouseRightButtonUp", value); }
    public event MouseButtonEventHandler MouseDown { add => AddEvent("MouseDown", value); remove => RemoveEvent("MouseDown", value); }
    public event MouseButtonEventHandler MouseUp { add => AddEvent("MouseUp", value); remove => RemoveEvent("MouseUp", value); }
    public event MouseButtonEventHandler PreviewMouseLeftButtonDown { add => AddEvent("PreviewMouseLeftButtonDown", value); remove => RemoveEvent("PreviewMouseLeftButtonDown", value); }
    public event MouseButtonEventHandler PreviewMouseLeftButtonUp { add => AddEvent("PreviewMouseLeftButtonUp", value); remove => RemoveEvent("PreviewMouseLeftButtonUp", value); }
    public event MouseButtonEventHandler PreviewMouseRightButtonDown { add => AddEvent("PreviewMouseRightButtonDown", value); remove => RemoveEvent("PreviewMouseRightButtonDown", value); }
    public event MouseButtonEventHandler PreviewMouseRightButtonUp { add => AddEvent("PreviewMouseRightButtonUp", value); remove => RemoveEvent("PreviewMouseRightButtonUp", value); }
    public event MouseButtonEventHandler PreviewMouseDown { add => AddEvent("PreviewMouseDown", value); remove => RemoveEvent("PreviewMouseDown", value); }
    public event MouseButtonEventHandler PreviewMouseUp { add => AddEvent("PreviewMouseUp", value); remove => RemoveEvent("PreviewMouseUp", value); }
    public event MouseWheelEventHandler MouseWheel { add => AddEvent("MouseWheel", value); remove => RemoveEvent("MouseWheel", value); }
    public event MouseWheelEventHandler PreviewMouseWheel { add => AddEvent("PreviewMouseWheel", value); remove => RemoveEvent("PreviewMouseWheel", value); }
    public event KeyEventHandler KeyDown { add => AddEvent("KeyDown", value); remove => RemoveEvent("KeyDown", value); }
    public event KeyEventHandler KeyUp { add => AddEvent("KeyUp", value); remove => RemoveEvent("KeyUp", value); }
    public event KeyEventHandler PreviewKeyDown { add => AddEvent("PreviewKeyDown", value); remove => RemoveEvent("PreviewKeyDown", value); }
    public event KeyEventHandler PreviewKeyUp { add => AddEvent("PreviewKeyUp", value); remove => RemoveEvent("PreviewKeyUp", value); }
    public event RoutedEventHandler GotFocus { add => AddEvent("GotFocus", value); remove => RemoveEvent("GotFocus", value); }
    public event RoutedEventHandler LostFocus { add => AddEvent("LostFocus", value); remove => RemoveEvent("LostFocus", value); }
    public event RoutedEventHandler LostMouseCapture { add => AddEvent("LostMouseCapture", value); remove => RemoveEvent("LostMouseCapture", value); }

    protected virtual void OnMouseMove(MouseEventArgs e) { }
    protected virtual void OnMouseEnter(MouseEventArgs e) { }
    protected virtual void OnMouseLeave(MouseEventArgs e) { }
    protected virtual void OnMouseLeftButtonDown(MouseButtonEventArgs e) { }
    protected virtual void OnMouseLeftButtonUp(MouseButtonEventArgs e) { }
    protected virtual void OnMouseRightButtonDown(MouseButtonEventArgs e) { }
    protected virtual void OnMouseRightButtonUp(MouseButtonEventArgs e) { }
    protected virtual void OnMouseDown(MouseButtonEventArgs e) { }
    protected virtual void OnMouseUp(MouseButtonEventArgs e) { }
    protected virtual void OnMouseWheel(MouseWheelEventArgs e) { }
    protected virtual void OnKeyDown(KeyEventArgs e) { }
    protected virtual void OnKeyUp(KeyEventArgs e) { }
    protected virtual void OnPreviewKeyDown(KeyEventArgs e) { }
    protected virtual void OnGotFocus(RoutedEventArgs e) { }
    protected virtual void OnLostFocus(RoutedEventArgs e) { }

    internal void DispatchVirtual(string name, RoutedEventArgs e)
    {
        switch (name)
        {
            case "MouseMove": OnMouseMove((MouseEventArgs)e); break;
            case "MouseEnter": OnMouseEnter((MouseEventArgs)e); break;
            case "MouseLeave": OnMouseLeave((MouseEventArgs)e); break;
            case "MouseLeftButtonDown": OnMouseLeftButtonDown((MouseButtonEventArgs)e); break;
            case "MouseLeftButtonUp": OnMouseLeftButtonUp((MouseButtonEventArgs)e); break;
            case "MouseRightButtonDown": OnMouseRightButtonDown((MouseButtonEventArgs)e); break;
            case "MouseRightButtonUp": OnMouseRightButtonUp((MouseButtonEventArgs)e); break;
            case "MouseDown": OnMouseDown((MouseButtonEventArgs)e); break;
            case "MouseUp": OnMouseUp((MouseButtonEventArgs)e); break;
            case "MouseWheel": OnMouseWheel((MouseWheelEventArgs)e); break;
            case "KeyDown": OnKeyDown((KeyEventArgs)e); break;
            case "KeyUp": OnKeyUp((KeyEventArgs)e); break;
            case "PreviewKeyDown": OnPreviewKeyDown((KeyEventArgs)e); break;
            case "GotFocus": OnGotFocus(e); break;
            case "LostFocus": OnLostFocus(e); break;
        }
        HandleInput(name, e);
    }

    internal virtual void HandleInput(string name, RoutedEventArgs e) { }

    internal void RouteInput(string name, RoutedEventArgs e, bool tunnel = false, bool direct = false)
    {
        e.Source ??= this;
        e.OriginalSource ??= this;
        if (direct)
        {
            DispatchVirtual(name, e);
            InvokeEvent(name, e);
            return;
        }
        if (tunnel)
        {
            var path = new List<UIElement>();
            for (UIElement? c = this; c != null; c = c.VisualParent) path.Add(c);
            for (int i = path.Count - 1; i >= 0; i--)
            {
                path[i].DispatchVirtual(name, e);
                path[i].InvokeEvent(name, e);
                if (e.Handled) break;
            }
            return;
        }
        for (UIElement? c = this; c != null; c = c.VisualParent)
        {
            c.DispatchVirtual(name, e);
            c.InvokeEvent(name, e);
            if (e.Handled) break;
        }
    }

    public void BeginAnimation(DependencyProperty dp, AnimationTimeline? animation) => AnimationTimeline.Start(this, dp, animation);
}

internal sealed class ElementHost : Avalonia.Controls.Panel
{
    internal readonly UIElement Owner;
    private Rect _placed;

    public ElementHost(UIElement owner)
    {
        Owner = owner;
        Background = Avalonia.Media.Brushes.Transparent;
        // The compatibility layer calculates alignment itself. Stretch preserves its final size.
        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch;
        UseLayoutRounding = false;
        InputBridge.Attach(this);
        EnsureLayer();
    }

    internal void Redraw()
    {
        Layer?.InvalidateVisual();
        base.InvalidateVisual();
    }

    internal void Place(Rect rect)
    {
        _placed = rect;
        Arrange(rect.Av);
    }

    protected override Avalonia.Size MeasureCore(Avalonia.Size availableSize)
    {
        if (Owner is Window || IsRoot)
        {
            var s = Owner.HostMeasure(new Size(availableSize.Width, availableSize.Height));
            return new Avalonia.Size(s.Width, s.Height);
        }
        // Child layout is driven by the parent compatibility element.
        var d = Owner.DesiredSize;
        return new Avalonia.Size(Math.Max(0, Owner.RenderSize.Width), Math.Max(0, Owner.RenderSize.Height));
    }

    internal bool IsRoot;

    private bool _arrangingRoot;

    protected override Avalonia.Size ArrangeOverride(Avalonia.Size finalSize)
    {
        if (Layer != null)
        {
            Layer.Measure(finalSize);
            Layer.Arrange(new Avalonia.Rect(finalSize));
        }
        if (Owner is Window w)
        {
            w.ArrangeWindow(new Size(finalSize.Width, finalSize.Height));
        }
        else if (IsRoot && !_arrangingRoot)
        {
            _arrangingRoot = true;
            try
            {
                Owner.Measure(new Size(finalSize.Width, finalSize.Height));
                Owner.Arrange(new Rect(new Size(finalSize.Width, finalSize.Height)));
            }
            finally { _arrangingRoot = false; }
        }
        else
        {
            foreach (var c in Owner.VisualChildren)
                if (c is not Controls.Primitives.Popup && c.Visibility != Visibility.Collapsed)
                    c.Host.Arrange(c.LayoutRect.Av);
            Owner.ArrangeNative();
        }
        return finalSize;
    }

    internal RenderLayer? Layer;

    internal void EnsureLayer()
    {
        if (Layer != null) return;
        Layer = new RenderLayer(Owner);
        Children.Insert(0, Layer);
    }
}

internal sealed class RenderLayer : Avalonia.Controls.Control
{
    private readonly UIElement _owner;
    public RenderLayer(UIElement owner)
    {
        _owner = owner;
        IsHitTestVisible = false;
        ZIndex = -1;
        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch;
    }

    public override void Render(Avalonia.Media.DrawingContext context) => _owner.RenderHost(context);
}
