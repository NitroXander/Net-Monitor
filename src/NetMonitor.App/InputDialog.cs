using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace NetMonitor.App;

/// <summary>Asks for one line of text in a small themed dialog.</summary>
public sealed class InputDialog : Window
{
    private readonly TextBox _box;

    private InputDialog(string title, string prompt, string initial)
    {
        Title = title;
        Width = 380;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.ToolWindow;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = new System.Windows.Media.FontFamily("Segoe UI");
        FontSize = 13;
        SetResourceReference(BackgroundProperty, "ToastBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");

        _box = new TextBox { Text = initial, Margin = new Thickness(0, 8, 0, 0) };
        _box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
                Accept();
        };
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
        panel.Children.Add(buttons);
        Content = panel;
        Loaded += (_, _) =>
        {
            _box.Focus();
            _box.SelectAll();
        };
    }

    private void Accept()
    {
        if (_box.Text.Trim().Length > 0)
            DialogResult = true;
    }

    public static string? Ask(Window? owner, string title, string prompt, string initial = "")
    {
        var dialog = new InputDialog(title, prompt, initial) { Owner = owner };
        return dialog.ShowDialog() == true ? dialog._box.Text.Trim() : null;
    }
}
