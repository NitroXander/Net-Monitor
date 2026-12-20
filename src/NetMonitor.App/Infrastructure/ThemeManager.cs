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

    public static AppTheme Selected { get; private set; } = AppTheme.Dark;
    public static AppTheme Effective { get; private set; } = AppTheme.Dark;

    /// <summary>Raised after the palette changed so custom-drawn controls can re-render.</summary>
    public static event Action? Changed;

    public static void Load()
    {
        using (var key = Registry.CurrentUser.OpenSubKey(RegistryPath))
        {
            if (Enum.TryParse<AppTheme>(key?.GetValue(RegistryValue) as string, out var saved))
                Selected = saved;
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
            Application.Current.Resources.MergedDictionaries[0] =
                new ResourceDictionary { Source = new Uri($"pack://application:,,,/Themes/{effective}.xaml") };
            ChartPalette.Refresh();
            foreach (Window window in Application.Current.Windows)
            {
                if (window is MainWindow)
                    ApplyWindowEffects(window);
            }
            Changed?.Invoke();
        }

        if (save)
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryPath);
            key.SetValue(RegistryValue, theme.ToString());
        }
    }

    /// <summary>Rounded corners everywhere; Glass also gets a translucent frame with the Windows 11 acrylic backdrop.</summary>
    public static void ApplyWindowEffects(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
        {
            window.SourceInitialized += (_, _) => ApplyWindowEffects(window);
            return;
        }

        var glass = Effective == AppTheme.Glass;
        WindowChrome.SetWindowChrome(window, new WindowChrome
        {
            CaptionHeight = 56,
            ResizeBorderThickness = new Thickness(6),
            GlassFrameThickness = glass ? new Thickness(-1) : new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false,
        });
        window.SetResourceReference(Control.BackgroundProperty, "BgBrush");
        if (HwndSource.FromHwnd(handle) is { CompositionTarget: { } target })
            target.BackgroundColor = glass ? Colors.Transparent : Colors.Black;

        SetAttribute(handle, DwmwaWindowCornerPreference, DwmwcpRound);
        SetAttribute(handle, DwmwaUseImmersiveDarkMode, Effective == AppTheme.Light ? 0 : 1);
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

    private static void SetAttribute(IntPtr handle, int attribute, int value) =>
        _ = DwmSetWindowAttribute(handle, attribute, ref value, sizeof(int));

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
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
