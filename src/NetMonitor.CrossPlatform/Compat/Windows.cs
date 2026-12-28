using System.Collections;
using System.ComponentModel;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;

namespace System.Windows
{

public enum WindowState { Normal, Minimized, Maximized }
public enum WindowStyle { None, SingleBorderWindow, ThreeDBorderWindow, ToolWindow }
public enum WindowStartupLocation { Manual, CenterScreen, CenterOwner }
public enum ResizeMode { NoResize, CanMinimize, CanResize, CanResizeWithGrip }
public enum SizeToContent { Manual, Width, Height, WidthAndHeight }
public enum ShutdownMode { OnLastWindowClose, OnMainWindowClose, OnExplicitShutdown }

public class Window : ContentControl
{
    internal Avalonia.Controls.Window Native { get; }
    internal bool WindowShown { get; private set; }
    private bool _closed;
    private bool _allowClose;
    private string _title = "";
    private WindowStartupLocation _startup;
    private WindowStyle _style = WindowStyle.SingleBorderWindow;
    private ResizeMode _resize = ResizeMode.CanResize;
    private bool _transparent;
    private bool _closedForReal;
    private double _left = double.NaN, _top = double.NaN;
    private ImageSource? _icon;
    private bool? _dialogResult;
    private Threading.DispatcherFrame? _frame;

    public Window()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        Native = new Avalonia.Controls.Window();
        Host.IsRoot = true;
        Host.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        Host.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch;
        Native.Content = Host;
        Native.Background = Avalonia.Media.Brushes.Transparent;
        Native.TransparencyLevelHint = [Avalonia.Controls.WindowTransparencyLevel.Transparent];
        InputBridge.AttachRoot(Native);

        Native.Closing += (_, e) =>
        {
            if (_allowClose) return;
            var args = new CancelEventArgs();
            OnClosing(args);
            if (args.Cancel) e.Cancel = true;
        };
        Native.Closed += (_, _) =>
        {
            _closed = true;
            WindowShown = false;
            OnDetachedTree();
            Application.Current?.Windows.Remove(this);
            if (_frame != null) _frame.Continue = false;
            OnClosed(EventArgs.Empty);
            Application.Current?.WindowClosed(this);
        };
        Native.Opened += (_, _) =>
        {
            SourceInitialized?.Invoke(this, EventArgs.Empty);
            LayoutWindow();
            Dispatcher.BeginInvoke(() => ContentRendered?.Invoke(this, EventArgs.Empty));
        };
        Native.Activated += (_, _) => { IsActive = true; Activated?.Invoke(this, EventArgs.Empty); };
        Native.Deactivated += (_, _) => { IsActive = false; Deactivated?.Invoke(this, EventArgs.Empty); };
        Native.PropertyChanged += (_, e) =>
        {
            if (e.Property == Avalonia.Controls.Window.WindowStateProperty)
            {
                StateChanged?.Invoke(this, EventArgs.Empty);
                OnStateChanged(EventArgs.Empty);
            }
        };
        Native.PositionChanged += (_, e) => LocationChanged?.Invoke(this, EventArgs.Empty);
    }

    public string Title { get => _title; set { _title = value; Native.Title = value; } }
    public Window? Owner { get; set; }
    public bool IsActive { get; private set; }
    public bool ShowActivated { get => Native.ShowActivated; set => Native.ShowActivated = value; }
    public bool ShowInTaskbar { get => Native.ShowInTaskbar; set => Native.ShowInTaskbar = value; }
    public bool Topmost { get => Native.Topmost; set => Native.Topmost = value; }

    public WindowState WindowState
    {
        get => Native.WindowState switch
        {
            Avalonia.Controls.WindowState.Minimized => WindowState.Minimized,
            Avalonia.Controls.WindowState.Maximized or Avalonia.Controls.WindowState.FullScreen => WindowState.Maximized,
            _ => WindowState.Normal
        };
        set => Native.WindowState = value switch
        {
            WindowState.Minimized => Avalonia.Controls.WindowState.Minimized,
            WindowState.Maximized => Avalonia.Controls.WindowState.Maximized,
            _ => Avalonia.Controls.WindowState.Normal
        };
    }

    public WindowStyle WindowStyle { get => _style; set { _style = value; UpdateChrome(); } }
    public ResizeMode ResizeMode
    {
        get => _resize;
        set
        {
            _resize = value;
            Native.CanResize = value is ResizeMode.CanResize or ResizeMode.CanResizeWithGrip;
            Native.CanMaximize = Native.CanResize;
        }
    }
    public bool AllowsTransparency { get => _transparent; set => _transparent = value; }
    public WindowStartupLocation WindowStartupLocation
    {
        get => _startup;
        set
        {
            _startup = value;
            Native.WindowStartupLocation = value switch
            {
                WindowStartupLocation.CenterScreen => Avalonia.Controls.WindowStartupLocation.CenterScreen,
                WindowStartupLocation.CenterOwner => Avalonia.Controls.WindowStartupLocation.CenterOwner,
                _ => Avalonia.Controls.WindowStartupLocation.Manual
            };
        }
    }
    public SizeToContent SizeToContent
    {
        get => (SizeToContent)(int)Native.SizeToContent;
        set => Native.SizeToContent = (Avalonia.Controls.SizeToContent)(int)value;
    }
    public ImageSource? Icon
    {
        get => _icon;
        set
        {
            _icon = value;
            if (value != null)
            {
                try
                {
                    using var s = XamlLoader.OpenResource("Assets/NetMonitor.ico");
                    if (s != null) Native.Icon = new Avalonia.Controls.WindowIcon(s);
                }
                catch (Exception) { }
            }
        }
    }

    public double Left
    {
        get => WindowShown ? Native.Position.X / Scale : _left;
        set
        {
            _left = value;
            if (!double.IsNaN(value))
                Native.Position = new Avalonia.PixelPoint((int)Math.Round(value * Scale), Native.Position.Y);
        }
    }
    public double Top
    {
        get => WindowShown ? Native.Position.Y / Scale : _top;
        set
        {
            _top = value;
            if (!double.IsNaN(value))
                Native.Position = new Avalonia.PixelPoint(Native.Position.X, (int)Math.Round(value * Scale));
        }
    }
    private double Scale => Native.RenderScaling > 0 ? Native.RenderScaling : 1;

    public bool? DialogResult
    {
        get => _dialogResult;
        set
        {
            _dialogResult = value;
            if (value.HasValue) Close();
        }
    }

    public event CancelEventHandler? Closing;
    public event EventHandler? Closed;
    public event EventHandler? SourceInitialized;
    public event EventHandler? ContentRendered;
    public event EventHandler? StateChanged;
    public event EventHandler? Activated;
    public event EventHandler? Deactivated;
    public event EventHandler? LocationChanged;

    protected virtual void OnClosing(CancelEventArgs e) => Closing?.Invoke(this, e);
    protected virtual void OnClosed(EventArgs e) => Closed?.Invoke(this, e);
    protected virtual void OnStateChanged(EventArgs e) { }
    protected virtual void OnSourceInitialized(EventArgs e) { }

    internal void UpdateChrome()
    {
        bool custom = _style == WindowStyle.None || WindowChrome.GetWindowChrome(this) != null;
        Native.SystemDecorations = custom ? Avalonia.Controls.SystemDecorations.None : Avalonia.Controls.SystemDecorations.Full;
    }

    private void SyncNative()
    {
        if (!double.IsNaN(Width)) Native.Width = Width;
        if (!double.IsNaN(Height)) Native.Height = Height;
        Native.MinWidth = MinWidth;
        Native.MinHeight = MinHeight;
        Native.MaxWidth = MaxWidth;
        Native.MaxHeight = MaxHeight;
        if (SizeToContent is SizeToContent.Height or SizeToContent.WidthAndHeight)
            Native.Height = double.NaN;
        if (SizeToContent is SizeToContent.Width or SizeToContent.WidthAndHeight)
            Native.Width = double.NaN;
        UpdateChrome();
    }

    internal override void PropertyChangedInternal(DependencyProperty dp, object? oldValue, object? newValue)
    {
        base.PropertyChangedInternal(dp, oldValue, newValue);
        if (Native == null) return;
        switch (dp.Name)
        {
            case "Width":
                if (SizeToContent is SizeToContent.Manual or SizeToContent.Height) Native.Width = Width;
                break;
            case "Height":
                if (SizeToContent is SizeToContent.Manual or SizeToContent.Width) Native.Height = Height;
                break;
            case "MinWidth": Native.MinWidth = MinWidth; break;
            case "MinHeight": Native.MinHeight = MinHeight; break;
            case "MaxWidth": Native.MaxWidth = MaxWidth; break;
            case "MaxHeight": Native.MaxHeight = MaxHeight; break;
        }
    }

    public void Show()
    {
        if (_closed) throw new InvalidOperationException("Cannot show a closed window.");
        SyncNative();
        EnsureInitialized();
        if (!WindowShown)
        {
            WindowShown = true;
            Application.Current?.Windows.Add(this);
            if (Application.Current != null && Application.Current.MainWindow == null && this is not null && ShowInTaskbar)
                Application.Current.MainWindow = this;
            if (Owner != null && Owner.WindowShown && !Owner._closed)
                Native.Show(Owner.Native);
            else
                Native.Show();
        }
        else Native.Show();
        OnAttachedTree();
        LayoutWindow();
    }

    public bool? ShowDialog()
    {
        _dialogResult = null;
        _frame = new Threading.DispatcherFrame();
        Show();
        if (!_closed) Threading.Dispatcher.PushFrame(_frame);
        _frame = null;
        return _dialogResult;
    }

    public void Hide()
    {
        Native.Hide();
        WindowShown = false;
        OnDetachedTree();
    }

    public void Close()
    {
        if (_closed) return;
        if (!WindowShown && !_closed)
        {
            // Closing a window that has not been shown still raises the normal events.
        }
        Native.Close();
    }

    internal void ForceClose()
    {
        _allowClose = true;
        Native.Close();
    }

    public bool Activate()
    {
        Native.Activate();
        return true;
    }

    public void DragMove()
    {
        if (Mouse.LastPressed != null) Native.BeginMoveDrag(Mouse.LastPressed);
    }

    internal void TryDrag(UIElement target, Avalonia.Input.PointerPressedEventArgs e)
    {
        var chrome = WindowChrome.GetWindowChrome(this);
        if (chrome == null) return;
        var p = e.GetPosition(Host);
        if (p.Y > chrome.CaptionHeight) return;
        for (UIElement? c = target; c != null; c = c.VisualParent)
        {
            if (c is PrimitivesMarker) return;
            if (c is Controls.Primitives.ButtonBase || c is TextInputBase || c is ComboBox || c is Slider) return;
            if (WindowChrome.GetIsHitTestVisibleInChrome(c)) return;
        }
        if (e.ClickCount == 2)
        {
            if (ResizeMode is ResizeMode.CanResize or ResizeMode.CanResizeWithGrip)
                WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            return;
        }
        Native.BeginMoveDrag(e);
    }

    private sealed class PrimitivesMarker : UIElement { }

    internal void HandleDefaultKey(Key key, KeyEventArgs args)
    {
        if (key is not (Key.Enter or Key.Escape)) return;
        Button? Find(UIElement root)
        {
            if (root is Button b && b.IsEnabled && b.Visibility == Visibility.Visible &&
                ((key == Key.Enter && b.IsDefault) || (key == Key.Escape && b.IsCancel)))
                return b;
            foreach (var c in root.VisualChildren)
            {
                var f = Find(c);
                if (f != null) return f;
            }
            return null;
        }
        var button = Find(this);
        if (button != null)
        {
            button.PerformClick();
            args.Handled = true;
        }
    }

    private int _layoutQueued;

    internal void QueueLayout()
    {
        if (_closed || Interlocked.Exchange(ref _layoutQueued, 1) == 1) return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _layoutQueued, 0);
            if (!_closed && WindowShown) LayoutWindow();
        }, Avalonia.Threading.DispatcherPriority.Render);
    }

    internal void LayoutWindow()
    {
        var size = Native.ClientSize;
        if (size.Width <= 0 || size.Height <= 0) return;
        if (SizeToContent != SizeToContent.Manual && WindowState == WindowState.Normal)
        {
            var desired = HostMeasure(new Size(size.Width, size.Height));
            double width = SizeToContent is SizeToContent.Width or SizeToContent.WidthAndHeight
                ? Math.Max(MinWidth, Math.Min(MaxWidth, desired.Width)) : size.Width;
            double height = SizeToContent is SizeToContent.Height or SizeToContent.WidthAndHeight
                ? Math.Max(MinHeight, Math.Min(MaxHeight, desired.Height)) : size.Height;
            if (width > 0 && height > 0 && (Math.Abs(width - size.Width) > 0.5 || Math.Abs(height - size.Height) > 0.5))
            {
                if (SizeToContent is SizeToContent.Width or SizeToContent.WidthAndHeight) Native.Width = width;
                if (SizeToContent is SizeToContent.Height or SizeToContent.WidthAndHeight) Native.Height = height;
                Host.InvalidateMeasure();
                Native.UpdateLayout();
                size = Native.ClientSize;
            }
        }
        ArrangeWindow(new Size(size.Width, size.Height));
        Native.UpdateLayout();
    }

    private bool _arranging;
    internal void ArrangeWindow(Size size)
    {
        if (_arranging) return;
        _arranging = true;
        try
        {
            EnsureInitialized();
            var old = RenderSize;
            RenderSize = size;
            LayoutRect = new Rect(size);
            foreach (var c in VisualChildren.ToArray())
                c.Measure(size);
            base.ArrangeOverride(size);
            if (!old.Equals(size)) RaiseSizeChanged(old, size);
        }
        finally { _arranging = false; }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var c in VisualChildren) c.Measure(availableSize);
        return VisualChildren.Count > 0 ? VisualChildren[0].DesiredSize : availableSize;
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (Background != null) dc.DrawRectangle(Background, null, new Rect(RenderSize));
    }

    public static Window? GetWindow(DependencyObject? d)
    {
        for (UIElement? e = d as UIElement; e != null; e = e.VisualParent)
        {
            if (e is Window w) return w;
            if (e is Controls.Primitives.Popup p && p.PlacementTarget != null && !ReferenceEquals(p.PlacementTarget, p))
                return GetWindow(p.PlacementTarget);
        }
        return null;
    }
}

public class StartupEventArgs : EventArgs
{
    public string[] Args { get; }
    public StartupEventArgs(string[] args) { Args = args; }
}
public class ExitEventArgs : EventArgs
{
    public int ApplicationExitCode { get; set; }
}

public sealed class WindowCollection : IEnumerable<Window>
{
    private readonly List<Window> _windows = new();
    public int Count => _windows.Count;
    public Window this[int index] => _windows[index];
    internal void Add(Window w) { if (!_windows.Contains(w)) _windows.Add(w); }
    internal void Remove(Window w) => _windows.Remove(w);
    public IEnumerator<Window> GetEnumerator() => _windows.ToList().GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

public sealed class StreamResourceInfo
{
    public Stream Stream { get; }
    public string ContentType { get; } = "";
    public StreamResourceInfo(Stream stream) { Stream = stream; }
}

public class Application
{
    public static Application Current { get; internal set; } = null!;
    private ResourceDictionary _resources = new();
    public ResourceDictionary Resources
    {
        get => _resources;
        set { _resources = value; ResourcesChanged.Notify(); }
    }
    public WindowCollection Windows { get; } = new();
    public Window? MainWindow { get; set; }
    public ShutdownMode ShutdownMode { get; set; } = ShutdownMode.OnLastWindowClose;
    public Threading.Dispatcher Dispatcher => Threading.Dispatcher.UI;
    public event StartupEventHandler? Startup;
    public event ExitEventHandler? Exit;

    public Application()
    {
        Current = this;
    }

    public object FindResource(object key) =>
        TryFindResource(key) ?? throw new InvalidOperationException($"Cannot find resource '{key}'.");

    public object? TryFindResource(object key) =>
        _resources.TryGet(key, out var value) ? value : null;

    public static StreamResourceInfo? GetResourceStream(Uri uri)
    {
        var s = XamlLoader.OpenResource(uri.OriginalString);
        return s == null ? null : new StreamResourceInfo(s);
    }

    internal void Start(string[] args)
    {
        var e = new StartupEventArgs(args);
        OnStartup(e);
        Startup?.Invoke(this, e);
    }

    protected virtual void OnStartup(StartupEventArgs e) { }
    protected virtual void OnExit(ExitEventArgs e) { }

    private bool _shutdown;
    public void Shutdown() => Shutdown(0);
    public void Shutdown(int exitCode)
    {
        if (_shutdown) return;
        _shutdown = true;
        foreach (var w in Windows.ToArray()) w.ForceClose();
        var e = new ExitEventArgs { ApplicationExitCode = exitCode };
        OnExit(e);
        Exit?.Invoke(this, e);
        if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
            desktop.Shutdown(exitCode);
    }

    internal void WindowClosed(Window w)
    {
        if (ReferenceEquals(MainWindow, w)) MainWindow = null;
        if (ShutdownMode == ShutdownMode.OnLastWindowClose && Windows.Count == 0) Shutdown();
        else if (ShutdownMode == ShutdownMode.OnMainWindowClose && MainWindow == null) Shutdown();
    }
}

public delegate void StartupEventHandler(object sender, StartupEventArgs e);
public delegate void ExitEventHandler(object sender, ExitEventArgs e);

public static class SystemParameters
{
    public static Rect WorkArea
    {
        get
        {
            var screen = PrimaryScreen();
            if (screen != null)
            {
                var a = screen.WorkingArea;
                double s = screen.Scaling > 0 ? screen.Scaling : 1;
                return new Rect(a.X / s, a.Y / s, a.Width / s, a.Height / s);
            }
            return new Rect(0, 0, 1920, 1080);
        }
    }
    public static double PrimaryScreenWidth => WorkArea.Width;
    public static double PrimaryScreenHeight => WorkArea.Height;

    private static Avalonia.Platform.Screen? PrimaryScreen()
    {
        foreach (var w in Application.Current?.Windows ?? new WindowCollection())
        {
            var screens = w.Native.Screens;
            if (screens != null) return screens.ScreenFromWindow(w.Native) ?? screens.Primary;
        }
        return null;
    }
}

}

namespace System.Windows.Shell
{
    public class WindowChrome
    {
        public double CaptionHeight { get; set; } = 32;
        public Thickness ResizeBorderThickness { get; set; }
        public Thickness GlassFrameThickness { get; set; }
        public CornerRadius CornerRadius { get; set; }
        public bool UseAeroCaptionButtons { get; set; }

        public static readonly DependencyProperty WindowChromeProperty =
            DependencyProperty.RegisterAttached("WindowChrome", typeof(WindowChrome), typeof(WindowChrome));
        public static readonly DependencyProperty IsHitTestVisibleInChromeProperty =
            DependencyProperty.RegisterAttached("IsHitTestVisibleInChrome", typeof(bool), typeof(WindowChrome), new PropertyMetadata(false));

        public static WindowChrome? GetWindowChrome(Window window) => window.Get<WindowChrome?>(WindowChromeProperty);
        public static void SetWindowChrome(Window window, WindowChrome? chrome)
        {
            window.SetValue(WindowChromeProperty, chrome);
            window.UpdateChrome();
        }
        public static bool GetIsHitTestVisibleInChrome(UIElement e) => e.Get<bool>(IsHitTestVisibleInChromeProperty);
        public static void SetIsHitTestVisibleInChrome(UIElement e, bool value) => e.SetValue(IsHitTestVisibleInChromeProperty, value);
    }
}
