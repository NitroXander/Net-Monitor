using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace NetMonitor.App.Infrastructure;

/// <summary>
/// Stacked, self-dismissing notification cards in the bottom-right corner of the work area.
/// The host window exists only while at least one card is on screen.
/// </summary>
public sealed record ToastAction(string Label, Action Run, bool Primary = false);

public sealed class ToastNotifier
{
    private const int MaxVisible = 4;

    private readonly Action _onClick;
    private ToastWindow? _window;

    public ToastNotifier(Action onClick) => _onClick = onClick;

    public void Show(string title, string detail, string? iconPath, params ToastAction[] actions) =>
        ShowCard(title, detail, iconPath, null, actions);

    public void ShowDetailed(string title, string detail, Action onClick, params ToastAction[] actions) =>
        ShowCard(title, detail, null, onClick, actions);

    private void ShowCard(string title, string detail, string? iconPath, Action? onClick, ToastAction[] actions)
    {
        _window ??= CreateWindow();
        var card = new ToastCard(title, detail, IconCache.Get(iconPath) ?? AppIcon.Image, onClick ?? _onClick, actions, detailed: onClick is not null);
        card.Removed += () =>
        {
            _window?.Stack.Children.Remove(card);
            if (_window is { Stack.Children.Count: 0 })
            {
                _window.Close();
                _window = null;
            }
        };
        _window.Stack.Children.Add(card);
        card.Appear();

        var active = _window.Stack.Children.OfType<ToastCard>().Where(c => !c.IsLeaving).ToList();
        foreach (var old in active.Take(Math.Max(0, active.Count - MaxVisible)))
            old.Dismiss(fast: true);
    }

    public void CloseAll()
    {
        _window?.Close();
        _window = null;
    }

    private static ToastWindow CreateWindow()
    {
        var window = new ToastWindow();
        window.Show();
        return window;
    }
}

internal sealed class ToastWindow : Window
{
    private const int GwlExStyle = -20;
    private const long WsExToolWindow = 0x80, WsExNoActivate = 0x08000000;

    public StackPanel Stack { get; } = new() { Margin = new Thickness(16, 16, 16, 8), VerticalAlignment = VerticalAlignment.Bottom };

    public ToastWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Width = 392;
        SizeToContent = SizeToContent.Height;
        Content = Stack;
        SizeChanged += (_, _) => Place();
        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            SetWindowLongPtr(handle, GwlExStyle, (nint)((long)GetWindowLongPtr(handle, GwlExStyle) | WsExToolWindow | WsExNoActivate));
        };
    }

    private void Place()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Right - Width;
        Top = area.Bottom - ActualHeight;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);
}

/// <summary>One notification: slides in, holds, fades out slowly, then collapses so the stack closes the gap.</summary>
internal sealed class ToastCard : Border
{
    private static readonly TimeSpan HoldTime = TimeSpan.FromSeconds(7);
    private static readonly TimeSpan ActionHoldTime = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan HoldAfterHover = TimeSpan.FromSeconds(3);
    private static readonly Duration FadeTime = TimeSpan.FromSeconds(1.8);

    private readonly DispatcherTimer _hold = new();
    private readonly TimeSpan _holdTime;
    private readonly TranslateTransform _slide = new();
    private readonly ScaleTransform _collapse = new(1, 1);
    private readonly Border _card;
    private bool _fading;

    public event Action? Removed;

    public bool IsLeaving { get; private set; }

    public ToastCard(string title, string detail, ImageSource icon, Action onClick, IReadOnlyList<ToastAction> actions, bool detailed = false)
    {
        _holdTime = actions.Count > 0 ? ActionHoldTime : HoldTime;
        Padding = new Thickness(0, 0, 0, 10);
        LayoutTransform = _collapse;

        var res = Application.Current.Resources;
        var close = new Button
        {
            Content = "\uE711",
            FontFamily = (FontFamily)res["IconFont"],
            FontSize = 9,
            Padding = new Thickness(6),
            Background = Brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Top,
            ToolTip = "Dismiss",
        };
        close.Click += (_, e) =>
        {
            e.Handled = true;
            Dismiss(fast: true);
        };

        var text = new StackPanel { Margin = new Thickness(12, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 13, TextWrapping = TextWrapping.Wrap, MaxHeight = 38 });
        text.Children.Add(new TextBlock
        {
            Text = detail,
            Foreground = (Brush)res["SubTextBrush"],
            FontSize = 11.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = detailed ? TextWrapping.Wrap : TextWrapping.NoWrap,
            Margin = new Thickness(0, 2, 0, 0),
            ToolTip = detail,
        });
        text.Children.Add(new TextBlock
        {
            Text = $"NetMonitor \u00B7 {DateTime.Now:t}",
            Foreground = (Brush)res["SubTextBrush"],
            FontSize = 10.5,
            Margin = new Thickness(0, 4, 0, 0),
        });
        if (actions.Count > 0)
        {
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
            foreach (var action in actions)
            {
                var button = new Button { Content = action.Label, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(14, 5, 14, 5) };
                if (action.Primary)
                {
                    button.Background = (Brush)res["AccentBrush"];
                    button.Foreground = Brushes.White;
                }
                button.Click += (_, e) =>
                {
                    e.Handled = true;
                    action.Run();
                    Dismiss(fast: true);
                };
                buttons.Children.Add(button);
            }
            text.Children.Add(buttons);
        }

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var image = new Image { Source = icon, Width = 32, Height = 32, VerticalAlignment = VerticalAlignment.Center };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        grid.Children.Add(image);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        Grid.SetColumn(close, 2);
        grid.Children.Add(close);

        _card = new Border
        {
            Background = (Brush)res["ToastBrush"],
            BorderBrush = (Brush)res["AccentBrush"],
            BorderThickness = new Thickness(3, 0, 0, 0),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14, 12, 8, 12),
            Child = grid,
            Cursor = Cursors.Hand,
            RenderTransform = _slide,
            Effect = new DropShadowEffect { BlurRadius = 14, ShadowDepth = 2, Opacity = 0.45, Color = Colors.Black },
        };
        _card.MouseLeftButtonUp += (_, _) =>
        {
            onClick();
            Dismiss(fast: true);
        };
        Child = _card;

        _hold.Tick += (_, _) =>
        {
            _hold.Stop();
            FadeOut();
        };
        MouseEnter += (_, _) => Pause();
        MouseLeave += (_, _) => Resume();
    }

    public void Appear()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        _card.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(250)));
        _slide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(80, 0, TimeSpan.FromMilliseconds(320)) { EasingFunction = ease });
        StartHold(_holdTime);
    }

    public void Dismiss(bool fast)
    {
        if (IsLeaving)
            return;
        _hold.Stop();
        if (!fast)
        {
            FadeOut();
            return;
        }
        IsLeaving = true;
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(180));
        fade.Completed += (_, _) => Collapse();
        _card.BeginAnimation(OpacityProperty, fade);
    }

    private void StartHold(TimeSpan time)
    {
        _hold.Interval = time;
        _hold.Start();
    }

    private void Pause()
    {
        if (IsLeaving)
            return;
        _hold.Stop();
        if (_fading)
        {
            _fading = false;
            _card.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(150)));
        }
    }

    private void Resume()
    {
        if (!IsLeaving && !_fading)
            StartHold(HoldAfterHover);
    }

    private void FadeOut()
    {
        _fading = true;
        var fade = new DoubleAnimation(0, FadeTime) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn } };
        fade.Completed += (_, _) =>
        {
            if (_fading)
            {
                IsLeaving = true;
                Collapse();
            }
        };
        _card.BeginAnimation(OpacityProperty, fade);
    }

    private void Collapse()
    {
        var shrink = new DoubleAnimation(0, TimeSpan.FromMilliseconds(200)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
        shrink.Completed += (_, _) => Removed?.Invoke();
        _collapse.BeginAnimation(ScaleTransform.ScaleYProperty, shrink);
    }
}
