using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Controls.Primitives;

namespace System.Windows.Controls;

public enum ScrollBarVisibility { Disabled, Auto, Hidden, Visible }

public class ScrollChangedEventArgs : RoutedEventArgs
{
    public double VerticalOffset { get; init; }
    public double VerticalChange { get; init; }
    public double HorizontalOffset { get; init; }
    public double ExtentHeight { get; init; }
    public double ViewportHeight { get; init; }
}
public delegate void ScrollChangedEventHandler(object sender, ScrollChangedEventArgs e);

public class ScrollViewer : ContentControl
{
    public static readonly DependencyProperty HorizontalScrollBarVisibilityProperty =
        DependencyProperty.RegisterAttached("HorizontalScrollBarVisibility", typeof(ScrollBarVisibility), typeof(ScrollViewer), new PropertyMetadata(ScrollBarVisibility.Disabled));
    public static readonly DependencyProperty VerticalScrollBarVisibilityProperty =
        DependencyProperty.RegisterAttached("VerticalScrollBarVisibility", typeof(ScrollBarVisibility), typeof(ScrollViewer), new PropertyMetadata(ScrollBarVisibility.Visible));

    public static ScrollBarVisibility GetHorizontalScrollBarVisibility(DependencyObject d) => d.Get<ScrollBarVisibility>(HorizontalScrollBarVisibilityProperty);
    public static void SetHorizontalScrollBarVisibility(DependencyObject d, ScrollBarVisibility v) => d.SetValue(HorizontalScrollBarVisibilityProperty, v);
    public static ScrollBarVisibility GetVerticalScrollBarVisibility(DependencyObject d) => d.Get<ScrollBarVisibility>(VerticalScrollBarVisibilityProperty);
    public static void SetVerticalScrollBarVisibility(DependencyObject d, ScrollBarVisibility v) => d.SetValue(VerticalScrollBarVisibilityProperty, v);

    public ScrollBarVisibility HorizontalScrollBarVisibility
    {
        get => GetHorizontalScrollBarVisibility(this);
        set => SetHorizontalScrollBarVisibility(this, value);
    }
    public ScrollBarVisibility VerticalScrollBarVisibility
    {
        get => GetVerticalScrollBarVisibility(this);
        set => SetVerticalScrollBarVisibility(this, value);
    }

    private readonly ContentPresenter _presenter;
    private readonly ScrollBar _vertical;
    private readonly ScrollBar _horizontal;
    private double _offsetX, _offsetY;
    private Size _extent;

    public double VerticalOffset => _offsetY;
    public double HorizontalOffset => _offsetX;
    public double ExtentHeight => _extent.Height;
    public double ExtentWidth => _extent.Width;
    public double ViewportHeight => RenderSize.Height;
    public double ViewportWidth => RenderSize.Width;
    public double ScrollableHeight => Math.Max(0, _extent.Height - RenderSize.Height);
    public double ScrollableWidth => Math.Max(0, _extent.Width - RenderSize.Width);
    public bool CanContentScroll { get; set; }
    public event ScrollChangedEventHandler ScrollChanged { add => AddEvent("ScrollChanged", value); remove => RemoveEvent("ScrollChanged", value); }

    public ScrollViewer()
    {
        ClipToBounds = true;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        _presenter = new ContentPresenter { OwnerControl = this };
        _vertical = new ScrollBar { Orientation = Orientation.Vertical, Visibility = Visibility.Collapsed };
        _horizontal = new ScrollBar { Orientation = Orientation.Horizontal, Visibility = Visibility.Collapsed };
        _vertical.ValueChanged += (_, e) => ScrollToVerticalOffset(e.NewValue);
        _horizontal.ValueChanged += (_, e) => ScrollToHorizontalOffset(e.NewValue);
        AddVisual(_presenter);
        AddVisual(_vertical);
        AddVisual(_horizontal);
    }

    internal override void UpdateDefaultContent()
    {
        if (_presenter == null) return;
        _presenter.Content = Content;
        _presenter.ContentTemplate = ContentTemplate;
    }

    protected override void OnContentChanged(object? oldContent, object? newContent)
    {
        if (_presenter != null) _presenter.Content = newContent;
    }

    internal override void OnEnsureInitialized() { }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (TemplatedParent is TextInputBase input && this is FrameworkElement { Name: "PART_ContentHost" })
        {
            input.Editor.Measure(new Avalonia.Size(availableSize.Width, availableSize.Height));
            var size = input.Editor.DesiredSize;
            return new Size(size.Width, Math.Max(size.Height, input.FontSize * 1.4));
        }
        _presenter.Content = Content;
        var p = Padding;
        double aw = Math.Max(0, availableSize.Width - p.Horizontal);
        double ah = Math.Max(0, availableSize.Height - p.Vertical);
        var constraint = new Size(
            HorizontalScrollBarVisibility == ScrollBarVisibility.Disabled ? aw : double.PositiveInfinity,
            VerticalScrollBarVisibility == ScrollBarVisibility.Disabled ? ah : double.PositiveInfinity);
        _presenter.Measure(constraint);
        var d = _presenter.DesiredSize;
        if (VerticalScrollBarVisibility != ScrollBarVisibility.Disabled && d.Height > ah + 0.5)
        {
            _presenter.Measure(new Size(
                HorizontalScrollBarVisibility == ScrollBarVisibility.Disabled ? Math.Max(0, aw - 8) : double.PositiveInfinity,
                constraint.Height));
            d = _presenter.DesiredSize;
        }
        _extent = d;
        _vertical.Measure(new Size(8, ah));
        _horizontal.Measure(new Size(aw, 8));
        return new Size(Math.Min(availableSize.Width, d.Width + p.Horizontal), Math.Min(availableSize.Height, d.Height + p.Vertical));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (TemplatedParent is TextInputBase && this is FrameworkElement { Name: "PART_ContentHost" })
        {
            _vertical.Visibility = Visibility.Collapsed;
            _horizontal.Visibility = Visibility.Collapsed;
            return finalSize;
        }
        var p = Padding;
        double w = Math.Max(0, finalSize.Width - p.Horizontal);
        double h = Math.Max(0, finalSize.Height - p.Vertical);
        bool showV = VerticalScrollBarVisibility == ScrollBarVisibility.Visible ||
                     (VerticalScrollBarVisibility != ScrollBarVisibility.Disabled && _extent.Height > h + 0.5);
        bool showH = HorizontalScrollBarVisibility == ScrollBarVisibility.Visible ||
                     (HorizontalScrollBarVisibility != ScrollBarVisibility.Disabled && _extent.Width > w + 0.5);
        double contentW = showV && VerticalScrollBarVisibility != ScrollBarVisibility.Hidden ? Math.Max(0, w - 8) : w;
        double contentH = showH && HorizontalScrollBarVisibility != ScrollBarVisibility.Hidden ? Math.Max(0, h - 8) : h;

        double extentW = HorizontalScrollBarVisibility == ScrollBarVisibility.Disabled ? contentW : Math.Max(contentW, _extent.Width);
        double extentH = VerticalScrollBarVisibility == ScrollBarVisibility.Disabled ? contentH : Math.Max(contentH, _extent.Height);
        _offsetY = Math.Clamp(_offsetY, 0, Math.Max(0, extentH - contentH));
        _offsetX = Math.Clamp(_offsetX, 0, Math.Max(0, extentW - contentW));

        _presenter.Arrange(new Rect(p.Left - _offsetX, p.Top - _offsetY, extentW, extentH));

        _vertical.Visibility = showV && VerticalScrollBarVisibility != ScrollBarVisibility.Hidden ? Visibility.Visible : Visibility.Collapsed;
        _horizontal.Visibility = showH && HorizontalScrollBarVisibility != ScrollBarVisibility.Hidden ? Visibility.Visible : Visibility.Collapsed;
        _vertical.SetRange(0, Math.Max(0, extentH - contentH), contentH, _offsetY);
        _horizontal.SetRange(0, Math.Max(0, extentW - contentW), contentW, _offsetX);
        _vertical.Measure(new Size(8, contentH));
        _vertical.Arrange(new Rect(finalSize.Width - 8, p.Top, 8, contentH));
        _horizontal.Measure(new Size(contentW, 8));
        _horizontal.Arrange(new Rect(p.Left, finalSize.Height - 8, contentW, 8));
        return finalSize;
    }

    public void ScrollToVerticalOffset(double offset)
    {
        offset = Math.Clamp(offset, 0, Math.Max(0, _extent.Height - RenderSize.Height));
        if (Math.Abs(offset - _offsetY) < 0.001) return;
        double change = offset - _offsetY;
        _offsetY = offset;
        Arrange(new Rect(LayoutRect.X - Margin.Left, LayoutRect.Y - Margin.Top, LayoutRect.Width + Margin.Horizontal, LayoutRect.Height + Margin.Vertical));
        RaiseBubble("ScrollChanged", new ScrollChangedEventArgs
        {
            VerticalOffset = _offsetY, VerticalChange = change, HorizontalOffset = _offsetX,
            ExtentHeight = _extent.Height, ViewportHeight = RenderSize.Height
        });
    }

    public void ScrollToHorizontalOffset(double offset)
    {
        offset = Math.Clamp(offset, 0, Math.Max(0, _extent.Width - RenderSize.Width));
        if (Math.Abs(offset - _offsetX) < 0.001) return;
        _offsetX = offset;
        Arrange(new Rect(LayoutRect.X - Margin.Left, LayoutRect.Y - Margin.Top, LayoutRect.Width + Margin.Horizontal, LayoutRect.Height + Margin.Vertical));
    }

    public void ScrollToTop() => ScrollToVerticalOffset(0);
    public void ScrollToBottom() => ScrollToVerticalOffset(double.MaxValue);
    public void ScrollToEnd() => ScrollToBottom();
    public void ScrollToHome() => ScrollToTop();
    public void LineUp() => ScrollToVerticalOffset(_offsetY - 16);
    public void LineDown() => ScrollToVerticalOffset(_offsetY + 16);

    internal void ScrollIntoView(UIElement element)
    {
        double y = 0;
        for (UIElement? e = element; e != null && !ReferenceEquals(e, this); e = e.VisualParent)
            y += e.LayoutRect.Y;
        if (y < 0) ScrollToVerticalOffset(_offsetY + y);
        else if (y + element.RenderSize.Height > RenderSize.Height)
            ScrollToVerticalOffset(_offsetY + y + element.RenderSize.Height - RenderSize.Height);
    }

    internal override void HandleInput(string name, RoutedEventArgs e)
    {
        if (name != "MouseWheel") return;
        var w = (MouseWheelEventArgs)e;
        double before = _offsetY;
        if (VerticalScrollBarVisibility != ScrollBarVisibility.Disabled)
            ScrollToVerticalOffset(_offsetY - w.Delta / 120.0 * 48);
        if (Math.Abs(before - _offsetY) > 0.001) e.Handled = true;
        else if (HorizontalScrollBarVisibility != ScrollBarVisibility.Disabled)
        {
            before = _offsetX;
            ScrollToHorizontalOffset(_offsetX - w.Delta / 120.0 * 48);
            if (Math.Abs(before - _offsetX) > 0.001) e.Handled = true;
        }
    }
}

public class ItemCollection : ObservableCollection<object?>
{
    public ItemCollection() { }
    public void AddRange(IEnumerable items)
    {
        foreach (var i in items) Add(i);
    }
}

public class ItemsControl : Control
{
    public static readonly DependencyProperty ItemsSourceProperty = P("ItemsSource", typeof(IEnumerable), null, typeof(ItemsControl));
    public static readonly DependencyProperty ItemTemplateProperty = P("ItemTemplate", typeof(DataTemplate), null, typeof(ItemsControl));
    public static readonly DependencyProperty ItemContainerStyleProperty = P("ItemContainerStyle", typeof(Style), null, typeof(ItemsControl));
    public static readonly DependencyProperty HasItemsProperty = P("HasItems", typeof(bool), false, typeof(ItemsControl));

    private readonly ItemCollection _ownItems = new();
    private INotifyCollectionChanged? _observed;
    private bool _dirty = true;
    private Panel? _panel;
    private ScrollViewer? _scroll;
    internal readonly List<UIElement> Containers = new();

    public ItemsControl()
    {
        _ownItems.CollectionChanged += ItemsChanged;
    }

    public ItemCollection Items => _ownItems;
    public IEnumerable? ItemsSource
    {
        get => Get<IEnumerable?>(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }
    public DataTemplate? ItemTemplate { get => Get<DataTemplate?>(ItemTemplateProperty); set => SetValue(ItemTemplateProperty, value); }
    public Style? ItemContainerStyle { get => Get<Style?>(ItemContainerStyleProperty); set => SetValue(ItemContainerStyleProperty, value); }
    public ItemsPanelTemplate? ItemsPanel { get; set; }
    public string? DisplayMemberPath { get; set; }
    public bool HasItems => Get<bool>(HasItemsProperty);

    internal List<object?> CurrentItems => ItemsSource is { } source ? source.Cast<object?>().ToList() : _ownItems.ToList();

    private void ItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _dirty = true;
        InvalidateMeasure();
        UpdateHasItems();
        OnItemsChanged();
    }

    internal virtual void OnItemsChanged() { }

    private void UpdateHasItems()
    {
        bool has = ItemsSource is { } s ? s.Cast<object?>().Any() : _ownItems.Count > 0;
        Put(HasItemsProperty, ValuePriority.Local, has);
    }

    internal override void PropertyChangedInternal(DependencyProperty dp, object? oldValue, object? newValue)
    {
        base.PropertyChangedInternal(dp, oldValue, newValue);
        if (dp == ItemsSourceProperty)
        {
            if (_observed != null) _observed.CollectionChanged -= ItemsChanged;
            _observed = newValue as INotifyCollectionChanged;
            if (_observed != null) _observed.CollectionChanged += ItemsChanged;
            _dirty = true;
            UpdateHasItems();
            OnItemsChanged();
        }
        else if (dp == ItemTemplateProperty || dp == ItemContainerStyleProperty)
        {
            _dirty = true;
            InvalidateMeasure();
        }
    }

    protected virtual bool IsItemItsOwnContainer(object? item) => item is UIElement;
    protected virtual UIElement GetContainerForItem(object? item) => new ContentPresenter();

    protected virtual void PrepareContainer(UIElement container, object? item)
    {
        if (ReferenceEquals(container, item)) return;
        if (container is FrameworkElement f)
        {
            f.DataContext = item;
            if (ItemContainerStyle != null) f.Style = ItemContainerStyle;
        }
        if (container is ContentControl cc)
        {
            cc.ContentTemplate = ItemTemplate;
            if (!string.IsNullOrEmpty(DisplayMemberPath) && item != null)
                cc.Content = PropertyAccess.Get(item, DisplayMemberPath);
            else cc.Content = item;
        }
        else if (container is ContentPresenter cp)
        {
            cp.ContentTemplate = ItemTemplate;
            cp.Content = !string.IsNullOrEmpty(DisplayMemberPath) && item != null
                ? PropertyAccess.Get(item, DisplayMemberPath) : item;
        }
    }

    internal void EnsureItems()
    {
        if (!_dirty && _panel != null) return;
        _dirty = false;
        var items = CurrentItems;

        Panel panel;
        if (ActiveTemplate != null)
        {
            panel = FindItemsHost(this) ?? _panel ?? CreatePanel();
        }
        else panel = _panel ?? CreatePanel();

        var previous = new Dictionary<object, UIElement>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < Containers.Count; i++)
        {
            var c = Containers[i];
            var key = ContainerItems.TryGetValue(c, out var k) ? k : c;
            if (key != null) previous.TryAdd(key, c);
        }

        var next = new List<UIElement>();
        ContainerItems.Clear();
        foreach (var item in items)
        {
            UIElement container;
            if (IsItemItsOwnContainer(item)) container = (UIElement)item!;
            else if (item != null && previous.TryGetValue(item, out var existing) && !next.Contains(existing))
                container = existing;
            else container = GetContainerForItem(item);

            PrepareContainer(container, item);
            ContainerItems[container] = item;
            next.Add(container);
        }

        // Remove containers that are no longer displayed.
        foreach (var old in panel.Children.ToArray())
            if (!next.Contains(old)) panel.Children.Remove(old);
        for (int i = 0; i < next.Count; i++)
        {
            if (i < panel.Children.Count && ReferenceEquals(panel.Children[i], next[i])) continue;
            if (panel.Children.Contains(next[i])) panel.Children.Remove(next[i]);
            panel.Children.Insert(Math.Min(i, panel.Children.Count), next[i]);
        }
        Containers.Clear();
        Containers.AddRange(next);
        _panel = panel;

        if (ActiveTemplate == null)
        {
            if (UseScrollViewer)
            {
                if (_scroll == null)
                {
                    _scroll = new ScrollViewer
                    {
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                        HorizontalScrollBarVisibility = ScrollViewer.GetHorizontalScrollBarVisibility(this),
                        Content = panel
                    };
                }
                if (!VisualChildren.Contains(_scroll)) SetSingleVisual(_scroll);
            }
            else if (!VisualChildren.Contains(panel)) SetSingleVisual(panel);
        }
        UpdateHasItems();
    }

    internal readonly Dictionary<UIElement, object?> ContainerItems = new();
    internal virtual bool UseScrollViewer => false;

    private Panel CreatePanel()
    {
        if (ItemsPanel != null)
        {
            var scope = ItemsPanel.Scope?.Child() ?? new XamlScope();
            if (ItemsPanel.Root != null && XamlLoader.Create(ItemsPanel.Root, scope) is Panel p) return p;
        }
        return new StackPanel();
    }

    private Panel? FindItemsHost(UIElement root)
    {
        foreach (var c in root.VisualChildren)
        {
            if (c is ItemsPresenter ip) return ip.GetPanel(this, CreatePanel);
            if (c is Panel p && p.IsItemsHost) return p;
            if (c is ItemsControl) continue;
            var found = FindItemsHost(c);
            if (found != null) return found;
        }
        return null;
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _panel = null;
        _dirty = true;
    }

    internal override void OnEnsureInitialized()
    {
        base.OnEnsureInitialized();
        EnsureItems();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        EnsureItems();
        return base.MeasureOverride(availableSize);
    }

    public UIElement? ContainerFromItem(object? item)
    {
        EnsureItems();
        foreach (var kv in ContainerItems)
            if (Equals(kv.Value, item)) return kv.Key;
        return null;
    }

    public object? ItemFromContainer(UIElement container) =>
        ContainerItems.TryGetValue(container, out var item) ? item : null;

    public ItemContainerGenerator ItemContainerGenerator => new(this);

    internal void ScrollContainerIntoView(object? item)
    {
        var c = ContainerFromItem(item);
        if (c != null) _scroll?.ScrollIntoView(c);
    }
}

public sealed class ItemContainerGenerator
{
    private readonly ItemsControl _owner;
    internal ItemContainerGenerator(ItemsControl owner) { _owner = owner; }
    public DependencyObject? ContainerFromItem(object? item) => _owner.ContainerFromItem(item);
    public DependencyObject? ContainerFromIndex(int index)
    {
        _owner.EnsureItems();
        return index >= 0 && index < _owner.Containers.Count ? _owner.Containers[index] : null;
    }
    public object? ItemFromContainer(DependencyObject container) =>
        container is UIElement e ? _owner.ItemFromContainer(e) : null;
}

public class ItemsPresenter : FrameworkElement
{
    private Panel? _panel;
    internal Panel GetPanel(ItemsControl owner, Func<Panel> create)
    {
        if (_panel == null)
        {
            _panel = create();
            SetSingleVisual(_panel);
        }
        return _panel;
    }
}

public class SelectionChangedEventArgs : RoutedEventArgs
{
    public IList RemovedItems { get; }
    public IList AddedItems { get; }
    public SelectionChangedEventArgs(IList removed, IList added) { RemovedItems = removed; AddedItems = added; }
}
public delegate void SelectionChangedEventHandler(object sender, SelectionChangedEventArgs e);

public enum SelectionMode { Single, Multiple, Extended }

public class ListBoxItem : ContentControl
{
    public static readonly DependencyProperty IsSelectedProperty = P("IsSelected", typeof(bool), false, typeof(ListBoxItem));
    public bool IsSelected { get => Get<bool>(IsSelectedProperty); set => SetValue(IsSelectedProperty, value); }
    internal Primitives.Selector? OwnerSelector;

    public ListBoxItem()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
    }

    internal override void PropertyChangedInternal(DependencyProperty dp, object? oldValue, object? newValue)
    {
        base.PropertyChangedInternal(dp, oldValue, newValue);
        if (dp == IsSelectedProperty && !Equals(oldValue, newValue) && OwnerSelector != null)
            OwnerSelector.ContainerSelectionChanged(this);
    }

    internal override void HandleInput(string name, RoutedEventArgs e)
    {
        if (name == "MouseLeftButtonDown" && IsEnabled && OwnerSelector != null)
        {
            OwnerSelector.SelectContainer(this);
        }
    }
}

public class ListBox : Primitives.Selector
{
    public SelectionMode SelectionMode { get; set; }
    internal override bool UseScrollViewer => true;
    protected override bool IsItemItsOwnContainer(object? item) => item is ListBoxItem;
    protected override UIElement GetContainerForItem(object? item) => new ListBoxItem();

    public ListBox()
    {
        Focusable = true;
    }

    internal override void HandleInput(string name, RoutedEventArgs e)
    {
        if (name != "KeyDown") return;
        var k = (KeyEventArgs)e;
        var items = CurrentItems;
        if (items.Count == 0) return;
        int index = SelectedIndex;
        if (k.Key == Key.Down) index = Math.Min(items.Count - 1, index + 1);
        else if (k.Key == Key.Up) index = Math.Max(0, index - 1);
        else return;
        SelectedIndex = index;
        ScrollIntoView(SelectedItem);
        e.Handled = true;
    }

    public void ScrollIntoView(object? item) => ScrollContainerIntoView(item);
}
