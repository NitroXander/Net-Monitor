using System.Windows.Input;
using System.Windows.Media;

namespace System.Windows.Input
{
    public interface ICommand
    {
        bool CanExecute(object? parameter);
        void Execute(object? parameter);
        event EventHandler? CanExecuteChanged;
    }

    public sealed class NamedCommand : ICommand
    {
        public string Name { get; }
        public NamedCommand(string name) { Name = name; }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) { }
        public event EventHandler? CanExecuteChanged;
    }
}

namespace System.Windows.Controls.Primitives
{
    public enum ClickMode { Release, Press, Hover }

    public class ButtonBase : ContentControl
    {
        public static readonly DependencyProperty IsPressedProperty = P("IsPressed", typeof(bool), false, typeof(ButtonBase));
        public static readonly RoutedEvent ClickEvent = new("Click");
        public bool IsPressed => Get<bool>(IsPressedProperty);
        public ClickMode ClickMode { get; set; } = ClickMode.Release;
        public ICommand? Command { get; set; }
        public object? CommandParameter { get; set; }
        public event RoutedEventHandler Click { add => AddEvent("Click", value); remove => RemoveEvent("Click", value); }

        public ButtonBase()
        {
            Focusable = true;
            HorizontalContentAlignment = HorizontalAlignment.Center;
            VerticalContentAlignment = VerticalAlignment.Center;
        }

        internal override void HandleInput(string name, RoutedEventArgs e)
        {
            if (!IsEnabled) return;
            switch (name)
            {
                case "MouseLeftButtonDown":
                    Put(IsPressedProperty, ValuePriority.Local, true);
                    Focus();
                    e.Handled = true;
                    if (ClickMode == ClickMode.Press) OnClick();
                    break;
                case "MouseLeftButtonUp":
                    if (IsPressed)
                    {
                        Put(IsPressedProperty, ValuePriority.Local, false);
                        e.Handled = true;
                        if (ClickMode == ClickMode.Release)
                        {
                            var p = ((MouseEventArgs)e).GetPosition(this);
                            if (new Rect(RenderSize).Contains(p)) OnClick();
                        }
                    }
                    break;
                case "KeyDown":
                    var k = (KeyEventArgs)e;
                    if (k.Key is Key.Enter or Key.Space)
                    {
                        e.Handled = true;
                        OnClick();
                    }
                    break;
            }
        }

        protected virtual void OnClick()
        {
            RaiseBubble("Click", new RoutedEventArgs(ClickEvent, this));
            if (Command != null && Command.CanExecute(CommandParameter))
                Command.Execute(CommandParameter);
        }

        public void PerformClick()
        {
            if (IsEnabled) OnClick();
        }
    }

    public class ToggleButton : ButtonBase
    {
        public static readonly DependencyProperty IsCheckedProperty = P("IsChecked", typeof(bool?), false, typeof(ToggleButton));
        public static readonly RoutedEvent CheckedEvent = new("Checked");
        public static readonly RoutedEvent UncheckedEvent = new("Unchecked");
        public bool? IsChecked { get => Get<bool?>(IsCheckedProperty); set => SetValue(IsCheckedProperty, value); }
        public bool IsThreeState { get; set; }
        public event RoutedEventHandler Checked { add => AddEvent("Checked", value); remove => RemoveEvent("Checked", value); }
        public event RoutedEventHandler Unchecked { add => AddEvent("Unchecked", value); remove => RemoveEvent("Unchecked", value); }

        protected override void OnClick()
        {
            OnToggle();
            base.OnClick();
        }

        protected virtual void OnToggle() => IsChecked = IsChecked != true;

        internal override void PropertyChangedInternal(DependencyProperty dp, object? oldValue, object? newValue)
        {
            base.PropertyChangedInternal(dp, oldValue, newValue);
            if (dp == IsCheckedProperty && !Equals(oldValue, newValue))
            {
                if (IsChecked == true) OnChecked(new RoutedEventArgs(CheckedEvent, this));
                else OnUnchecked(new RoutedEventArgs(UncheckedEvent, this));
            }
        }

        protected virtual void OnChecked(RoutedEventArgs e) => RaiseBubble("Checked", e);
        protected virtual void OnUnchecked(RoutedEventArgs e) => RaiseBubble("Unchecked", e);
    }

    public class RepeatButton : ButtonBase { }

    public class Thumb : Control
    {
        public event EventHandler<DragDeltaEventArgs>? DragDelta;
        public event EventHandler<DragStartedEventArgs>? DragStarted;
        public event EventHandler<DragCompletedEventArgs>? DragCompleted;
        private Point? _start;
        private Point _last;

        internal override void HandleInput(string name, RoutedEventArgs e)
        {
            var root = Window.GetWindow(this) as UIElement ?? VisualParent ?? this;
            if (name == "MouseLeftButtonDown")
            {
                _start = ((MouseEventArgs)e).GetPosition(root);
                _last = _start.Value;
                CaptureMouse();
                DragStarted?.Invoke(this, new DragStartedEventArgs());
                e.Handled = true;
            }
            else if (name == "MouseMove" && _start != null)
            {
                var p = ((MouseEventArgs)e).GetPosition(root);
                var d = new DragDeltaEventArgs(p.X - _last.X, p.Y - _last.Y);
                _last = p;
                DragDelta?.Invoke(this, d);
                e.Handled = true;
            }
            else if (name == "MouseLeftButtonUp" && _start != null)
            {
                _start = null;
                ReleaseMouseCapture();
                DragCompleted?.Invoke(this, new DragCompletedEventArgs());
                e.Handled = true;
            }
        }
    }

    public class DragDeltaEventArgs : RoutedEventArgs
    {
        public double HorizontalChange { get; }
        public double VerticalChange { get; }
        public DragDeltaEventArgs(double x, double y) { HorizontalChange = x; VerticalChange = y; }
    }
    public class DragStartedEventArgs : RoutedEventArgs { }
    public class DragCompletedEventArgs : RoutedEventArgs { }
}

namespace System.Windows.Controls
{
    public class Button : Primitives.ButtonBase
    {
        public bool IsDefault { get; set; }
        public bool IsCancel { get; set; }
    }

    public class CheckBox : Primitives.ToggleButton
    {
        private Border? _box;
        private TextBlock? _mark;

        public CheckBox()
        {
            HorizontalContentAlignment = HorizontalAlignment.Left;
            VerticalContentAlignment = VerticalAlignment.Center;
        }

        internal override void UpdateDefaultContent()
        {
            if (ActiveTemplate != null) return;
            if (_box == null)
            {
                _mark = new TextBlock
                {
                    Text = "\uE73E", FontFamily = new FontFamily("Segoe Fluent Icons"), FontSize = 11,
                    Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                _box = new Border
                {
                    Width = 16, Height = 16, CornerRadius = new CornerRadius(3),
                    BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 0), Child = _mark
                };
            }
            var grid = new DockPanel();
            if (_box.VisualParent is Panel old) old.Children.Remove(_box);
            DockPanel.SetDock(_box, Dock.Left);
            grid.Children.Add(_box);
            var presenter = new ContentPresenter { Content = Content, ContentTemplate = ContentTemplate, VerticalAlignment = VerticalAlignment.Center };
            grid.Children.Add(presenter);
            SetSingleVisual(grid);
            UpdateCheck();
        }

        private void UpdateCheck()
        {
            if (_box == null || _mark == null) return;
            bool on = IsChecked == true;
            _mark.Visibility = on ? Visibility.Visible : Visibility.Hidden;
            _box.SetResourceReference(Border.BackgroundProperty, on ? "AccentBrush" : "InputBrush");
            _box.SetResourceReference(Border.BorderBrushProperty, on ? "AccentBrush" : "InputBorderBrush");
        }

        internal override void PropertyChangedInternal(DependencyProperty dp, object? oldValue, object? newValue)
        {
            base.PropertyChangedInternal(dp, oldValue, newValue);
            if (dp == IsCheckedProperty) UpdateCheck();
        }

        protected override Size MeasureOverride(Size availableSize) =>
            ActiveTemplate != null ? base.MeasureOverride(availableSize) : MeasureChildren(availableSize);

        private Size MeasureChildren(Size available)
        {
            if (VisualChildren.Count == 0) UpdateDefaultContent();
            var c = VisualChildren[0];
            c.Measure(available);
            return c.DesiredSize;
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            if (ActiveTemplate != null) return base.ArrangeOverride(finalSize);
            foreach (var c in VisualChildren) c.Arrange(new Rect(finalSize));
            return finalSize;
        }
    }

    public class RadioButton : Primitives.ToggleButton
    {
        public string GroupName { get; set; } = "";
        private Border? _circle;
        private Border? _dot;

        public RadioButton()
        {
            HorizontalContentAlignment = HorizontalAlignment.Left;
            VerticalContentAlignment = VerticalAlignment.Center;
        }

        internal override void UpdateDefaultContent()
        {
            if (ActiveTemplate != null) return;
            if (_circle == null)
            {
                _dot = new Border
                {
                    Width = 6, Height = 6, CornerRadius = new CornerRadius(3),
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                };
                _circle = new Border
                {
                    Width = 16, Height = 16, CornerRadius = new CornerRadius(8),
                    BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 0), Child = _dot
                };
            }
            var grid = new DockPanel();
            if (_circle.VisualParent is Panel old) old.Children.Remove(_circle);
            DockPanel.SetDock(_circle, Dock.Left);
            grid.Children.Add(_circle);
            grid.Children.Add(new ContentPresenter { Content = Content, ContentTemplate = ContentTemplate, VerticalAlignment = VerticalAlignment.Center });
            SetSingleVisual(grid);
            UpdateRadio();
        }

        private void UpdateRadio()
        {
            if (_circle == null || _dot == null) return;
            bool on = IsChecked == true;
            _dot.Visibility = on ? Visibility.Visible : Visibility.Hidden;
            _dot.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
            _circle.SetResourceReference(Border.BackgroundProperty, "InputBrush");
            _circle.SetResourceReference(Border.BorderBrushProperty, on ? "AccentBrush" : "InputBorderBrush");
        }

        internal override void PropertyChangedInternal(DependencyProperty dp, object? oldValue, object? newValue)
        {
            base.PropertyChangedInternal(dp, oldValue, newValue);
            if (dp == IsCheckedProperty) UpdateRadio();
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            if (ActiveTemplate != null) return base.MeasureOverride(availableSize);
            if (VisualChildren.Count == 0) UpdateDefaultContent();
            var c = VisualChildren[0];
            c.Measure(availableSize);
            return c.DesiredSize;
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            if (ActiveTemplate != null) return base.ArrangeOverride(finalSize);
            foreach (var c in VisualChildren) c.Arrange(new Rect(finalSize));
            return finalSize;
        }

        protected override void OnToggle() => IsChecked = true;

        protected override void OnChecked(RoutedEventArgs e)
        {
            UIElement root = this;
            while (root.VisualParent != null) root = root.VisualParent;
            foreach (var other in Descendants(root))
            {
                if (ReferenceEquals(other, this)) continue;
                bool same = !string.IsNullOrEmpty(GroupName)
                    ? other.GroupName == GroupName
                    : string.IsNullOrEmpty(other.GroupName) && ReferenceEquals(other.VisualParent, VisualParent);
                if (same && other.IsChecked == true) other.IsChecked = false;
            }
            base.OnChecked(e);
        }

        private static IEnumerable<RadioButton> Descendants(UIElement root)
        {
            if (root is RadioButton r) yield return r;
            foreach (var c in root.VisualChildren.ToArray())
                foreach (var d in Descendants(c)) yield return d;
        }
    }

    public class Label : ContentControl { }

    public class TextChangedEventArgs : RoutedEventArgs { }
    public delegate void TextChangedEventHandler(object sender, TextChangedEventArgs e);

    public abstract class TextInputBase : Control
    {
        internal Avalonia.Controls.TextBox Editor { get; }
        private bool _syncing;

        protected TextInputBase()
        {
            Focusable = true;
            Editor = new Avalonia.Controls.TextBox
            {
                Background = Avalonia.Media.Brushes.Transparent,
                BorderThickness = new Avalonia.Thickness(0),
                Padding = new Avalonia.Thickness(0),
                MinHeight = 0,
                MinWidth = 0,
                VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch
            };
            Editor.TextChanged += (_, _) =>
            {
                if (_syncing) return;
                _syncing = true;
                try { SetEditorText(Editor.Text ?? ""); }
                finally { _syncing = false; }
            };
            Editor.GotFocus += (_, _) => SetFocusState(true);
            Editor.LostFocus += (_, _) => SetFocusState(false);
            Host.Children.Add(Editor);
        }

        public static readonly DependencyProperty IsKeyboardFocusedProperty = P("IsKeyboardFocused", typeof(bool), false, typeof(TextInputBase));
        public static readonly DependencyProperty CaretBrushProperty = P("CaretBrush", typeof(Brush), null, typeof(TextInputBase));
        public Brush? CaretBrush { get => Get<Brush?>(CaretBrushProperty); set => SetValue(CaretBrushProperty, value); }

        internal override bool NativeFocused => Editor?.IsFocused == true;
        internal abstract string GetEditorText();
        internal abstract void SetEditorText(string text);

        private void SetFocusState(bool focused)
        {
            Put(IsKeyboardFocusedProperty, ValuePriority.Local, focused);
            RaiseBubble(focused ? "GotFocus" : "LostFocus");
        }

        internal void SyncEditor()
        {
            if (_syncing) return;
            _syncing = true;
            try
            {
                var text = GetEditorText();
                if ((Editor.Text ?? "") != text) Editor.Text = text;
            }
            finally { _syncing = false; }
        }

        public new bool Focus() => Editor.Focus();

        public override void OnApplyTemplate()
        {
            base.OnApplyTemplate();
            if (!Host.Children.Contains(Editor)) Host.Children.Add(Editor);
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            UpdateEditorStyle();
            var p = Padding;
            double w = p.Horizontal + 2, h = p.Vertical + 2;
            if (ActiveTemplate != null)
            {
                var s = base.MeasureOverride(availableSize);
                w = Math.Max(w, s.Width);
                h = Math.Max(h, s.Height);
            }
            Editor.Measure(new Avalonia.Size(Math.Max(0, availableSize.Width - p.Horizontal - 2),
                                             Math.Max(0, availableSize.Height - p.Vertical - 2)));
            var d = Editor.DesiredSize;
            return new Size(Math.Max(w, d.Width + p.Horizontal + 2), Math.Max(h, d.Height + p.Vertical + 2));
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            base.ArrangeOverride(finalSize);
            ArrangeNative();
            return finalSize;
        }

        internal override void ArrangeNative()
        {
            UpdateEditorStyle();
            var p = Padding;
            double x = p.Left + 1, y = p.Top + 1;
            double w = Math.Max(0, RenderSize.Width - p.Horizontal - 2);
            double h = Math.Max(0, RenderSize.Height - p.Vertical - 2);
            if (ActiveTemplate != null && GetTemplateChild("PART_ContentHost") is UIElement part)
            {
                var origin = part.TranslatePoint(new Point(0, 0), this);
                // During arrangement the host bounds may not yet reflect the final position.
                origin = OffsetWithin(part, this);
                if (part.RenderSize.Width > 0 || part.RenderSize.Height > 0)
                {
                    x = origin.X; y = origin.Y;
                    w = part.RenderSize.Width; h = part.RenderSize.Height;
                }
            }
            Editor.Measure(new Avalonia.Size(w, h));
            double eh = h;
            if (!Editor.AcceptsReturn)
            {
                eh = Math.Min(h, Math.Max(Editor.DesiredSize.Height, FontSize * 1.4));
                if (VerticalContentAlignment == VerticalAlignment.Center) y += (h - eh) / 2;
                else if (VerticalContentAlignment == VerticalAlignment.Bottom) y += h - eh;
            }
            Editor.Arrange(new Avalonia.Rect(x, y, w, eh));
        }

        private static Point OffsetWithin(UIElement child, UIElement ancestor)
        {
            double x = 0, y = 0;
            for (UIElement? e = child; e != null && !ReferenceEquals(e, ancestor); e = e.VisualParent)
            {
                x += e.LayoutRect.X;
                y += e.LayoutRect.Y;
            }
            return new Point(x, y);
        }

        private void UpdateEditorStyle()
        {
            SyncEditor();
            Editor.Foreground = (Foreground ?? Brushes.Black).ToAvalonia();
            Editor.CaretBrush = (CaretBrush ?? Foreground ?? Brushes.Black).ToAvalonia();
            Editor.FontSize = FontSize;
            Editor.FontFamily = (FontFamily ?? new FontFamily("Segoe UI")).ToAvalonia();
            Editor.FontWeight = (Avalonia.Media.FontWeight)(int)FontWeight;
            Editor.IsEnabled = IsEnabled;
            Editor.SelectionBrush = (TryFindResource("AccentBrush") as Brush ?? Brushes.DodgerBlue).ToAvalonia();
        }

        internal override void PropertyChangedInternal(DependencyProperty dp, object? oldValue, object? newValue)
        {
            base.PropertyChangedInternal(dp, oldValue, newValue);
            if (Editor != null && dp.Name is "Foreground" or "FontSize" or "FontFamily" or "CaretBrush")
                UpdateEditorStyle();
        }
    }

    public class TextBox : TextInputBase
    {
        public static readonly DependencyProperty TextProperty = P("Text", typeof(string), "", typeof(TextBox));
        public string Text { get => Get<string>(TextProperty) ?? ""; set => SetValue(TextProperty, value ?? ""); }
        public bool AcceptsReturn { get => Editor.AcceptsReturn; set => Editor.AcceptsReturn = value; }
        public bool IsReadOnly { get => Editor.IsReadOnly; set => Editor.IsReadOnly = value; }
        public int MaxLength { get => Editor.MaxLength; set => Editor.MaxLength = value; }
        public int CaretIndex { get => Editor.CaretIndex; set => Editor.CaretIndex = value; }
        public string SelectedText => Editor.SelectedText ?? "";
        public int SelectionStart { get => Editor.SelectionStart; set => Editor.SelectionStart = value; }
        public TextWrapping TextWrapping
        {
            get => Editor.TextWrapping == Avalonia.Media.TextWrapping.Wrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
            set => Editor.TextWrapping = value == TextWrapping.NoWrap ? Avalonia.Media.TextWrapping.NoWrap : Avalonia.Media.TextWrapping.Wrap;
        }
        public ScrollBarVisibility VerticalScrollBarVisibility { get; set; }
        public ScrollBarVisibility HorizontalScrollBarVisibility { get; set; }
        public event TextChangedEventHandler TextChanged { add => AddEvent("TextChanged", value); remove => RemoveEvent("TextChanged", value); }

        internal override string GetEditorText() => Text;
        internal override void SetEditorText(string text) => Text = text;
        public void SelectAll() => Editor.SelectAll();
        public void Clear() => Text = "";
        public void Select(int start, int length)
        {
            Editor.SelectionStart = start;
            Editor.SelectionEnd = start + length;
        }
        public void ScrollToEnd() => Editor.CaretIndex = Text.Length;

        internal override void PropertyChangedInternal(DependencyProperty dp, object? oldValue, object? newValue)
        {
            base.PropertyChangedInternal(dp, oldValue, newValue);
            if (dp == TextProperty && Editor != null)
            {
                SyncEditor();
                if (!Equals(oldValue, newValue)) RaiseBubble("TextChanged", new TextChangedEventArgs());
            }
        }
    }

    public class PasswordBox : TextInputBase
    {
        private string _password = "";
        public PasswordBox() { Editor.PasswordChar = '●'; }
        public string Password
        {
            get => _password;
            set
            {
                value ??= "";
                if (_password == value) return;
                _password = value;
                SyncEditor();
                RaiseDirect("PasswordChanged");
            }
        }
        public int MaxLength { get => Editor.MaxLength; set => Editor.MaxLength = value; }
        public char PasswordChar { get => Editor.PasswordChar; set => Editor.PasswordChar = value; }
        public event RoutedEventHandler PasswordChanged { add => AddEvent("PasswordChanged", value); remove => RemoveEvent("PasswordChanged", value); }
        internal override string GetEditorText() => _password;
        internal override void SetEditorText(string text) => Password = text;
        public void Clear() => Password = "";
    }
}
