using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NetMonitor.App.Infrastructure;

namespace NetMonitor.App;

/// <summary>Shows the result of a manual update check.</summary>
public sealed class UpdateDialog : Window
{
    private static UpdateDialog? s_open;
    private readonly TextBlock _title = new() { FontSize = 18, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _detail = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextBox _notes = new()
    {
        IsReadOnly = true,
        TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        MaxHeight = 240,
        Margin = new Thickness(0, 14, 0, 0),
        Padding = new Thickness(10),
        Visibility = Visibility.Collapsed,
    };
    private readonly Button _view = new() { Content = "View update", MinWidth = 100, Foreground = Brushes.White, Visibility = Visibility.Collapsed };
    private readonly Button _retry = new() { Content = "Try again", MinWidth = 90, Margin = new Thickness(8, 0, 0, 0), Visibility = Visibility.Collapsed };
    private UpdateResult? _result;
    private bool _closed;

    private UpdateDialog()
    {
        Title = "Check for updates";
        Width = 480;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.ToolWindow;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 13;
        SetResourceReference(BackgroundProperty, "ToastBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        _detail.SetResourceReference(TextBlock.ForegroundProperty, "SubTextBrush");
        _notes.SetResourceReference(BackgroundProperty, "InputBrush");
        _notes.SetResourceReference(BorderBrushProperty, "InputBorderBrush");
        _view.SetResourceReference(BackgroundProperty, "AccentBrush");

        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(_title);
        panel.Children.Add(_detail);
        panel.Children.Add(_notes);

        _view.Click += (_, _) =>
        {
            UpdateChecker.OpenRelease(_result?.Url);
            Close();
        };
        _retry.Click += async (_, _) => await RunAsync();
        var close = new Button { Content = "Close", MinWidth = 84, Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        close.Click += (_, _) => Close();
        var settings = new Button { Content = "Update settings", HorizontalAlignment = HorizontalAlignment.Left };
        settings.Click += (_, _) =>
        {
            var owner = Owner;
            Close();
            SettingsWindow.Show(owner, "Updates");
        };

        var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        right.Children.Add(_view);
        right.Children.Add(_retry);
        right.Children.Add(close);
        var buttons = new DockPanel { Margin = new Thickness(0, 18, 0, 0), LastChildFill = false };
        DockPanel.SetDock(settings, Dock.Left);
        DockPanel.SetDock(right, Dock.Right);
        buttons.Children.Add(settings);
        buttons.Children.Add(right);
        panel.Children.Add(buttons);
        Content = panel;
        Closed += (_, _) =>
        {
            _closed = true;
            s_open = null;
        };
    }

    public static void ShowCheck(Window? owner)
    {
        if (s_open is not null)
        {
            s_open.Activate();
            return;
        }
        var dialog = new UpdateDialog();
        if (owner is { IsVisible: true })
        {
            dialog.Owner = owner;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        s_open = dialog;
        dialog.Show();
        _ = dialog.RunAsync();
    }

    private async Task RunAsync()
    {
        _title.Text = "Checking for updates…";
        _detail.Text = $"Current version: {UpdateChecker.CurrentVersionText}";
        _retry.Visibility = Visibility.Collapsed;
        _view.Visibility = Visibility.Collapsed;
        _notes.Visibility = Visibility.Collapsed;
        var result = await UpdateChecker.CheckAsync();
        if (_closed)
            return;
        _result = result;
        UpdateChecker.MarkSeen(result);
        switch (result.Status)
        {
            case UpdateStatus.Available:
                _title.Text = result.Message;
                _detail.Text = $"You are using version {UpdateChecker.CurrentVersionText}. Open the release on GitHub to download the update.";
                _view.Visibility = Visibility.Visible;
                if (!string.IsNullOrWhiteSpace(result.Notes))
                {
                    _notes.Text = result.Notes.Trim();
                    _notes.Visibility = Visibility.Visible;
                }
                break;
            case UpdateStatus.Failed:
                _title.Text = "Could not check for updates";
                _detail.Text = result.Message;
                _retry.Visibility = Visibility.Visible;
                break;
            default:
                _title.Text = result.Status == UpdateStatus.UpToDate ? "You're up to date" : "No updates found";
                _detail.Text = result.Message;
                break;
        }
    }
}
