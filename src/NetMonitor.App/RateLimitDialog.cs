using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using NetMonitor.Core;

namespace NetMonitor.App;

/// <summary>Asks for an app's maximum download or upload speed.</summary>
public sealed class RateLimitDialog : Window
{
    private readonly TextBox _value;
    private readonly ComboBox _unit;
    private readonly CheckBox _both;
    private readonly TextBlock _error;
    private readonly TextBlock _preview;
    private long _bits;

    private RateLimitDialog(string app, bool incoming, long current)
    {
        Title = "Rate limit";
        Width = 420;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.ToolWindow;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 13;
        SetResourceReference(BackgroundProperty, "ToastBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");

        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock
        {
            Text = incoming ? "Limit download speed" : "Limit upload speed",
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
        });
        panel.Children.Add(new TextBlock { Text = app, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = app, Margin = new Thickness(0, 4, 0, 16) });

        _value = new TextBox { Style = (Style)FindResource("VisibleInput") };
        AutomationProperties.SetName(_value, "Maximum speed");
        _unit = new ComboBox { Style = (Style)FindResource("VisibleCombo"), Width = 100, Margin = new Thickness(8, 0, 0, 0) };
        AutomationProperties.SetName(_unit, "Speed unit");
        foreach (var (name, _) in RateFormat.Units)
            _unit.Items.Add(name);

        var selected = 2; // mbps
        if (current > 0)
        {
            selected = 0;
            for (var i = RateFormat.Units.Length - 1; i >= 0; i--)
            {
                if (current >= RateFormat.Units[i].Factor)
                {
                    selected = i;
                    break;
                }
            }
            _value.Text = ((decimal)current / RateFormat.Units[selected].Factor).ToString("0.#########", CultureInfo.CurrentCulture);
        }
        _unit.SelectedIndex = selected;

        var row = new DockPanel();
        DockPanel.SetDock(_unit, Dock.Right);
        row.Children.Add(_unit);
        row.Children.Add(_value);
        panel.Children.Add(row);

        _preview = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), FontSize = 12 };
        _preview.SetResourceReference(TextBlock.ForegroundProperty, "SubTextBrush");
        panel.Children.Add(_preview);

        _both = new CheckBox { Content = "Use the same limit for download and upload", Margin = new Thickness(0, 12, 0, 0) };
        panel.Children.Add(_both);

        var note = new TextBlock
        {
            Text = "The limit applies to all connections of this app and stays in place after a restart.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Margin = new Thickness(0, 4, 0, 0),
        };
        note.SetResourceReference(TextBlock.ForegroundProperty, "SubTextBrush");
        panel.Children.Add(note);

        _error = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
        _error.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
        panel.Children.Add(_error);

        var apply = new Button { Content = "Apply", MinWidth = 84, IsDefault = true, Foreground = Brushes.White };
        apply.SetResourceReference(BackgroundProperty, "AccentBrush");
        apply.Click += (_, _) =>
        {
            if (TryRead(out _bits))
            {
                DialogResult = true;
                return;
            }
            _error.Text = "Enter a positive speed between 1 bps and 1000 gbps.";
            _error.Visibility = Visibility.Visible;
            _value.Focus();
        };
        var cancel = new Button { Content = "Cancel", MinWidth = 84, Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        buttons.Children.Add(apply);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        Content = panel;

        _value.TextChanged += (_, _) => Preview();
        _unit.SelectionChanged += (_, _) => Preview();
        Preview();
        Loaded += (_, _) =>
        {
            _value.Focus();
            _value.SelectAll();
        };
    }

    private bool TryRead(out long bits)
    {
        bits = 0;
        return _unit.SelectedIndex >= 0 && RateFormat.TryParse(_value.Text, RateFormat.Units[_unit.SelectedIndex].Factor, out bits);
    }

    private void Preview()
    {
        _error.Visibility = Visibility.Collapsed;
        _preview.Text = TryRead(out var bits)
            ? $"Maximum {RateFormat.Format(bits)} ({ByteFormat.Rate(bits / 8.0)})"
            : "Enter a positive number and choose a unit.";
    }

    public static (long Bits, bool Both)? Ask(Window? owner, string app, bool incoming, long current)
    {
        var dialog = new RateLimitDialog(app, incoming, current);
        if (owner is not null)
            dialog.Owner = owner;
        else
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return dialog.ShowDialog() == true ? (dialog._bits, dialog._both.IsChecked == true) : null;
    }
}
