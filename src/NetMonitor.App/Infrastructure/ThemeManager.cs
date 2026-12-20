using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using Microsoft.Win32;

namespace NetMonitor.App.Infrastructure;

public enum AppTheme { System, Dark, Light, Glass }

/// <summary>Swaps the colour palette at runtime and applies matching window effects (rounded corners, acrylic for Glass).</summary>
public static class ThemeManager
{
    private const string RegistryPath = @"Software\NetMonitor";
    private const string RegistryValue = "Theme";
    private const string TransparencyValue = "Transparency";
    private const double MaxTransparency = 0.85;
    private static readonly string[] SurfaceKeys = ["BgBrush", "TitleBarBrush", "PanelBrush"];

    public static AppTheme Selected { get; private set; } = AppTheme.Dark;
    public static AppTheme Effective { get; private set; } = AppTheme.Dark;

    /// <summary>Extra window transparency in percent (0 = the theme as designed).</summary>
    public static int Transparency { get; private set; }

    private static bool SeeThrough => Effective == AppTheme.Glass || Transparency > 0;

    /// <summary>Raised after the palette changed so custom-drawn controls can re-render.</summary>
    public static event Action? Changed;

    public static void Load()
    {
        using (var key = Registry.CurrentUser.OpenSubKey(RegistryPath))
        {
            if (Enum.TryParse<AppTheme>(key?.GetValue(RegistryValue) as string, out var saved))
                Selected = saved;
            if (key?.GetValue(TransparencyValue) is int transparency)
                Transparency = Math.Clamp(transparency, 0, 100);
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
        percent = Math.Clamp(percent, 0, 100);
        if (percent == Transparency)
            return;
        Transparency = percent;
        LoadPalette();
        using var key = Registry.CurrentUser.CreateSubKey(RegistryPath);
        key.SetValue(TransparencyValue, percent, RegistryValueKind.DWord);
    }

    private static void LoadPalette()
    {
        var palette = new ResourceDictionary { Source = new Uri($"pack://application:,,,/Themes/{Effective}.xaml") };
        var opacity = 1 - MaxTransparency * Transparency / 100.0;
        if (opacity < 1)
        {
            foreach (var key in SurfaceKeys)
            {
                if (palette[key] is Brush brush)
                    palette[key] = Fade(brush, opacity);
            }
        }
        Application.Current.Resources.MergedDictionaries[0] = palette;
        ChartPalette.Refresh();
        foreach (Window window in Application.Current.Windows)
        {
            if (window is MainWindow)
                ApplyWindowEffects(window);
        }
        Changed?.Invoke();
    }

    /// <summary>Scales the alpha of every colour in a solid or gradient brush.</summary>
    private static Brush Fade(Brush brush, double opacity)
    {
        static Color Scale(Color c, double factor) => Color.FromArgb((byte)Math.Round(c.A * factor), c.R, c.G, c.B);

        Brush faded;
        switch (brush)
        {
            case SolidColorBrush solid:
                faded = new SolidColorBrush(Scale(solid.Color, opacity));
                break;
            case GradientBrush gradient:
                var copy = gradient.Clone();
                foreach (var stop in copy.GradientStops)
                    stop.Color = Scale(stop.Color, opacity);
                faded = copy;
                break;
            default:
                return brush;
        }
        faded.Freeze();
        return faded;
    }

    /// <summary>Rounded corners everywhere; Glass or any extra transparency also gets a see-through frame over the Windows 11 acrylic backdrop.</summary>
    public static void ApplyWindowEffects(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
        {
            window.SourceInitialized += (_, _) => ApplyWindowEffects(window);
            return;
        }

        var glass = SeeThrough;
        var frame = glass ? new Thickness(-1) : new Thickness(0);
        if (WindowChrome.GetWindowChrome(window) is not { UseAeroCaptionButtons: false } chrome || chrome.GlassFrameThickness != frame)
        {
            WindowChrome.SetWindowChrome(window, new WindowChrome
            {
                CaptionHeight = 56,
                ResizeBorderThickness = new Thickness(6),
                GlassFrameThickness = frame,
                CornerRadius = new CornerRadius(0),
                UseAeroCaptionButtons = false,
            });
        }
        window.SetResourceReference(Control.BackgroundProperty, "BgBrush");
        if (HwndSource.FromHwnd(handle) is { CompositionTarget: { } target })
            target.BackgroundColor = glass ? Colors.Transparent : Colors.Black;

        // With the frame extended into the client area, DWM would draw its own caption buttons under ours.
        var style = (long)GetWindowLongPtr(handle, GwlStyle);
        SetWindowLongPtr(handle, GwlStyle, (nint)(glass ? style & ~WsSysMenu : style | WsSysMenu));

        SetAttribute(handle, DwmwaWindowCornerPreference, DwmwcpRound);
        // See-through windows sit on acrylic: dark for the Dark theme, light (tinted by the palette) otherwise.
        SetAttribute(handle, DwmwaUseImmersiveDarkMode, Effective == AppTheme.Dark ? 1 : 0);
        SetAttribute(handle, DwmwaSystemBackdropType, glass ? DwmsbtTransientWindow : DwmsbtNone);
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
    private static void SetAttribute(IntPtr handle, int attribute, int value) =>
        _ = DwmSetWindowAttribute(handle, attribute, ref value, sizeof(int));

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(IntPtr hwnd, int index, nint value);
}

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
