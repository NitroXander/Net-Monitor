using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using Microsoft.Win32;

namespace NetMonitor.App.Infrastructure;

public enum AppTheme { System, Dark, Light, Daylight }

/// <summary>
/// Swaps the colour palette at runtime and applies matching window effects (rounded corners, acrylic for the Light glass
/// theme, whole-window transparency). Daylight is the opaque white theme.
/// </summary>
public static class ThemeManager
{
    private const string RegistryPath = @"Software\NetMonitor";
    private const string RegistryValue = "Theme";
    private const string TransparencyValue = "Transparency";
    // Beyond this the window gets too faint to read or find again.
    public const int MaxTransparency = 60;

    public static AppTheme Selected { get; private set; } = AppTheme.Dark;
    public static AppTheme Effective { get; private set; } = AppTheme.Dark;

    /// <summary>Whole-window transparency in percent (0 = opaque, up to <see cref="MaxTransparency"/>).</summary>
    public static int Transparency { get; private set; }

    private static bool SeeThrough => Effective == AppTheme.Light;

    /// <summary>Raised after the palette changed so custom-drawn controls can re-render.</summary>
    public static event Action? Changed;

    public static void Load()
    {
        using (var key = Registry.CurrentUser.OpenSubKey(RegistryPath))
        {
            var savedTheme = key?.GetValue(RegistryValue) as string;
            if (savedTheme == "Glass")
                Selected = AppTheme.Light;
            else if (Enum.TryParse<AppTheme>(savedTheme, out var saved) && Enum.IsDefined(saved))
                Selected = saved;
            if (key?.GetValue(TransparencyValue) is int transparency)
                Transparency = Math.Clamp(transparency, 0, MaxTransparency);
        }
        Apply(Selected, save: false);
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category == UserPreferenceCategory.General && Selected == AppTheme.System)
                Application.Current.Dispatcher.BeginInvoke(() => Apply(AppTheme.System, save: false));
        };
    }

    public static void Apply(AppTheme theme, bool save = true)
    {
        Selected = theme;
        var effective = theme == AppTheme.System ? (SystemUsesLightTheme() ? AppTheme.Light : AppTheme.Dark) : theme;
        if (effective != Effective || !save)
        {
            Effective = effective;
            LoadPalette();
        }

        if (save)
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryPath);
            key.SetValue(RegistryValue, theme.ToString());
        }
    }

    public static void SetTransparency(int percent)
    {
        percent = Math.Clamp(percent, 0, MaxTransparency);
        if (percent == Transparency)
            return;
        Transparency = percent;
        foreach (Window window in Application.Current.Windows)
        {
            if (window is MainWindow)
                ApplyWindowEffects(window);
        }
        using var key = Registry.CurrentUser.CreateSubKey(RegistryPath);
        key.SetValue(TransparencyValue, percent, RegistryValueKind.DWord);
    }

    private static void LoadPalette()
    {
        var palette = new ResourceDictionary { Source = new Uri($"pack://application:,,,/Themes/{Effective}.xaml") };
        Application.Current.Resources.MergedDictionaries[0] = palette;
        ChartPalette.Refresh();
        foreach (Window window in Application.Current.Windows)
        {
            if (window is MainWindow)
                ApplyWindowEffects(window);
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// Rounded corners everywhere. The Light theme sits on the Windows 11 acrylic backdrop; any transparency fades the
    /// whole window (background, text and controls) over an unblurred frame so the apps behind show through.
    /// </summary>
    public static void ApplyWindowEffects(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
        {
            window.SourceInitialized += (_, _) => ApplyWindowEffects(window);
            return;
        }

        var state = new FrameState(Effective == AppTheme.Dark, SeeThrough && Transparency == 0);
        var known = s_frames.TryGetValue(handle, out var applied);
        if (!known)
            InitFrame(window, handle);
        if (!known || applied != state)
        {
            s_frames[handle] = state;
            SetAttribute(handle, DwmwaUseImmersiveDarkMode, state.Dark ? 1 : 0);
            SetAttribute(handle, DwmwaSystemBackdropType, state.Acrylic ? DwmsbtTransientWindow : DwmsbtNone);
        }

        if (VisualTreeHelper.GetChildrenCount(window) > 0 && VisualTreeHelper.GetChild(window, 0) is UIElement root)
        {
            root.Opacity = 1 - Transparency / 100.0;
        }
        else if (!s_pendingOpacity.Contains(window))
        {
            s_pendingOpacity.Add(window);
            window.ContentRendered += (_, _) =>
            {
                s_pendingOpacity.Remove(window);
                ApplyWindowEffects(window);
            };
        }
    }

    private readonly record struct FrameState(bool Dark, bool Acrylic);

    private static readonly Dictionary<IntPtr, FrameState> s_frames = new();
    private static readonly HashSet<Window> s_pendingOpacity = new();

    /// <summary>
    /// Puts the window in see-through mode once, for its whole life: WPF only sets up an alpha-capable surface when
    /// the window is first rendered, so switching it on later stays invisible until the window is minimized and restored.
    /// Solid themes simply paint an opaque background on top.
    /// </summary>
    private static void InitFrame(Window window, IntPtr handle)
    {
        window.Closed += ForgetFrame;

        WindowChrome.SetWindowChrome(window, new WindowChrome
        {
            CaptionHeight = WindowChrome.GetWindowChrome(window)?.CaptionHeight ?? 56,
            ResizeBorderThickness = new Thickness(6),
            GlassFrameThickness = new Thickness(-1),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false,
        });
        window.SetResourceReference(Control.BackgroundProperty, "BgBrush");
        if (HwndSource.FromHwnd(handle) is { CompositionTarget: { } target })
            target.BackgroundColor = Colors.Transparent;

        // With the frame extended into the client area, DWM would draw its own caption buttons under ours.
        var style = (long)GetWindowLongPtr(handle, GwlStyle);
        SetWindowLongPtr(handle, GwlStyle, (nint)(style & ~WsSysMenu));

        SetAttribute(handle, DwmwaWindowCornerPreference, DwmwcpRound);
        // Blur-behind with an empty region makes DWM honour the window's alpha without blurring or filling the frame.
        var region = CreateRectRgn(0, 0, -1, -1);
        var blur = new DwmBlurBehind { Flags = DwmBbEnable | DwmBbBlurRegion, Enable = true, Region = region };
        _ = DwmEnableBlurBehindWindow(handle, ref blur);
        DeleteObject(region);
        SetWindowPos(handle, IntPtr.Zero, 0, 0, 0, 0, SwpNoSize | SwpNoMove | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
    }

    private static void ForgetFrame(object? sender, EventArgs e)
    {
        if (sender is Window window)
            s_frames.Remove(new WindowInteropHelper(window).Handle);
    }

    private static bool SystemUsesLightTheme()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("AppsUseLightTheme") is int value && value != 0;
    }

    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaSystemBackdropType = 38;
    private const int DwmwcpRound = 2;
    private const int DwmsbtNone = 1;
    private const int DwmsbtTransientWindow = 3;

    private const int GwlStyle = -16;
    private const long WsSysMenu = 0x00080000;
    /// <summary>Dark or light standard title bar for dialogs that keep the normal Windows frame.</summary>
    public static void ApplyTitleBar(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle != IntPtr.Zero)
            SetAttribute(handle, DwmwaUseImmersiveDarkMode, Effective == AppTheme.Dark ? 1 : 0);
    }

    private static void SetAttribute(IntPtr handle, int attribute, int value) =>
        _ = DwmSetWindowAttribute(handle, attribute, ref value, sizeof(int));

    private const uint SwpNoSize = 0x1, SwpNoMove = 0x2, SwpNoZOrder = 0x4, SwpNoActivate = 0x10, SwpFrameChanged = 0x20;

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    private const int DwmBbEnable = 0x1;
    private const int DwmBbBlurRegion = 0x2;

    [StructLayout(LayoutKind.Sequential)]
    private struct DwmBlurBehind
    {
        public int Flags;
        public bool Enable;
        public IntPtr Region;
        public bool TransitionOnMaximized;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmEnableBlurBehindWindow(IntPtr hwnd, ref DwmBlurBehind blurBehind);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr handle);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(IntPtr hwnd, int index, nint value);}

/// <summary>Frozen brushes and pens for the custom-drawn controls, rebuilt from the active palette.</summary>
public sealed class ChartPalette
{
    public static ChartPalette Current { get; private set; } = new();

    public Color In { get; }
    public Color Out { get; }
    public Brush InBrush { get; }
    public Brush OutBrush { get; }
    public Brush Text { get; }
    public Brush SubText { get; }
    public Brush Tip { get; }
    public Brush MarkerFill { get; }
    public Brush Accent { get; }
    public Brush MapLand { get; }
    public Brush MapBorder { get; }
    public Brush GraphBg { get; }
    public Pen Grid { get; }
    public Pen Cursor { get; }

    private ChartPalette()
    {
        In = ColorOf("InBrush", Color.FromRgb(0xF4, 0xC4, 0x30));
        Out = ColorOf("OutBrush", Color.FromRgb(0xE8, 0x46, 0x7C));
        InBrush = Frozen(new SolidColorBrush(In));
        OutBrush = Frozen(new SolidColorBrush(Out));
        Text = Resource("TextBrush");
        SubText = Resource("SubTextBrush");
        Tip = Resource("TipBrush");
        MarkerFill = Resource("ToastBrush");
        Accent = Resource("AccentBrush");
        MapLand = Resource("MapLandBrush");
        MapBorder = Resource("MapBorderBrush");
        GraphBg = Application.Current?.TryFindResource("GraphBgBrush") as Brush ?? Brushes.Transparent;
        Grid = Frozen(new Pen(Resource("ChartGridBrush"), 1) { DashStyle = new DashStyle([4, 4], 0) });
        var sub = ColorOf("SubTextBrush", Colors.Gray);
        Cursor = Frozen(new Pen(Frozen(new SolidColorBrush(Color.FromArgb(0xA0, sub.R, sub.G, sub.B))), 1));
    }

    public static void Refresh() => Current = new ChartPalette();

    private static Brush Resource(string key) =>
        Application.Current?.TryFindResource(key) as Brush ?? Brushes.Gray;

    private static Color ColorOf(string key, Color fallback) =>
        Application.Current?.TryFindResource(key) is SolidColorBrush brush ? brush.Color : fallback;

    private static T Frozen<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
