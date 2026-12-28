using System.Runtime.CompilerServices;

namespace System.Windows.Threading
{
    public enum DispatcherPriority { Invalid = -1, Inactive = 0, SystemIdle = 1, ApplicationIdle = 2, ContextIdle = 3, Background = 4, Input = 5, Loaded = 6, Render = 7, DataBind = 8, Normal = 9, Send = 10 }

    public sealed class DispatcherOperation
    {
        public Task Task { get; }
        internal DispatcherOperation(Task task) { Task = task; }
        public void Abort() { }
    }

    public sealed class DispatcherOperation<T>
    {
        public Task<T> Task { get; }
        internal DispatcherOperation(Task<T> task) { Task = task; }
        public T Result => Task.GetAwaiter().GetResult();
    }

    public sealed class DispatcherFrame
    {
        internal Avalonia.Threading.DispatcherFrame Inner { get; } = new();
        public bool Continue { get => Inner.Continue; set => Inner.Continue = value; }
    }

    public sealed class Dispatcher
    {
        public static Dispatcher UI { get; } = new();
        public static Dispatcher CurrentDispatcher => UI;

        public bool CheckAccess() => Avalonia.Threading.Dispatcher.UIThread.CheckAccess();
        public void VerifyAccess()
        {
            if (!CheckAccess()) throw new InvalidOperationException("The calling thread cannot access the UI.");
        }

        public void Invoke(Action action)
        {
            if (CheckAccess()) action();
            else Avalonia.Threading.Dispatcher.UIThread.Invoke(action);
        }
        public T Invoke<T>(Func<T> action) => CheckAccess() ? action() : Avalonia.Threading.Dispatcher.UIThread.Invoke(action);
        public void Invoke(Action action, DispatcherPriority priority) => Invoke(action);

        public DispatcherOperation BeginInvoke(Action action, DispatcherPriority priority = DispatcherPriority.Normal)
        {
            var tcs = new TaskCompletionSource();
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                try { action(); tcs.TrySetResult(); }
                catch (Exception ex) { tcs.TrySetException(ex); throw; }
            }, Map(priority));
            return new DispatcherOperation(tcs.Task);
        }

        public DispatcherOperation BeginInvoke(Delegate method, params object?[] args)
        {
            return BeginInvoke(() => method.DynamicInvoke(args));
        }

        public DispatcherOperation BeginInvoke(DispatcherPriority priority, Action action) => BeginInvoke(action, priority);

        public DispatcherOperation<T> InvokeAsync<T>(Func<T> action)
        {
            var tcs = new TaskCompletionSource<T>();
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                try { tcs.TrySetResult(action()); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });
            return new DispatcherOperation<T>(tcs.Task);
        }

        public DispatcherOperation InvokeAsync(Action action) => BeginInvoke(action);

        public static void PushFrame(DispatcherFrame frame) => Avalonia.Threading.Dispatcher.UIThread.PushFrame(frame.Inner);

        private static Avalonia.Threading.DispatcherPriority Map(DispatcherPriority p) => p switch
        {
            DispatcherPriority.Background => Avalonia.Threading.DispatcherPriority.Background,
            DispatcherPriority.ApplicationIdle => Avalonia.Threading.DispatcherPriority.ApplicationIdle,
            DispatcherPriority.ContextIdle => Avalonia.Threading.DispatcherPriority.ContextIdle,
            DispatcherPriority.Loaded => Avalonia.Threading.DispatcherPriority.Loaded,
            DispatcherPriority.Render => Avalonia.Threading.DispatcherPriority.Render,
            DispatcherPriority.Input => Avalonia.Threading.DispatcherPriority.Input,
            _ => Avalonia.Threading.DispatcherPriority.Normal
        };
    }

    public sealed class DispatcherTimer
    {
        private readonly Avalonia.Threading.DispatcherTimer _timer = new();
        public DispatcherTimer() { _timer.Tick += (_, e) => Tick?.Invoke(this, e); }
        public DispatcherTimer(DispatcherPriority priority) : this() { }
        public TimeSpan Interval { get => _timer.Interval; set => _timer.Interval = value; }
        public bool IsEnabled { get => _timer.IsEnabled; set { if (value) Start(); else Stop(); } }
        public object? Tag { get; set; }
        public event EventHandler? Tick;
        public void Start() => _timer.Start();
        public void Stop() => _timer.Stop();
    }
}

namespace System.Windows.Input
{
    public enum MouseButton { Left, Middle, Right, XButton1, XButton2 }
    public enum MouseButtonState { Released, Pressed }

    [Flags]
    public enum ModifierKeys { None = 0, Alt = 1, Control = 2, Shift = 4, Windows = 8 }

    public enum Key
    {
        None = 0, Cancel, Back, Tab, Clear, LineFeed, Enter, Return = Enter, Pause, Escape,
        Space, Prior, PageUp = Prior, Next, PageDown = Next, End, Home, Left, Up, Right, Down,
        Select, Print, Execute, Snapshot, Insert, Delete, Help,
        D0, D1, D2, D3, D4, D5, D6, D7, D8, D9,
        A, B, C, D, E, F, G, H, I, J, K, L, M, N, O, P, Q, R, S, T, U, V, W, X, Y, Z,
        LWin, RWin, Apps, NumPad0, NumPad1, NumPad2, NumPad3, NumPad4, NumPad5, NumPad6, NumPad7, NumPad8, NumPad9,
        Multiply, Add, Separator, Subtract, Decimal, Divide,
        F1, F2, F3, F4, F5, F6, F7, F8, F9, F10, F11, F12,
        LeftShift, RightShift, LeftCtrl, RightCtrl, LeftAlt, RightAlt, System
    }

    public class MouseEventArgs : RoutedEventArgs
    {
        internal Func<UIElement, Point>? PositionProvider;
        internal Point AbsolutePosition;
        public MouseButtonState LeftButton { get; internal set; }
        public MouseButtonState RightButton { get; internal set; }
        public MouseButtonState MiddleButton { get; internal set; }
        public MouseEventArgs() { }

        public Point GetPosition(UIElement? relativeTo)
        {
            if (relativeTo != null && PositionProvider != null) return PositionProvider(relativeTo);
            return AbsolutePosition;
        }
    }

    public class MouseButtonEventArgs : MouseEventArgs
    {
        public MouseButton ChangedButton { get; internal set; }
        public MouseButtonState ButtonState { get; internal set; }
        public int ClickCount { get; internal set; } = 1;
    }

    public class MouseWheelEventArgs : MouseEventArgs
    {
        public int Delta { get; internal set; }
    }

    public class KeyEventArgs : RoutedEventArgs
    {
        public Key Key { get; internal set; }
        public Key SystemKey => Key;
        public bool IsRepeat { get; internal set; }
        public ModifierKeys KeyboardDeviceModifiers { get; internal set; }
    }

    public delegate void MouseEventHandler(object sender, MouseEventArgs e);
    public delegate void MouseButtonEventHandler(object sender, MouseButtonEventArgs e);
    public delegate void MouseWheelEventHandler(object sender, MouseWheelEventArgs e);
    public delegate void KeyEventHandler(object sender, KeyEventArgs e);

    public static class Keyboard
    {
        public static ModifierKeys Modifiers { get; internal set; }
        public static bool IsKeyDown(Key key) => key switch
        {
            Key.LeftCtrl or Key.RightCtrl => Modifiers.HasFlag(ModifierKeys.Control),
            Key.LeftShift or Key.RightShift => Modifiers.HasFlag(ModifierKeys.Shift),
            Key.LeftAlt or Key.RightAlt => Modifiers.HasFlag(ModifierKeys.Alt),
            _ => false
        };
        public static UIElement? FocusedElement { get; internal set; }
        public static void ClearFocus() => FocusedElement = null;
    }

    public static class Mouse
    {
        public static UIElement? Captured { get; internal set; }
        internal static Avalonia.Input.IPointer? Pointer;
        internal static Avalonia.Input.PointerEventArgs? LastEvent;
        internal static Avalonia.Input.PointerPressedEventArgs? LastPressed;
        public static Point GetPosition(UIElement relativeTo)
        {
            if (LastEvent != null)
            {
                var p = LastEvent.GetPosition(relativeTo.Host);
                return new Point(p.X, p.Y);
            }
            return new Point();
        }
    }

    public sealed class Cursor
    {
        internal Avalonia.Input.StandardCursorType Type { get; }
        private Avalonia.Input.Cursor? _cursor;
        internal Cursor(Avalonia.Input.StandardCursorType type) { Type = type; }
        internal Avalonia.Input.Cursor ToAvalonia() => _cursor ??= new Avalonia.Input.Cursor(Type);
    }

    public static class Cursors
    {
        public static Cursor Arrow { get; } = new(Avalonia.Input.StandardCursorType.Arrow);
        public static Cursor Hand { get; } = new(Avalonia.Input.StandardCursorType.Hand);
        public static Cursor IBeam { get; } = new(Avalonia.Input.StandardCursorType.Ibeam);
        public static Cursor SizeAll { get; } = new(Avalonia.Input.StandardCursorType.SizeAll);
        public static Cursor SizeWE { get; } = new(Avalonia.Input.StandardCursorType.SizeWestEast);
        public static Cursor SizeNS { get; } = new(Avalonia.Input.StandardCursorType.SizeNorthSouth);
        public static Cursor Wait { get; } = new(Avalonia.Input.StandardCursorType.Wait);
        public static Cursor Cross { get; } = new(Avalonia.Input.StandardCursorType.Cross);
        public static Cursor No { get; } = new(Avalonia.Input.StandardCursorType.No);
        public static Cursor AppStarting { get; } = new(Avalonia.Input.StandardCursorType.Wait);

        internal static Cursor FromName(string name) => name switch
        {
            "Hand" => Hand,
            "IBeam" => IBeam,
            "SizeAll" => SizeAll,
            "SizeWE" => SizeWE,
            "SizeNS" => SizeNS,
            "Wait" => Wait,
            "Cross" => Cross,
            "No" => No,
            _ => Arrow
        };
    }
}

namespace System.Windows
{
    using global::System.Windows.Input;
    using global::System.Windows.Controls;
    using global::System.Windows.Controls.Primitives;
    using Avalonia.Interactivity;

    internal static class InputBridge
    {
        private static UIElement? _hovered;

        private static UIElement? Find(object? source)
        {
            var v = source as Avalonia.Visual;
            while (v != null)
            {
                if (v is ElementHost h) return h.Owner;
                v = Avalonia.VisualTree.VisualExtensions.GetVisualParent(v);
            }
            return null;
        }

        private static ModifierKeys Mods(Avalonia.Input.KeyModifiers m)
        {
            var r = ModifierKeys.None;
            if (m.HasFlag(Avalonia.Input.KeyModifiers.Alt)) r |= ModifierKeys.Alt;
            if (m.HasFlag(Avalonia.Input.KeyModifiers.Control)) r |= ModifierKeys.Control;
            if (m.HasFlag(Avalonia.Input.KeyModifiers.Shift)) r |= ModifierKeys.Shift;
            if (m.HasFlag(Avalonia.Input.KeyModifiers.Meta)) r |= ModifierKeys.Windows;
            return r;
        }

        private static T Make<T>(Avalonia.Input.PointerEventArgs e) where T : MouseEventArgs, new()
        {
            Mouse.Pointer = e.Pointer;
            Mouse.LastEvent = e;
            Keyboard.Modifiers = Mods(e.KeyModifiers);
            var point = e.GetCurrentPoint(null);
            return new T
            {
                PositionProvider = target =>
                {
                    var p = e.GetPosition(target.Host);
                    return new Point(p.X, p.Y);
                },
                LeftButton = point.Properties.IsLeftButtonPressed ? MouseButtonState.Pressed : MouseButtonState.Released,
                RightButton = point.Properties.IsRightButtonPressed ? MouseButtonState.Pressed : MouseButtonState.Released,
                MiddleButton = point.Properties.IsMiddleButtonPressed ? MouseButtonState.Pressed : MouseButtonState.Released
            };
        }

        private static bool IsNativeEditor(object? source)
        {
            var v = source as Avalonia.Visual;
            while (v != null)
            {
                if (v is Avalonia.Controls.TextBox) return true;
                v = Avalonia.VisualTree.VisualExtensions.GetVisualParent(v);
            }
            return false;
        }

        internal static void Attach(ElementHost host)
        {
            // Events are handled once at each root host.
        }

        internal static void AttachRoot(Avalonia.Controls.Control root)
        {
            root.AddHandler(Avalonia.Input.InputElement.PointerPressedEvent, (object? _, Avalonia.Input.PointerPressedEventArgs e) =>
            {
                var target = Find(e.Source);
                if (target == null) return;
                Mouse.LastPressed = e;
                Popup.DismissOutside(target);
                var props = e.GetCurrentPoint(null).Properties;
                var button = props.PointerUpdateKind switch
                {
                    Avalonia.Input.PointerUpdateKind.RightButtonPressed => MouseButton.Right,
                    Avalonia.Input.PointerUpdateKind.MiddleButtonPressed => MouseButton.Middle,
                    _ => MouseButton.Left
                };
                var args = Make<MouseButtonEventArgs>(e);
                args.ChangedButton = button;
                args.ButtonState = MouseButtonState.Pressed;
                args.ClickCount = e.ClickCount;
                args.Source = target;
                args.OriginalSource = target;

                target.RouteInput("PreviewMouseDown", args, tunnel: true);
                if (!args.Handled)
                    target.RouteInput(button == MouseButton.Left ? "PreviewMouseLeftButtonDown" :
                        button == MouseButton.Right ? "PreviewMouseRightButtonDown" : "PreviewMouseDown", args, tunnel: true);
                if (!args.Handled)
                {
                    target.RouteInput("MouseDown", args);
                    if (!args.Handled)
                        target.RouteInput(button == MouseButton.Left ? "MouseLeftButtonDown" :
                            button == MouseButton.Right ? "MouseRightButtonDown" : "MouseDown", args);
                }
                if (!args.Handled && button == MouseButton.Left && !IsNativeEditor(e.Source))
                {
                    var window = Window.GetWindow(target);
                    if (window != null) window.TryDrag(target, e);
                }
                if (args.Handled && !IsNativeEditor(e.Source)) e.Handled = true;
            }, RoutingStrategies.Tunnel, true);

            root.AddHandler(Avalonia.Input.InputElement.PointerReleasedEvent, (object? _, Avalonia.Input.PointerReleasedEventArgs e) =>
            {
                var target = Mouse.Captured ?? Find(e.Source);
                if (target == null) return;
                var args = Make<MouseButtonEventArgs>(e);
                var button = e.InitialPressMouseButton switch
                {
                    Avalonia.Input.MouseButton.Right => MouseButton.Right,
                    Avalonia.Input.MouseButton.Middle => MouseButton.Middle,
                    _ => MouseButton.Left
                };
                args.ChangedButton = button;
                args.Source = target;
                args.OriginalSource = target;
                target.RouteInput(button == MouseButton.Right ? "PreviewMouseRightButtonUp" : "PreviewMouseLeftButtonUp", args, tunnel: true);
                if (!args.Handled)
                {
                    target.RouteInput("MouseUp", args);
                    if (!args.Handled)
                        target.RouteInput(button == MouseButton.Right ? "MouseRightButtonUp" : "MouseLeftButtonUp", args);
                }
                if (button == MouseButton.Right)
                {
                    for (UIElement? c = target; c != null; c = c.VisualParent)
                    {
                        if (c is FrameworkElement f && f.ContextMenu is { } menu)
                        {
                            menu.PlacementTarget ??= f;
                            if (menu.PlacementTarget != f) menu.PlacementTarget = f;
                            menu.IsOpen = true;
                            args.Handled = true;
                            break;
                        }
                    }
                }
                // Release any pressed buttons if the pointer was released elsewhere.
                ClearPressed(target);
                if (args.Handled && !IsNativeEditor(e.Source)) e.Handled = true;
            }, RoutingStrategies.Tunnel, true);

            root.AddHandler(Avalonia.Input.InputElement.PointerMovedEvent, (object? _, Avalonia.Input.PointerEventArgs e) =>
            {
                var hit = Find(e.Source);
                SetHovered(hit, e);
                var target = Mouse.Captured ?? hit;
                if (target == null) return;
                var args = Make<MouseEventArgs>(e);
                args.Source = target;
                args.OriginalSource = target;
                target.RouteInput("MouseMove", args);
            }, RoutingStrategies.Tunnel, true);

            root.AddHandler(Avalonia.Input.InputElement.PointerExitedEvent, (object? _, Avalonia.Input.PointerEventArgs e) =>
            {
                if (ReferenceEquals(e.Source, root)) SetHovered(null, e);
            }, RoutingStrategies.Direct, true);

            root.AddHandler(Avalonia.Input.InputElement.PointerWheelChangedEvent, (object? _, Avalonia.Input.PointerWheelEventArgs e) =>
            {
                var target = Find(e.Source);
                if (target == null) return;
                var args = Make<MouseWheelEventArgs>(e);
                args.Delta = (int)Math.Round(e.Delta.Y * 120);
                args.Source = target;
                args.OriginalSource = target;
                target.RouteInput("PreviewMouseWheel", args, tunnel: true);
                if (!args.Handled) target.RouteInput("MouseWheel", args);
                if (args.Handled) e.Handled = true;
            }, RoutingStrategies.Tunnel, true);

            root.AddHandler(Avalonia.Input.InputElement.KeyDownEvent, (object? _, Avalonia.Input.KeyEventArgs e) =>
                HandleKey(root, e, true), RoutingStrategies.Tunnel, true);
            root.AddHandler(Avalonia.Input.InputElement.KeyUpEvent, (object? _, Avalonia.Input.KeyEventArgs e) =>
                HandleKey(root, e, false), RoutingStrategies.Tunnel, true);
        }

        private static void ClearPressed(UIElement target)
        {
            var root = Window.GetWindow(target) as UIElement ?? target;
            void Walk(UIElement e)
            {
                if (e is ButtonBase b && b.IsPressed)
                    b.Put(ButtonBase.IsPressedProperty, ValuePriority.Local, false);
                foreach (var c in e.VisualChildren) Walk(c);
            }
            Walk(root);
        }

        private static void HandleKey(Avalonia.Controls.Control root, Avalonia.Input.KeyEventArgs e, bool down)
        {
            Keyboard.Modifiers = Mods(e.KeyModifiers);
            UIElement? target = Find(e.Source);
            if (target == null && root is Avalonia.Controls.Window w && w.Content is ElementHost h) target = h.Owner;
            if (target == null) return;
            Enum.TryParse<Key>(e.Key.ToString(), true, out var key);
            var args = new KeyEventArgs { Key = key, Source = target, OriginalSource = target };
            target.RouteInput(down ? "PreviewKeyDown" : "PreviewKeyUp", args, tunnel: true);
            if (!args.Handled)
            {
                if (IsNativeEditor(e.Source) && key is not (Key.Enter or Key.Escape))
                    return;
                target.RouteInput(down ? "KeyDown" : "KeyUp", args);
            }
            if (down && !args.Handled)
            {
                if (key == Key.Escape && Popup.OpenPopups.Count > 0)
                {
                    Popup.CloseAllMenus();
                    args.Handled = true;
                }
                else if (Window.GetWindow(target) is { } window)
                    window.HandleDefaultKey(key, args);
            }
            if (args.Handled) e.Handled = true;
        }

        private static void SetHovered(UIElement? target, Avalonia.Input.PointerEventArgs e)
        {
            if (ReferenceEquals(_hovered, target)) return;
            var oldPath = new List<UIElement>();
            for (var c = _hovered; c != null; c = c.VisualParent) oldPath.Add(c);
            var newPath = new List<UIElement>();
            for (var c = target; c != null; c = c.VisualParent) newPath.Add(c);
            _hovered = target;
            foreach (var c in oldPath)
            {
                if (newPath.Contains(c)) continue;
                c.Put(UIElement.IsMouseOverProperty, ValuePriority.Local, false);
                c.RouteInput("MouseLeave", Make<MouseEventArgs>(e), direct: true);
            }
            for (int i = newPath.Count - 1; i >= 0; i--)
            {
                var c = newPath[i];
                if (oldPath.Contains(c)) continue;
                c.Put(UIElement.IsMouseOverProperty, ValuePriority.Local, true);
                c.RouteInput("MouseEnter", Make<MouseEventArgs>(e), direct: true);
            }
        }
    }
}
