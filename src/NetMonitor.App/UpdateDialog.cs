using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NetMonitor.App.Infrastructure;

namespace NetMonitor.App;

/// <summary>Shows available updates and downloads them within the app.</summary>
public sealed class UpdateDialog : Window
{
    private static UpdateDialog? s_open;
    private readonly TextBlock _title = new() { FontSize = 18, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _detail = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextBlock _notesTitle = new() { Text = "What's new", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 14, 0, 0), Visibility = Visibility.Collapsed };
    private readonly TextBox _notes = new()
    {
        IsReadOnly = true,
        TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        MaxHeight = 240,
        Margin = new Thickness(0, 6, 0, 0),
        Padding = new Thickness(10),
        Visibility = Visibility.Collapsed,
    };
    private readonly ProgressBar _progress = new() { Height = 6, Minimum = 0, Maximum = 100, Margin = new Thickness(0, 14, 0, 0), Visibility = Visibility.Collapsed };
    private readonly Button _primary = new() { MinWidth = 110, Foreground = Brushes.White, Visibility = Visibility.Collapsed };
    private readonly Button _skip = new() { Content = "Skip this version", MinWidth = 90, Margin = new Thickness(8, 0, 0, 0), Visibility = Visibility.Collapsed };
    private readonly Button _retry = new() { Content = "Try again", MinWidth = 90, Margin = new Thickness(8, 0, 0, 0), Visibility = Visibility.Collapsed };
    private readonly Button _close = new() { Content = "Later", MinWidth = 84, Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
    private UpdateResult? _result;
    private bool _checking;
    private bool _closed;

    private UpdateDialog()
    {
        Title = "NetMonitor updates";
        Width = 580;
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
        _primary.SetResourceReference(BackgroundProperty, "AccentBrush");

        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(_title);
        panel.Children.Add(_detail);
        panel.Children.Add(_notesTitle);
        panel.Children.Add(_notes);
        panel.Children.Add(_progress);

        _primary.Click += async (_, _) =>
        {
            if (_result is not { Status: UpdateStatus.Available } result)
                return;
            if (UpdateInstaller.Pending?.Version == result.Version)
            {
                Close();
                ((App)Application.Current).RestartForUpdate();
            }
            else if (UpdateInstaller.IsDownloading)
                UpdateInstaller.CancelDownload();
            else
                await UpdateInstaller.DownloadAsync(result);
        };
        _skip.Click += (_, _) =>
        {
            if (_result is { } result)
                UpdateInstaller.Skip(result);
            if (UpdateInstaller.Error is null)
                Close();
        };
        _retry.Click += async (_, _) => await RunAsync();
        _close.Click += (_, _) => Close();
        var settings = new Button { Content = "Update settings", HorizontalAlignment = HorizontalAlignment.Left };
        settings.Click += (_, _) =>
        {
            var owner = Owner;
            Close();
            SettingsWindow.Show(owner, "Updates");
        };

        var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        right.Children.Add(_primary);
        right.Children.Add(_skip);
        right.Children.Add(_retry);
        right.Children.Add(_close);
        var buttons = new DockPanel { Margin = new Thickness(0, 18, 0, 0), LastChildFill = false };
        DockPanel.SetDock(settings, Dock.Left);
        DockPanel.SetDock(right, Dock.Right);
        buttons.Children.Add(settings);
        buttons.Children.Add(right);
        panel.Children.Add(buttons);
        Content = panel;
        UpdateChecker.Changed += Render;
        Closed += (_, _) =>
        {
            _closed = true;
            UpdateChecker.Changed -= Render;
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
        var dialog = Open(owner);
        _ = dialog.RunAsync();
    }

    public static void ShowUpdate(Window? owner, UpdateResult update, bool download = false)
    {
        var dialog = s_open ?? Open(owner);
        dialog.Activate();
        dialog._checking = false;
        dialog._result = update;
        UpdateChecker.MarkSeen(update);
        dialog.Render();
        if (download && UpdateInstaller.Pending?.Version != update.Version)
            _ = UpdateInstaller.DownloadAsync(update);
    }

    public static UpdateResult? PendingResult()
    {
        if (UpdateInstaller.Pending is not { } pending)
            return null;
        return new UpdateResult(UpdateStatus.Available, $"NetMonitor {pending.Version} is ready to install.", pending.Version,
            $"{UpdateChecker.ReleasesUrl}/tag/{Uri.EscapeDataString(pending.Tag)}", pending.Notes);
    }

    private static UpdateDialog Open(Window? owner)
    {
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
        return dialog;
    }

    private async Task RunAsync()
    {
        _checking = true;
        _title.Text = "Checking for updates…";
        _detail.Text = $"Current version: {UpdateChecker.CurrentVersionText}";
        _retry.Visibility = Visibility.Collapsed;
        _primary.Visibility = Visibility.Collapsed;
        _skip.Visibility = Visibility.Collapsed;
        _notes.Visibility = Visibility.Collapsed;
        _notesTitle.Visibility = Visibility.Collapsed;
        _progress.Visibility = Visibility.Collapsed;
        var result = await UpdateChecker.CheckAsync();
        if (_closed || !_checking)
            return;
        _checking = false;
        // Keep offering an already downloaded update if checking fails or GitHub has nothing newer.
        if (PendingResult() is { } pending &&
            (result.Status != UpdateStatus.Available ||
             NetMonitor.Core.UpdatePackage.ParseVersion(result.Version) <= NetMonitor.Core.UpdatePackage.ParseVersion(pending.Version)))
            result = pending;
        _result = result;
        UpdateChecker.MarkSeen(result);
        Render();
    }

    private void Render()
    {
        if (_closed || _checking || _result is not { } result)
            return;
        _primary.Visibility = Visibility.Collapsed;
        _skip.Visibility = Visibility.Collapsed;
        _retry.Visibility = Visibility.Collapsed;
        _progress.Visibility = Visibility.Collapsed;
        _notes.Visibility = Visibility.Collapsed;
        _notesTitle.Visibility = Visibility.Collapsed;
        _close.Content = "Close";

        switch (result.Status)
        {
            case UpdateStatus.Available:
                _title.Text = $"NetMonitor {result.Version} is available";
                _close.Content = "Later";
                _skip.Visibility = Visibility.Visible;
                _primary.Visibility = Visibility.Visible;
                var notes = string.IsNullOrWhiteSpace(result.Notes) ? "No release notes were provided." : result.Notes.Trim();
                _notes.Text = UpdateChecker.PlainNotes(notes);
                _notes.Visibility = Visibility.Visible;
                _notesTitle.Visibility = Visibility.Visible;

                if (UpdateInstaller.Pending?.Version == result.Version)
                {
                    _title.Text = $"NetMonitor {result.Version} is ready";
                    _detail.Text = "The update has been downloaded. NetMonitor will update the next time it starts, or you can restart it now.";
                    _primary.Content = "Restart now";
                }
                else if (UpdateInstaller.IsDownloading)
                {
                    _detail.Text = $"Downloading update… {UpdateInstaller.Progress:0}%";
                    _progress.Value = UpdateInstaller.Progress;
                    _progress.Visibility = Visibility.Visible;
                    _primary.Content = "Cancel download";
                }
                else
                {
                    _detail.Text = $"You are using version {UpdateChecker.CurrentVersionText}. Download the update here; it will be applied when NetMonitor restarts.";
                    if (UpdateChecker.IsSkipped(result.Version))
                        _detail.Text += " You chose to skip this version.";
                    _primary.Content = "Download update";
                }

                if (UpdateInstaller.UnsupportedReason() is { } reason)
                {
                    _detail.Text = $"You are using version {UpdateChecker.CurrentVersionText}. {reason}";
                    _primary.Visibility = Visibility.Collapsed;
                }
                if (UpdateInstaller.Error is { } error)
                    _detail.Text += "\n\n" + error;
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
