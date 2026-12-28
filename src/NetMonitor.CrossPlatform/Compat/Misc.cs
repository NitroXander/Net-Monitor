using System.Globalization;
using System.Windows.Media;

namespace System.Windows.Automation
{
    public static class AutomationProperties
    {
        public static readonly DependencyProperty NameProperty =
            DependencyProperty.RegisterAttached("Name", typeof(string), typeof(AutomationProperties), new PropertyMetadata(""));
        public static readonly DependencyProperty HelpTextProperty =
            DependencyProperty.RegisterAttached("HelpText", typeof(string), typeof(AutomationProperties), new PropertyMetadata(""));
        public static string GetName(DependencyObject e) => e.Get<string>(NameProperty) ?? "";
        public static void SetName(DependencyObject e, string name)
        {
            e.SetValue(NameProperty, name);
            if (e is UIElement u)
            {
                Avalonia.Automation.AutomationProperties.SetName(u.Host, name);
                if (u is Controls.TextInputBase t)
                    Avalonia.Automation.AutomationProperties.SetName(t.Editor, name);
            }
        }
        public static string GetHelpText(DependencyObject e) => e.Get<string>(HelpTextProperty) ?? "";
        public static void SetHelpText(DependencyObject e, string text) => e.SetValue(HelpTextProperty, text);
    }
}

namespace System.Windows.Interop
{
    public sealed class WindowInteropHelper
    {
        private readonly Window _window;
        public WindowInteropHelper(Window window) { _window = window; }
        public IntPtr Handle => _window.Native.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        public IntPtr Owner { get; set; }
        public IntPtr EnsureHandle() => Handle;
    }

    public sealed class HwndTarget
    {
        public Color BackgroundColor { get; set; }
    }

    public sealed class HwndSource
    {
        public HwndTarget CompositionTarget { get; } = new();
        public static HwndSource? FromHwnd(IntPtr hwnd) => hwnd == IntPtr.Zero ? null : new HwndSource();
    }
}

namespace System.Windows.Controls
{
    public enum CalendarSelectionMode { SingleDate, SingleRange, MultipleRange }
    public enum CalendarMode { Month, Year, Decade, Century }

    public class Calendar : Control
    {
        private DateTime? _selected;
        private DateTime _display = DateTime.Today;
        private readonly StackPanel _root = new();

        public CalendarSelectionMode SelectionMode { get; set; }
        public CalendarMode DisplayMode { get; set; }
        public DateTime? DisplayDateStart { get; set; }
        public DateTime? DisplayDateEnd { get; set; }
        public event EventHandler<SelectionChangedEventArgs>? SelectedDatesChanged;

        public Calendar()
        {
            SetSingleVisual(_root);
            Width = 280;
            Rebuild();
        }

        public DateTime? SelectedDate
        {
            get => _selected;
            set
            {
                var old = _selected;
                _selected = value?.Date;
                Rebuild();
                if (old != _selected)
                    SelectedDatesChanged?.Invoke(this, new SelectionChangedEventArgs(
                        old.HasValue ? new object[] { old.Value } : Array.Empty<object>(),
                        _selected.HasValue ? new object[] { _selected.Value } : Array.Empty<object>()));
            }
        }

        public DateTime DisplayDate
        {
            get => _display;
            set { _display = value; Rebuild(); }
        }

        private void Rebuild()
        {
            _root.Children.Clear();
            var border = new Border { Padding = new Thickness(10), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8) };
            border.SetResourceReference(Border.BackgroundProperty, "ToastBrush");
            border.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
            var stack = new StackPanel();
            border.Child = stack;
            _root.Children.Add(border);

            var header = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            var prev = new Button { Content = "\uE76B", FontFamily = new FontFamily("Segoe Fluent Icons"), Padding = new Thickness(8, 4, 8, 4) };
            var next = new Button { Content = "\uE76C", FontFamily = new FontFamily("Segoe Fluent Icons"), Padding = new Thickness(8, 4, 8, 4) };
            prev.Click += (_, _) => DisplayDate = _display.AddMonths(-1);
            next.Click += (_, _) => DisplayDate = _display.AddMonths(1);
            DockPanel.SetDock(prev, Dock.Left);
            DockPanel.SetDock(next, Dock.Right);
            header.Children.Add(prev);
            header.Children.Add(next);
            header.Children.Add(new TextBlock
            {
                Text = _display.ToString("MMMM yyyy", CultureInfo.CurrentCulture),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                FontWeight = FontWeight.SemiBold
            });
            stack.Children.Add(header);

            var days = new Primitives.UniformGrid { Columns = 7, Rows = 7 };
            var firstDay = CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
            for (int i = 0; i < 7; i++)
            {
                var d = (DayOfWeek)(((int)firstDay + i) % 7);
                days.Children.Add(new TextBlock
                {
                    Text = CultureInfo.CurrentCulture.DateTimeFormat.GetShortestDayName(d),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 2, 0, 4)
                });
            }
            var first = new DateTime(_display.Year, _display.Month, 1);
            int offset = ((int)first.DayOfWeek - (int)firstDay + 7) % 7;
            for (int i = 0; i < 42; i++)
            {
                var date = first.AddDays(i - offset);
                var b = new Button
                {
                    Content = date.Day.ToString(CultureInfo.CurrentCulture),
                    Padding = new Thickness(0, 4, 0, 4),
                    Margin = new Thickness(1),
                    Background = Brushes.Transparent,
                    Opacity = date.Month == first.Month ? 1 : 0.45,
                    IsEnabled = (DisplayDateStart == null || date >= DisplayDateStart.Value.Date) &&
                                (DisplayDateEnd == null || date <= DisplayDateEnd.Value.Date)
                };
                if (_selected == date)
                {
                    b.SetResourceReference(BackgroundProperty, "AccentBrush");
                    b.Foreground = Brushes.White;
                }
                else if (date == DateTime.Today)
                    b.SetResourceReference(BackgroundProperty, "SelectedBrush");
                b.Click += (_, _) =>
                {
                    if (_selected == date)
                        SelectedDatesChanged?.Invoke(this, new SelectionChangedEventArgs(new object[] { date }, new object[] { date }));
                    else SelectedDate = date;
                };
                days.Children.Add(b);
            }
            stack.Children.Add(days);
        }

        internal override void OnEnsureInitialized() { }
    }
}

namespace System.Windows
{
    public enum MessageBoxButton { OK, OKCancel, YesNoCancel, YesNo }
    public enum MessageBoxResult { None = 0, OK = 1, Cancel = 2, Yes = 6, No = 7 }
    public enum MessageBoxImage { None = 0, Error = 16, Hand = 16, Stop = 16, Question = 32, Exclamation = 48, Warning = 48, Asterisk = 64, Information = 64 }

    public static class MessageBox
    {
        public static MessageBoxResult Show(string message) => Show(null, message, "NetMonitor");
        public static MessageBoxResult Show(string message, string caption) => Show(null, message, caption);
        public static MessageBoxResult Show(string message, string caption, MessageBoxButton button) => Show(null, message, caption, button);
        public static MessageBoxResult Show(string message, string caption, MessageBoxButton button, MessageBoxImage image) => Show(null, message, caption, button, image);
        public static MessageBoxResult Show(Window? owner, string message) => Show(owner, message, "NetMonitor");
        public static MessageBoxResult Show(Window? owner, string message, string caption) => Show(owner, message, caption, MessageBoxButton.OK);
        public static MessageBoxResult Show(Window? owner, string message, string caption, MessageBoxButton button) => Show(owner, message, caption, button, MessageBoxImage.None);

        public static MessageBoxResult Show(Window? owner, string message, string caption, MessageBoxButton button, MessageBoxImage image)
        {
            var result = button switch
            {
                MessageBoxButton.YesNo => MessageBoxResult.No,
                MessageBoxButton.OK => MessageBoxResult.OK,
                _ => MessageBoxResult.Cancel
            };
            var w = new Window
            {
                Title = caption,
                Width = 440,
                SizeToContent = SizeToContent.Height,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = owner == null,
                WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
                Owner = owner
            };
            w.SetResourceReference(ControlBackground, "ToastBrush");
            w.SetResourceReference(Controls.Control.ForegroundProperty, "TextBrush");
            var panel = new Controls.StackPanel { Margin = new Thickness(20) };
            panel.Children.Add(new Controls.TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 18) });
            var buttons = new Controls.StackPanel { Orientation = Controls.Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            MessageBoxResult[] choices = button switch
            {
                MessageBoxButton.OKCancel => [MessageBoxResult.OK, MessageBoxResult.Cancel],
                MessageBoxButton.YesNo => [MessageBoxResult.Yes, MessageBoxResult.No],
                MessageBoxButton.YesNoCancel => [MessageBoxResult.Yes, MessageBoxResult.No, MessageBoxResult.Cancel],
                _ => [MessageBoxResult.OK]
            };
            for (int i = 0; i < choices.Length; i++)
            {
                var choice = choices[i];
                var b = new Controls.Button
                {
                    Content = choice.ToString(),
                    MinWidth = 76,
                    Margin = new Thickness(8, 0, 0, 0),
                    IsDefault = i == 0,
                    IsCancel = choice is MessageBoxResult.Cancel || (choices.Length == 1)
                };
                b.Click += (_, _) => { result = choice; w.Close(); };
                buttons.Children.Add(b);
            }
            panel.Children.Add(buttons);
            w.Content = panel;
            w.ShowDialog();
            return result;
        }

        private static DependencyProperty ControlBackground => Controls.Control.BackgroundProperty;
    }

    public static class Clipboard
    {
        public static void SetText(string text)
        {
            var w = Application.Current?.Windows.FirstOrDefault(x => x.IsActive) ?? Application.Current?.Windows.FirstOrDefault();
            var clipboard = w?.Native.Clipboard;
            if (clipboard != null)
                Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, text);
        }

        public static string GetText()
        {
            var w = Application.Current?.Windows.FirstOrDefault(x => x.IsActive) ?? Application.Current?.Windows.FirstOrDefault();
            var clipboard = w?.Native.Clipboard;
            if (clipboard == null) return "";
            var task = Avalonia.Input.Platform.ClipboardExtensions.TryGetTextAsync(clipboard);
            return task.GetAwaiter().GetResult() ?? "";
        }
    }
}
