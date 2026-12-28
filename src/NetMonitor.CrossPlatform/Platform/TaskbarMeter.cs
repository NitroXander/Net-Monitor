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
        SetResourceReference(BackgroundProperty, "ToastBrush");
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 12;
        UseLayoutRounding = true;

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
            else
            {
                _moved = true;
                DragMove();
            }
        };
        MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            ShowMenu();
        };

        Loaded += (_, _) => Place();
        SizeChanged += (_, _) => Place();
        _placeTimer.Tick += (_, _) => Place();
        _placeTimer.Start();
        SystemEvents.UserPreferenceChanged += OnPreferenceChanged;
        App.Live.Updated += OnLive;
        App.Live.Start();
        Closed += (_, _) =>
        {
            _placeTimer.Stop();
            SystemEvents.UserPreferenceChanged -= OnPreferenceChanged;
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

    private bool _moved;

    private void Place()
    {
        if (_moved) return;
        var area = SystemParameters.WorkArea;
        var width = ActualWidth > 0 ? ActualWidth : 100;
        Left = area.Right - width - 8;
        Top = area.Bottom - Math.Max(ActualHeight, 36) - 8;
    }
}
