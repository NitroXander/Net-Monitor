using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using NetMonitor.App.Infrastructure;
using NetMonitor.Core;

namespace NetMonitor.App;

/// <summary>
/// Download and upload speed drawn on the taskbar, just left of the notification area. Windows 11 has no taskbar
/// extension point, so this is a tiny topmost tool window kept in place over the taskbar; it steps aside for
/// full-screen apps and an auto-hiding taskbar.
/// </summary>
public sealed class TaskbarMeter : Window
{
    private const string RegistryPath = @"Software\NetMonitor";
    private const string EnabledValue = "TaskbarMeter";
    private const string BitsValue = "TaskbarMeterBits";

    private static TaskbarMeter? s_current;

    private readonly TextBlock _down = new();
    private readonly TextBlock _up = new();
    private readonly DispatcherTimer _placeTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private IntPtr _handle;
    private bool _bits;

    public static bool IsShown => s_current is not null;

    /// <summary>Remembered across restarts, like the theme.</summary>
    public static bool Enabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryPath);
            return key?.GetValue(EnabledValue) is 1;
        }
        set
        {
            using (var key = Registry.CurrentUser.CreateSubKey(RegistryPath))
                key.SetValue(EnabledValue, value ? 1 : 0, RegistryValueKind.DWord);
            if (value)
                ShowMeter();
            else
                s_current?.Close();
        }
    }

    public static void ShowMeter()
    {
        if (s_current is not null)
            return;
        s_current = new TaskbarMeter();
        s_current.Closed += (_, _) => s_current = null;
        s_current.Show();
    }

    private TaskbarMeter()
    {
        Title = "NetMonitor speed meter";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        SizeToContent = SizeToContent.WidthAndHeight;
        // Almost transparent rather than transparent, so the whole area takes clicks.
        Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 12;
        UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

        using (var key = Registry.CurrentUser.OpenSubKey(RegistryPath))
            _bits = key?.GetValue(BitsValue) is 1;

        // Windows can make the window wider than its content (minimum window width), so keep the content against the tray.
        var panel = new StackPanel { Margin = new Thickness(4, 0, 2, 0), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        panel.Children.Add(Line("\u2193", Color.FromRgb(0x3D, 0xD6, 0x8C), _down));
        panel.Children.Add(Line("\u2191", Color.FromRgb(0xF4, 0xC4, 0x30), _up));
        Content = panel;
        ApplyTaskbarTheme();
        ShowRates(0, 0);

        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2)
                ((App)Application.Current).ShowMainWindow();
        };
        MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            ShowMenu();
        };

        SourceInitialized += (_, _) =>
        {
            _handle = new WindowInteropHelper(this).Handle;
            var style = GetWindowLongPtr(_handle, GwlExStyle);
            SetWindowLongPtr(_handle, GwlExStyle, style | WsExToolWindow | WsExNoActivate);
        };
        Loaded += (_, _) => Place();
        SizeChanged += (_, _) => Place();
        _placeTimer.Tick += (_, _) => Place();
        _placeTimer.Start();
        SystemEvents.UserPreferenceChanged += OnPreferenceChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        App.Live.Updated += OnLive;
        App.Live.Start();
        Closed += (_, _) =>
        {
            _placeTimer.Stop();
            SystemEvents.UserPreferenceChanged -= OnPreferenceChanged;
            SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
            App.Live.Updated -= OnLive;
            App.Live.Stop();
        };
    }

    private StackPanel Line(string arrow, Color color, TextBlock value)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal };
        line.Children.Add(new TextBlock { Text = arrow, Foreground = new SolidColorBrush(color), FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 5, 0) });
        // Fixed width, numbers against the tray, so the meter doesn't jump around as they change.
        value.MinWidth = 66;
        value.TextAlignment = TextAlignment.Right;
        line.Children.Add(value);
        return line;
    }

    private void OnLive()
    {
        var samples = App.Live.Samples;
        if (samples.Count > 0)
            ShowRates(samples[^1].In, samples[^1].Out);
        else if (!App.Live.Connected)
            ShowRates(0, 0);
    }

    private void ShowRates(double bytesIn, double bytesOut)
    {
        _down.Text = Format(bytesIn);
        _up.Text = Format(bytesOut);
        ToolTip = $"NetMonitor\nDownload {ByteFormat.Rate(bytesIn)}, upload {ByteFormat.Rate(bytesOut)}\nDouble-click to open, right-click for options";
    }

    private string Format(double bytesPerSecond)
    {
        if (!_bits)
            return ByteFormat.Rate(bytesPerSecond);
        var bits = bytesPerSecond * 8;
        return bits >= 1e9 ? $"{bits / 1e9:0.0} Gbps"
            : bits >= 1e6 ? $"{bits / 1e6:0.0} Mbps"
            : bits >= 1e3 ? $"{bits / 1e3:0.0} Kbps"
            : $"{bits:0} bps";
    }

    private void ShowMenu()
    {
        var menu = new ContextMenu { Placement = PlacementMode.MousePoint };
        var bits = new MenuItem { Header = "Show bits per second (Mbps)", IsCheckable = true, IsChecked = _bits };
        bits.Click += (_, _) =>
        {
            _bits = bits.IsChecked;
            using (var key = Registry.CurrentUser.CreateSubKey(RegistryPath))
                key.SetValue(BitsValue, _bits ? 1 : 0, RegistryValueKind.DWord);
            OnLive();
        };
        var open = new MenuItem { Header = "Open NetMonitor" };
        open.Click += (_, _) => ((App)Application.Current).ShowMainWindow();
        var mini = new MenuItem { Header = "Show Mini Viewer" };
        mini.Click += (_, _) => App.ShowMiniViewer();
        var hide = new MenuItem { Header = "Hide speed on taskbar" };
        hide.Click += (_, _) => Enabled = false;
        menu.Items.Add(open);
        menu.Items.Add(mini);
        menu.Items.Add(bits);
        menu.Items.Add(new Separator());
        menu.Items.Add(hide);
        menu.IsOpen = true;
    }

    private void OnPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e) => Dispatcher.BeginInvoke(ApplyTaskbarTheme);

    private void OnDisplayChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(Place);

    /// <summary>Text colour to suit the taskbar, which follows the Windows (not the app) light/dark setting.</summary>
    private void ApplyTaskbarTheme()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        var light = key?.GetValue("SystemUsesLightTheme") is 1;
        var brush = light ? new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A)) : Brushes.White;
        _down.Foreground = brush;
        _up.Foreground = brush;
    }

    /// <summary>Puts the meter just left of the notification area (or above it on a vertical taskbar) and on top of the taskbar.</summary>
    private void Place()
    {
        if (_handle == IntPtr.Zero)
            return;
        var taskbar = FindWindow("Shell_TrayWnd", null);
        var hide = taskbar == IntPtr.Zero || !IsWindowVisible(taskbar) || TaskbarAutoHides() || FullScreenAppRunning();
        if (hide)
        {
            if (IsVisible)
                Hide();
            return;
        }
        if (!IsVisible)
            Show();

        GetWindowRect(taskbar, out var bar);
        var tray = FindWindowEx(taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
        if (tray == IntPtr.Zero || !GetWindowRect(tray, out var notify))
            notify = new Rect32 { Left = bar.Right, Top = bar.Top, Right = bar.Right, Bottom = bar.Bottom };
        GetWindowRect(_handle, out var self);
        var width = self.Right - self.Left;
        var height = self.Bottom - self.Top;

        int x, y;
        if (bar.Right - bar.Left >= bar.Bottom - bar.Top)
        {
            x = notify.Left - width;
            y = bar.Top + (bar.Bottom - bar.Top - height) / 2;
        }
        else
        {
            x = bar.Left + (bar.Right - bar.Left - width) / 2;
            y = notify.Top - height - 4;
        }
        SetWindowPos(_handle, HwndTopmost, x, y, 0, 0, SwpNoSize | SwpNoActivate);
    }

    private static bool TaskbarAutoHides()
    {
        var data = new AppBarData { Size = (uint)Marshal.SizeOf<AppBarData>() };
        return ((int)SHAppBarMessage(AbmGetState, ref data) & AbsAutoHide) != 0;
    }

    private static bool FullScreenAppRunning() =>
        SHQueryUserNotificationState(out var state) == 0 && state is QunsBusy or QunsRunningD3DFullScreen or QunsPresentationMode;

    private const int GwlExStyle = -20;
    private const nint WsExToolWindow = 0x80;
    private const nint WsExNoActivate = 0x08000000;
    private static readonly IntPtr HwndTopmost = new(-1);
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoActivate = 0x0010;
    private const uint AbmGetState = 0x4;
    private const int AbsAutoHide = 0x1;
    private const int QunsBusy = 2;
    private const int QunsRunningD3DFullScreen = 3;
    private const int QunsPresentationMode = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect32
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AppBarData
    {
        public uint Size;
        public IntPtr Window;
        public uint CallbackMessage;
        public uint Edge;
        public Rect32 Rect;
        public IntPtr Param;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string? windowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string? windowName);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out Rect32 rect);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(IntPtr window, int index, nint value);

    [DllImport("shell32.dll")]
    private static extern UIntPtr SHAppBarMessage(uint message, ref AppBarData data);

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);
}
