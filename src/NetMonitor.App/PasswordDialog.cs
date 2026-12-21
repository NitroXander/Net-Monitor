using System.Windows;
using System.Windows.Controls;
using NetMonitor.App.Infrastructure;

namespace NetMonitor.App;

/// <summary>Asks for the settings password, or for a new one (typed twice).</summary>
public sealed class PasswordDialog : Window
{
    private readonly PasswordBox _box = new() { Margin = new Thickness(0, 8, 0, 0) };
    private readonly PasswordBox? _confirm;
    private readonly TextBlock _error = new() { Foreground = System.Windows.Media.Brushes.IndianRed, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 8, 0, 0) };

    private PasswordDialog(string title, string prompt, bool isNew)
    {
        Title = title;
        Width = 380;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.ToolWindow;
        ShowInTaskbar = false;
        FontFamily = new System.Windows.Media.FontFamily("Segoe UI");
        FontSize = 13;
        SetResourceReference(BackgroundProperty, "ToastBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        SourceInitialized += (_, _) => ThemeManager.ApplyTitleBar(this);

        var ok = new Button { Content = "OK", MinWidth = 84, IsDefault = true };
        ok.SetResourceReference(BackgroundProperty, "AccentBrush");
        ok.Foreground = System.Windows.Media.Brushes.White;
        ok.Click += (_, _) => Accept();
        var cancel = new Button { Content = "Cancel", MinWidth = 84, Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);

        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(_box);
        if (isNew)
        {
            _confirm = new PasswordBox { Margin = new Thickness(0, 8, 0, 0) };
            panel.Children.Add(new TextBlock { Text = "Type it again", Margin = new Thickness(0, 10, 0, 0) });
            panel.Children.Add(_confirm);
        }
        panel.Children.Add(_error);
        panel.Children.Add(buttons);
        Content = panel;
        Loaded += (_, _) => _box.Focus();
    }

    private void Accept()
    {
        var error = _box.Password.Length == 0 ? "Enter a password."
            : _confirm is null ? null
            : _box.Password.Length < 4 ? "Use at least 4 characters."
            : _box.Password != _confirm.Password ? "The two passwords don't match."
            : null;
        if (error is not null)
        {
            _error.Text = error;
            _error.Visibility = Visibility.Visible;
            return;
        }
        DialogResult = true;
    }

    public static string? Ask(Window? owner, string prompt) => Show(owner, "Password required", prompt, isNew: false);

    public static string? AskNew(Window? owner, string prompt) => Show(owner, "Set password", prompt, isNew: true);

    private static string? Show(Window? owner, string title, string prompt, bool isNew)
    {
        var dialog = new PasswordDialog(title, prompt, isNew);
        if (owner is { IsVisible: true })
        {
            dialog.Owner = owner;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            dialog.Topmost = true;
        }
        return dialog.ShowDialog() == true ? dialog._box.Password : null;
    }
}
