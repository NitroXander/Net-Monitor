using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace System.Windows.Controls;

public class ComboBoxItem : ListBoxItem
{
    internal override void HandleInput(string name, RoutedEventArgs e)
    {
        if (name == "MouseLeftButtonUp" && IsEnabled && OwnerSelector is ComboBox combo)
        {
            combo.SelectContainer(this);
            combo.IsDropDownOpen = false;
            e.Handled = true;
        }
    }
}

public class ComboBox : Selector
{
    public static readonly DependencyProperty IsDropDownOpenProperty = P("IsDropDownOpen", typeof(bool), false, typeof(ComboBox));
    public static readonly DependencyProperty MaxDropDownHeightProperty = P("MaxDropDownHeight", typeof(double), 300.0, typeof(ComboBox));
    public bool IsDropDownOpen { get => Get<bool>(IsDropDownOpenProperty); set => SetValue(IsDropDownOpenProperty, value); }
    public double MaxDropDownHeight { get => Get<double>(MaxDropDownHeightProperty); set => SetValue(MaxDropDownHeightProperty, value); }
    public object? SelectionBoxItem => SelectedItem is ComboBoxItem ci ? ci.Content : SelectedItem;
    public DataTemplate? SelectionBoxItemTemplate => SelectedItem is ComboBoxItem ? null : ItemTemplate;
    public string Text => SelectionBoxItem?.ToString() ?? "";
    public bool IsEditable { get; set; }

    public ComboBox() { Focusable = true; }

    protected override bool IsItemItsOwnContainer(object? item) => item is ComboBoxItem;
    protected override UIElement GetContainerForItem(object? item) => new ComboBoxItem();

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_Popup") is Popup popup)
        {
            popup.PlacementTarget = this;
            popup.StaysOpen = false;
        }
    }

    internal override void HandleInput(string name, RoutedEventArgs e)
    {
        if (!IsEnabled) return;
        if (name == "MouseLeftButtonDown")
        {
            if (e.OriginalSource is UIElement source)
            {
                for (UIElement? c = source; c != null && c != this; c = c.VisualParent)
                    if (c is Popup) return;
            }
            IsDropDownOpen = !IsDropDownOpen;
            Focus();
            e.Handled = true;
        }
        else if (name == "KeyDown")
        {
            var k = (KeyEventArgs)e;
            if (k.Key == Key.Down && SelectedIndex < CurrentItems.Count - 1) { SelectedIndex++; e.Handled = true; }
            else if (k.Key == Key.Up && SelectedIndex > 0) { SelectedIndex--; e.Handled = true; }
            else if (k.Key == Key.Escape && IsDropDownOpen) { IsDropDownOpen = false; e.Handled = true; }
            else if (k.Key is Key.Enter or Key.Space) { IsDropDownOpen = !IsDropDownOpen; e.Handled = true; }
        }
    }

    internal override void OnSelectionChanged(object? oldValue, object? newValue)
    {
        RefreshTemplate();
    }

    private void RefreshTemplate()
    {
        void Walk(UIElement root)
        {
            foreach (var c in root.VisualChildren)
            {
                if (c is ContentPresenter p && ReferenceEquals(p.TemplatedParent, this))
                    p.RefreshOwnerContent();
                Walk(c);
            }
        }
        Walk(this);
        InvalidateMeasure();
    }

    internal override void PropertyChangedInternal(DependencyProperty dp, object? oldValue, object? newValue)
    {
        base.PropertyChangedInternal(dp, oldValue, newValue);
        if (dp == IsDropDownOpenProperty)
        {
            if (IsDropDownOpen) EnsureItems();
            RaiseDirect(IsDropDownOpen ? "DropDownOpened" : "DropDownClosed");
        }
    }
}

public class ContextMenu : ItemsControl
{
    private Popup? _popup;
    private bool _open;
    public UIElement? PlacementTarget { get; set; }
    public PlacementMode Placement { get; set; } = PlacementMode.MousePoint;
    public double HorizontalOffset { get; set; }
    public double VerticalOffset { get; set; }
    public bool StaysOpen { get; set; }
    public bool OverridesDefaultStyle { get; set; }
    public bool HasDropShadow { get; set; }
    public event RoutedEventHandler Opened { add => AddEvent("Opened", value); remove => RemoveEvent("Opened", value); }
    public event RoutedEventHandler Closed { add => AddEvent("Closed", value); remove => RemoveEvent("Closed", value); }

    public bool IsOpen
    {
        get => _open;
        set
        {
            if (_open == value) return;
            _open = value;
            if (value) OpenMenu();
            else CloseMenu();
        }
    }

    protected override bool IsItemItsOwnContainer(object? item) => item is MenuItem or Separator;
    protected override UIElement GetContainerForItem(object? item) => new MenuItem();

    protected override void PrepareContainer(UIElement container, object? item)
    {
        if (container is MenuItem mi)
        {
            mi.ParentMenu = this;
            if (!ReferenceEquals(container, item)) mi.Header = item;
        }
        else base.PrepareContainer(container, item);
    }

    private void OpenMenu()
    {
        Popup.CloseAllMenus();
        EnsureInitialized();
        EnsureItems();
        _popup = new Popup
        {
            PlacementTarget = PlacementTarget,
            Placement = Placement,
            HorizontalOffset = HorizontalOffset,
            VerticalOffset = VerticalOffset,
            StaysOpen = StaysOpen
        };
        if (PlacementTarget is FrameworkElement target)
            DataContext ??= target.DataContext;
        _popup.Child = this;
        _popup.Closed += (_, _) =>
        {
            if (_open)
            {
                _open = false;
                RaiseDirect("Closed");
            }
        };
        _popup.IsOpen = true;
        RaiseDirect("Opened");
    }

    private void CloseMenu()
    {
        if (_popup != null) _popup.IsOpen = false;
        RaiseDirect("Closed");
    }

    internal void CloseAll()
    {
        IsOpen = false;
    }
}

public class MenuItem : ItemsControl
{
    public static readonly DependencyProperty HeaderProperty = P("Header", typeof(object), null, typeof(MenuItem));
    public static readonly DependencyProperty IconProperty = P("Icon", typeof(object), null, typeof(MenuItem));
    public static readonly DependencyProperty IsCheckedProperty = P("IsChecked", typeof(bool), false, typeof(MenuItem));
    public static readonly DependencyProperty IsHighlightedProperty = P("IsHighlighted", typeof(bool), false, typeof(MenuItem));
    public static readonly DependencyProperty IsSubmenuOpenProperty = P("IsSubmenuOpen", typeof(bool), false, typeof(MenuItem));
    public static readonly DependencyProperty InputGestureTextProperty = P("InputGestureText", typeof(string), "", typeof(MenuItem));

    public object? Header { get => GetValue(HeaderProperty); set => SetValue(HeaderProperty, value); }
    public object? Icon { get => GetValue(IconProperty); set => SetValue(IconProperty, value); }
    public bool IsChecked { get => Get<bool>(IsCheckedProperty); set => SetValue(IsCheckedProperty, value); }
    public bool IsHighlighted => Get<bool>(IsHighlightedProperty);
    public bool IsSubmenuOpen { get => Get<bool>(IsSubmenuOpenProperty); set => SetValue(IsSubmenuOpenProperty, value); }
    public string InputGestureText { get => Get<string>(InputGestureTextProperty) ?? ""; set => SetValue(InputGestureTextProperty, value); }
    public bool IsCheckable { get; set; }
    public bool StaysOpenOnClick { get; set; }
    public static object SeparatorStyleKey { get; } = new object();

    internal ContextMenu? ParentMenu;
    public event RoutedEventHandler Click { add => AddEvent("Click", value); remove => RemoveEvent("Click", value); }

    protected override bool IsItemItsOwnContainer(object? item) => item is MenuItem or Separator;
    protected override UIElement GetContainerForItem(object? item) => new MenuItem();

    protected override void PrepareContainer(UIElement container, object? item)
    {
        if (container is MenuItem mi)
        {
            mi.ParentMenu = ParentMenu;
            if (!ReferenceEquals(container, item)) mi.Header = item;
        }
        else base.PrepareContainer(container, item);
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_Popup") is Popup p)
        {
            p.PlacementTarget = this;
            p.StaysOpen = false;
        }
    }

    internal override void HandleInput(string name, RoutedEventArgs e)
    {
        if (!IsEnabled) return;
        if (name == "MouseEnter")
        {
            Put(IsHighlightedProperty, ValuePriority.Local, true);
            if (VisualParent is Panel panel)
                foreach (var sibling in panel.Children.OfType<MenuItem>())
                    if (!ReferenceEquals(sibling, this)) sibling.IsSubmenuOpen = false;
            if (HasItems)
            {
                EnsureItems();
                IsSubmenuOpen = true;
            }
        }
        else if (name == "MouseLeave")
        {
            Put(IsHighlightedProperty, ValuePriority.Local, false);
        }
        else if (name == "MouseLeftButtonUp")
        {
            e.Handled = true;
            if (HasItems)
            {
                EnsureItems();
                IsSubmenuOpen = !IsSubmenuOpen;
                return;
            }
            PerformClick();
        }
        else if (name == "MouseLeftButtonDown")
        {
            e.Handled = true;
        }
    }

    public void PerformClick()
    {
        if (!IsEnabled) return;
        if (IsCheckable) IsChecked = !IsChecked;
        if (!StaysOpenOnClick)
        {
            IsSubmenuOpen = false;
            ParentMenu?.CloseAll();
            Popup.CloseAllMenus();
        }
        RaiseDirect("Click", new RoutedEventArgs(new RoutedEvent("Click"), this));
    }
}

public class Separator : Control
{
    internal override ControlTemplate? DefaultTemplate()
    {
        return Application.Current?.TryFindResource(MenuItem.SeparatorStyleKey) is Style s
            ? s.AllSetters().FirstOrDefault(x => x.PropertyName == "Template")?.Value as ControlTemplate
            : null;
    }
}

public class ToolTip : ContentControl { }

public class ProgressBar : RangeBase
{
    public bool IsIndeterminate { get; set; }
    public Orientation Orientation { get; set; }

    public ProgressBar()
    {
        Maximum = 100;
        MinHeight = 4;
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new Size(double.IsInfinity(availableSize.Width) ? 100 : 0, 6);

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (ActiveTemplate != null)
        {
            if (GetTemplateChild("PART_Indicator") is FrameworkElement indicator)
            {
                double fraction = Maximum > Minimum ? Math.Clamp((Value - Minimum) / (Maximum - Minimum), 0, 1) : 0;
                if (Orientation == Orientation.Vertical) indicator.Height = finalSize.Height * fraction;
                else indicator.Width = finalSize.Width * fraction;
            }
            foreach (var c in VisualChildren)
            {
                c.Measure(finalSize);
                c.Arrange(new Rect(finalSize));
            }
        }
        return finalSize;
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (ActiveTemplate != null) return;
        var bg = Background ?? TryFindResource("Panel2Brush") as Brush ?? Brushes.LightGray;
        var fg = Foreground ?? Brushes.DodgerBlue;
        double r = RenderSize.Height / 2;
        dc.DrawRoundedRectangle(bg, null, new Rect(RenderSize), r, r);
        double fraction = Maximum > Minimum ? Math.Clamp((Value - Minimum) / (Maximum - Minimum), 0, 1) : 0;
        if (fraction > 0)
            dc.DrawRoundedRectangle(fg, null, new Rect(0, 0, RenderSize.Width * fraction, RenderSize.Height), r, r);
    }
}

public class Slider : RangeBase
{
    public double TickFrequency { get; set; } = 1;
    public bool IsSnapToTickEnabled { get; set; }
    public Orientation Orientation { get; set; }
    private bool _dragging;

    public Slider()
    {
        Maximum = 10;
        Focusable = true;
    }

    private void SetFromPoint(Point p)
    {
        var track = GetTemplateChild("PART_Track") as Track;
        double width = track?.RenderSize.Width ?? RenderSize.Width;
        double thumb = track?.Thumb?.RenderSize.Width ?? 16;
        double x = track != null ? TranslatePoint(p, track).X : p.X;
        double fraction = Math.Clamp((x - thumb / 2) / Math.Max(1, width - thumb), 0, 1);
        double value = Minimum + fraction * (Maximum - Minimum);
        if (IsSnapToTickEnabled && TickFrequency > 0)
            value = Minimum + Math.Round((value - Minimum) / TickFrequency) * TickFrequency;
        Value = Math.Clamp(value, Minimum, Maximum);
    }

    internal override void HandleInput(string name, RoutedEventArgs e)
    {
        if (!IsEnabled) return;
        if (name == "MouseLeftButtonDown")
        {
            _dragging = true;
            CaptureMouse();
            SetFromPoint(((MouseEventArgs)e).GetPosition(this));
            e.Handled = true;
        }
        else if (name == "MouseMove" && _dragging)
        {
            SetFromPoint(((MouseEventArgs)e).GetPosition(this));
            e.Handled = true;
        }
        else if (name == "MouseLeftButtonUp" && _dragging)
        {
            _dragging = false;
            ReleaseMouseCapture();
            e.Handled = true;
        }
        else if (name == "KeyDown")
        {
            var k = (KeyEventArgs)e;
            double step = IsSnapToTickEnabled ? TickFrequency : SmallChange;
            if (k.Key is Key.Left or Key.Down) { Value -= step; e.Handled = true; }
            else if (k.Key is Key.Right or Key.Up) { Value += step; e.Handled = true; }
        }
    }

    internal override void PropertyChangedInternal(DependencyProperty dp, object? oldValue, object? newValue)
    {
        base.PropertyChangedInternal(dp, oldValue, newValue);
        if (dp == ValueProperty && GetTemplateChild("PART_Track") is Track track)
            track.Arrange(track.LayoutRect);
    }
}
