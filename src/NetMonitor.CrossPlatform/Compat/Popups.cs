using System.Collections;
using System.Windows.Input;
using System.Windows.Media;

namespace System.Windows.Controls.Primitives;

public enum PlacementMode { Absolute, Relative, Bottom, Center, Right, AbsolutePoint, RelativePoint, Mouse, MousePoint, Left, Top, Custom }
public enum PopupAnimation { None, Fade, Slide, Scroll }

public class Popup : FrameworkElement
{
    public static readonly DependencyProperty IsOpenProperty = P("IsOpen", typeof(bool), false, typeof(Popup));
    internal static readonly List<Popup> OpenPopups = new();

    private UIElement? _child;
    private Avalonia.Controls.Primitives.Popup? _popup;
    private PopupContentHost? _contentHost;

    public bool IsOpen { get => Get<bool>(IsOpenProperty); set => SetValue(IsOpenProperty, value); }
    public UIElement? PlacementTarget { get; set; }
    public PlacementMode Placement { get; set; } = PlacementMode.Bottom;
    public double HorizontalOffset { get; set; }
    public double VerticalOffset { get; set; }
    public bool AllowsTransparency { get; set; }
    public bool StaysOpen { get; set; } = true;
    public PopupAnimation PopupAnimation { get; set; }
    public event EventHandler? Opened;
    public event EventHandler? Closed;

    public UIElement? Child
    {
        get => _child;
        set
        {
            if (ReferenceEquals(_child, value)) return;
            if (_child != null) RemoveVisual(_child);
            _child = value;
            if (_child != null)
            {
                AddVisual(_child);
                _child.Host.IsRoot = true;
            }
            if (_contentHost != null) _contentHost.SetChild(_child);
        }
    }

    internal override void AttachHost(UIElement child)
    {
        // Popup content is displayed in a separate Avalonia popup.
    }

    protected override Size MeasureOverride(Size availableSize) => new Size();
    protected override Size ArrangeOverride(Size finalSize) => finalSize;

    internal override void PropertyChangedInternal(DependencyProperty dp, object? oldValue, object? newValue)
    {
        base.PropertyChangedInternal(dp, oldValue, newValue);
        if (dp == IsOpenProperty && !Equals(oldValue, newValue))
        {
            if (IsOpen) OpenPopup();
            else ClosePopup();
        }
    }

    internal UIElement? Target => PlacementTarget ?? VisualParent ?? TemplatedParent;

    private void OpenPopup()
    {
        var target = Target;
        if (target == null || _child == null) return;

        // Keep the Avalonia popup attached to the target's logical tree.
        if (_popup == null)
        {
            _contentHost = new PopupContentHost();
            _popup = new Avalonia.Controls.Primitives.Popup
            {
                Child = _contentHost,
                IsLightDismissEnabled = false,
                WindowManagerAddShadowHint = false
            };
        }
        _contentHost!.SetChild(_child);

        var anchor = target.Host;
        if (_popup.Parent is Avalonia.Controls.Panel previous && !ReferenceEquals(previous, anchor))
            previous.Children.Remove(_popup);
        if (_popup.Parent == null) anchor.Children.Add(_popup);

        _popup.PlacementTarget = anchor;
        _popup.HorizontalOffset = HorizontalOffset;
        _popup.VerticalOffset = VerticalOffset;
        _popup.Placement = Placement switch
        {
            PlacementMode.Right => Avalonia.Controls.PlacementMode.RightEdgeAlignedTop,
            PlacementMode.Left => Avalonia.Controls.PlacementMode.LeftEdgeAlignedTop,
            PlacementMode.Top => Avalonia.Controls.PlacementMode.Top,
            PlacementMode.Center => Avalonia.Controls.PlacementMode.Center,
            PlacementMode.MousePoint or PlacementMode.Mouse => Avalonia.Controls.PlacementMode.Pointer,
            _ => Avalonia.Controls.PlacementMode.BottomEdgeAlignedLeft
        };

        if (!OpenPopups.Contains(this)) OpenPopups.Add(this);
        _popup.IsOpen = true;
        _child.OnAttachedTree();
        Opened?.Invoke(this, EventArgs.Empty);
    }

    private void ClosePopup()
    {
        OpenPopups.Remove(this);
        if (_popup != null) _popup.IsOpen = false;
        _child?.OnDetachedTree();
        Closed?.Invoke(this, EventArgs.Empty);
    }

    internal bool ContainsElement(UIElement? e)
    {
        for (var c = e; c != null; c = c.VisualParent)
            if (ReferenceEquals(c, this)) return true;
        return false;
    }

    internal static void DismissOutside(UIElement source)
    {
        foreach (var p in Enumerable.Reverse(OpenPopups.ToArray()))
        {
            if (p.StaysOpen) continue;
            if (p.ContainsElement(source)) continue;
            if (p.PlacementTarget != null && IsDescendant(source, p.PlacementTarget)) continue;
            // Keep parent menus open when interacting with a submenu.
            bool childHit = OpenPopups.Any(o => o != p && o.ContainsElement(source) && IsDescendant(o, p));
            if (childHit) continue;
            p.IsOpen = false;
        }
    }

    private static bool IsDescendant(UIElement? e, UIElement parent)
    {
        for (var c = e; c != null; c = c.VisualParent)
            if (ReferenceEquals(c, parent)) return true;
        return false;
    }

    internal static void CloseAllMenus()
    {
        foreach (var p in Enumerable.Reverse(OpenPopups.ToArray()))
            if (!p.StaysOpen) p.IsOpen = false;
    }
}

internal sealed class PopupContentHost : Avalonia.Controls.Panel
{
    private UIElement? _child;

    public void SetChild(UIElement? child)
    {
        if (ReferenceEquals(child, _child)) return;
        Children.Clear();
        _child = child;
        if (child != null)
        {
            if (child.Host.Parent is Avalonia.Controls.Panel p) p.Children.Remove(child.Host);
            Children.Add(child.Host);
        }
    }

    protected override Avalonia.Size MeasureOverride(Avalonia.Size availableSize)
    {
        if (_child == null) return default;
        _child.Measure(new Size(availableSize.Width, availableSize.Height));
        return new Avalonia.Size(_child.DesiredSize.Width, _child.DesiredSize.Height);
    }

    protected override Avalonia.Size ArrangeOverride(Avalonia.Size finalSize)
    {
        _child?.Arrange(new Rect(new Size(finalSize.Width, finalSize.Height)));
        return finalSize;
    }
}

public abstract class Selector : ItemsControl
{
    public static readonly DependencyProperty SelectedItemProperty = P("SelectedItem", typeof(object), null, typeof(Selector));
    public static readonly DependencyProperty SelectedIndexProperty = P("SelectedIndex", typeof(int), -1, typeof(Selector));
    public static readonly DependencyProperty SelectedValueProperty = P("SelectedValue", typeof(object), null, typeof(Selector));

    private bool _changing;
    public string? SelectedValuePath { get; set; }
    public event SelectionChangedEventHandler SelectionChanged { add => AddEvent("SelectionChanged", value); remove => RemoveEvent("SelectionChanged", value); }

    public object? SelectedItem
    {
        get => GetValue(SelectedItemProperty);
        set => ChangeSelection(value);
    }

    public int SelectedIndex
    {
        get
        {
            var item = SelectedItem;
            if (item == null) return -1;
            var items = CurrentItems;
            int i = items.FindIndex(x => ReferenceEquals(x, item));
            return i >= 0 ? i : items.IndexOf(item);
        }
        set
        {
            var items = CurrentItems;
            ChangeSelection(value >= 0 && value < items.Count ? items[value] : null);
        }
    }

    public object? SelectedValue
    {
        get
        {
            var item = SelectedItem;
            if (item == null) return null;
            return string.IsNullOrEmpty(SelectedValuePath) ? item : PropertyAccess.Get(item, SelectedValuePath);
        }
        set
        {
            if (string.IsNullOrEmpty(SelectedValuePath)) { SelectedItem = value; return; }
            var match = CurrentItems.FirstOrDefault(i => i != null && ConvertValue.Matches(PropertyAccess.Get(i, SelectedValuePath), value));
            ChangeSelection(match);
        }
    }

    public IList SelectedItems => SelectedItem == null ? new ArrayList() : new ArrayList { SelectedItem };

    internal void ChangeSelection(object? value)
    {
        if (_changing) return;
        var old = GetValue(SelectedItemProperty);
        if (Equals(old, value)) 
        {
            SyncContainers();
            return;
        }
        _changing = true;
        try
        {
            Put(SelectedItemProperty, ValuePriority.Local, value);
            var items = CurrentItems;
            Put(SelectedIndexProperty, ValuePriority.Local, value == null ? -1 : items.IndexOf(value));
            SyncContainers();
        }
        finally { _changing = false; }
        WriteTwoWay(SelectedItemProperty, value);
        WriteTwoWay(SelectedValueProperty, SelectedValue);
        OnSelectionChanged(old, value);
        RaiseBubble("SelectionChanged", new SelectionChangedEventArgs(
            old == null ? new ArrayList() : new ArrayList { old },
            value == null ? new ArrayList() : new ArrayList { value }));
    }

    private void WriteTwoWay(DependencyProperty dp, object? value)
    {
        // Selection bindings are updated by the binding system when the property is replaced;
        // preserve the original binding if one exists.
    }

    internal override void PropertyChangedInternal(DependencyProperty dp, object? oldValue, object? newValue)
    {
        base.PropertyChangedInternal(dp, oldValue, newValue);
        if (_changing) return;
        if (dp == SelectedIndexProperty && newValue is int index)
        {
            var items = CurrentItems;
            ChangeSelection(index >= 0 && index < items.Count ? items[index] : null);
        }
        else if (dp == SelectedValueProperty)
        {
            var match = string.IsNullOrEmpty(SelectedValuePath)
                ? newValue
                : CurrentItems.FirstOrDefault(i => i != null && ConvertValue.Matches(PropertyAccess.Get(i, SelectedValuePath), newValue));
            ChangeSelection(match);
        }
        else if (dp == SelectedItemProperty)
        {
            SyncContainers();
            OnSelectionChanged(oldValue, newValue);
            RaiseBubble("SelectionChanged", new SelectionChangedEventArgs(
                oldValue == null ? new ArrayList() : new ArrayList { oldValue },
                newValue == null ? new ArrayList() : new ArrayList { newValue }));
        }
    }

    internal virtual void OnSelectionChanged(object? oldValue, object? newValue) { }

    private void SyncContainers()
    {
        bool previous = _changing;
        _changing = true;
        try
        {
            foreach (var c in Containers)
                if (c is ListBoxItem item)
                    item.IsSelected = ContainerItems.TryGetValue(c, out var value) && value != null && Equals(value, GetValue(SelectedItemProperty));
        }
        finally { _changing = previous; }
    }

    protected override void PrepareContainer(UIElement container, object? item)
    {
        base.PrepareContainer(container, item);
        if (container is ListBoxItem li)
        {
            li.OwnerSelector = this;
            if (item is ListBoxItem own && own.IsSelected && GetValue(SelectedItemProperty) == null)
            {
                ChangeSelection(own);
            }
            bool previous = _changing;
            _changing = true;
            try { li.IsSelected = item != null && Equals(item, GetValue(SelectedItemProperty)); }
            finally { _changing = previous; }
        }
    }

    internal void ContainerSelectionChanged(ListBoxItem container)
    {
        if (_changing) return;
        var item = ContainerItems.TryGetValue(container, out var v) ? v : container;
        if (container.IsSelected) ChangeSelection(item);
        else if (Equals(SelectedItem, item)) ChangeSelection(null);
    }

    internal virtual void SelectContainer(ListBoxItem container)
    {
        var item = ContainerItems.TryGetValue(container, out var v) ? v : container;
        ChangeSelection(item);
    }

    internal override void OnItemsChanged()
    {
        var selected = GetValue(SelectedItemProperty);
        if (selected != null && !CurrentItems.Contains(selected))
            ChangeSelection(null);
    }
}

public abstract class RangeBase : Control
{
    public static readonly DependencyProperty MinimumProperty = P("Minimum", typeof(double), 0.0, typeof(RangeBase));
    public static readonly DependencyProperty MaximumProperty = P("Maximum", typeof(double), 1.0, typeof(RangeBase));
    public static readonly DependencyProperty ValueProperty = P("Value", typeof(double), 0.0, typeof(RangeBase));
    public double Minimum { get => Get<double>(MinimumProperty); set => SetValue(MinimumProperty, value); }
    public double Maximum { get => Get<double>(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public double Value { get => Get<double>(ValueProperty); set => SetValue(ValueProperty, Math.Clamp(value, Minimum, Math.Max(Minimum, Maximum))); }
    public double SmallChange { get; set; } = 0.1;
    public double LargeChange { get; set; } = 1;
    public event RoutedPropertyChangedEventHandler<double> ValueChanged { add => AddEvent("ValueChanged", value); remove => RemoveEvent("ValueChanged", value); }

    internal override void PropertyChangedInternal(DependencyProperty dp, object? oldValue, object? newValue)
    {
        base.PropertyChangedInternal(dp, oldValue, newValue);
        if (dp == ValueProperty && !Equals(oldValue, newValue))
        {
            RaiseBubble("ValueChanged", new RoutedPropertyChangedEventArgs<double>(
                oldValue is double o ? o : 0, newValue is double n ? n : 0));
        }
    }
}

public class ScrollBar : RangeBase
{
    public static readonly DependencyProperty OrientationProperty = P("Orientation", typeof(Orientation), Orientation.Vertical, typeof(ScrollBar));
    public Orientation Orientation { get => Get<Orientation>(OrientationProperty); set => SetValue(OrientationProperty, value); }
    public double ViewportSize { get; set; }
    private double? _dragStart;
    private double _dragValue;

    public override void OnApplyTemplate() { }

    internal void SetRange(double min, double max, double viewport, double value)
    {
        Minimum = min;
        Maximum = Math.Max(min, max);
        ViewportSize = viewport;
        if (Math.Abs(Value - value) > 0.001) Value = value;
        InvalidateVisual();
    }

    private Rect ThumbRect()
    {
        bool v = Orientation == Orientation.Vertical;
        double length = v ? RenderSize.Height : RenderSize.Width;
        double total = Maximum - Minimum + ViewportSize;
        double thumb = total <= 0 ? length : Math.Max(20, length * ViewportSize / total);
        thumb = Math.Min(length, thumb);
        double fraction = Maximum > Minimum ? (Value - Minimum) / (Maximum - Minimum) : 0;
        double pos = (length - thumb) * fraction;
        return v ? new Rect(1, pos + 1, Math.Max(0, RenderSize.Width - 2), Math.Max(0, thumb - 2))
                 : new Rect(pos + 1, 1, Math.Max(0, thumb - 2), Math.Max(0, RenderSize.Height - 2));
    }

    protected override Size MeasureOverride(Size availableSize) =>
        Orientation == Orientation.Vertical ? new Size(8, 0) : new Size(0, 8);

    protected override Size ArrangeOverride(Size finalSize) => finalSize;

    protected override void OnRender(DrawingContext dc)
    {
        if (Maximum <= Minimum) return;
        var brush = TryFindResource(IsMouseOver ? "ThumbHoverBrush" : "ThumbBrush") as Brush ?? Brushes.Gray;
        dc.DrawRoundedRectangle(brush, null, ThumbRect(), 3, 3);
    }

    internal override void HandleInput(string name, RoutedEventArgs e)
    {
        if (e is not MouseEventArgs m) return;
        bool v = Orientation == Orientation.Vertical;
        var p = m.GetPosition(this);
        double pos = v ? p.Y : p.X;
        if (name == "MouseLeftButtonDown")
        {
            var thumb = ThumbRect();
            if (thumb.Contains(p))
            {
                _dragStart = pos;
                _dragValue = Value;
                CaptureMouse();
            }
            else
            {
                double start = v ? thumb.Top : thumb.Left;
                Value += pos < start ? -ViewportSize : ViewportSize;
            }
            e.Handled = true;
        }
        else if (name == "MouseMove" && _dragStart is { } start)
        {
            var thumb = ThumbRect();
            double length = v ? RenderSize.Height - thumb.Height : RenderSize.Width - thumb.Width;
            if (length > 0) Value = _dragValue + (pos - start) / length * (Maximum - Minimum);
            e.Handled = true;
        }
        else if (name == "MouseLeftButtonUp" && _dragStart != null)
        {
            _dragStart = null;
            ReleaseMouseCapture();
            e.Handled = true;
        }
    }
}

public class Track : FrameworkElement
{
    public Thumb? Thumb { get; set; }
    public RepeatButton? DecreaseRepeatButton { get; set; }
    public RepeatButton? IncreaseRepeatButton { get; set; }
    public bool IsDirectionReversed { get; set; }
    public Orientation Orientation { get; set; }

    internal override void OnEnsureInitialized()
    {
        var children = new List<UIElement>();
        if (DecreaseRepeatButton != null) children.Add(DecreaseRepeatButton);
        if (IncreaseRepeatButton != null) children.Add(IncreaseRepeatButton);
        if (Thumb != null) children.Add(Thumb);
        SetVisuals(children);
    }

    private RangeBase? Range => TemplatedParent as RangeBase;

    protected override Size MeasureOverride(Size availableSize)
    {
        OnEnsureInitialized();
        Thumb?.Measure(availableSize);
        double h = Thumb?.DesiredSize.Height ?? 16;
        DecreaseRepeatButton?.Measure(new Size(availableSize.Width, h));
        IncreaseRepeatButton?.Measure(new Size(availableSize.Width, h));
        return new Size(Thumb?.DesiredSize.Width ?? 0, h);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var range = Range;
        double fraction = 0;
        if (range != null && range.Maximum > range.Minimum)
            fraction = (range.Value - range.Minimum) / (range.Maximum - range.Minimum);
        if (IsDirectionReversed) fraction = 1 - fraction;
        double tw = Thumb?.DesiredSize.Width ?? 0;
        double x = fraction * Math.Max(0, finalSize.Width - tw);
        DecreaseRepeatButton?.Arrange(new Rect(0, 0, x + tw / 2, finalSize.Height));
        IncreaseRepeatButton?.Arrange(new Rect(x + tw / 2, 0, Math.Max(0, finalSize.Width - x - tw / 2), finalSize.Height));
        Thumb?.Arrange(new Rect(x, 0, tw, finalSize.Height));
        return finalSize;
    }
}
