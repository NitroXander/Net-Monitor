using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Calendar = System.Windows.Controls.Calendar;

namespace NetMonitor.App;

/// <summary>Two local dates, each with an optional time. An empty time means the start or end of that whole day.</summary>
public sealed class DateRangeDialog : Window
{
    public sealed record Selection(DateTime StartDate, TimeSpan? StartTime, DateTime EndDate, TimeSpan? EndTime)
    {
        public DateTime Start => StartDate.Date + (StartTime ?? TimeSpan.Zero);

        /// <summary>Exclusive end. A given end time includes that whole minute.</summary>
        public DateTime End => EndTime is { } time ? EndDate.Date + time + TimeSpan.FromMinutes(1) : EndDate.Date.AddDays(1);
    }

    private readonly TextBox _startDate, _endDate, _startTime, _endTime;
    private readonly TextBlock _error = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
    private Selection? _result;

    private DateRangeDialog(Selection initial)
    {
        Title = "Custom date range";
        Width = 500;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.ToolWindow;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 13;
        SetResourceReference(BackgroundProperty, "ToastBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        _error.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");

        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = "Custom date range", FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
        var note = new TextBlock
        {
            Text = "Choose the first and last day. Leave a time empty to start at the beginning of the first day or to include the whole last day. Times are local (24-hour).",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 16),
        };
        note.SetResourceReference(TextBlock.ForegroundProperty, "SubTextBrush");
        panel.Children.Add(note);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
        for (var i = 0; i < 3; i++)
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        void Add(UIElement element, int row, int column)
        {
            Grid.SetRow(element, row);
            Grid.SetColumn(element, column);
            grid.Children.Add(element);
        }

        Add(new TextBlock { Text = "Date (yyyy-MM-dd)", Margin = new Thickness(0, 0, 0, 6) }, 0, 1);
        Add(new TextBlock { Text = "Time (optional)", Margin = new Thickness(0, 0, 0, 6) }, 0, 3);

        _startDate = Input(initial.StartDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "Start date");
        _endDate = Input(initial.EndDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "End date");
        _startTime = Input(initial.StartTime is { } st ? st.ToString(@"hh\:mm") : "", "Start time (optional)");
        _endTime = Input(initial.EndTime is { } et ? et.ToString(@"hh\:mm") : "", "End time (optional)");

        Add(new TextBlock { Text = "From", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 12) }, 1, 0);
        Add(DateField(_startDate), 1, 1);
        Add(TimeField(_startTime, "00:00"), 1, 3);
        Add(new TextBlock { Text = "To", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 12) }, 2, 0);
        Add(DateField(_endDate), 2, 1);
        Add(TimeField(_endTime, "23:59"), 2, 3);
        panel.Children.Add(grid);

        var hint = new TextBlock
        {
            Text = "An end time includes that whole minute. Traffic history is recorded per minute.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "SubTextBrush");
        panel.Children.Add(hint);
        panel.Children.Add(_error);

        var apply = new Button { Content = "Apply", MinWidth = 84, IsDefault = true, Foreground = Brushes.White };
        apply.SetResourceReference(BackgroundProperty, "AccentBrush");
        apply.Click += (_, _) => Accept();
        var cancel = new Button { Content = "Cancel", MinWidth = 84, Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        buttons.Children.Add(apply);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        Content = panel;
    }

    private TextBox Input(string text, string name)
    {
        var box = new TextBox { Text = text, Style = (Style)FindResource("VisibleInput") };
        AutomationProperties.SetName(box, name);
        return box;
    }

    private Grid DateField(TextBox box)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(box);

        var calendar = new Calendar { SelectionMode = CalendarSelectionMode.SingleDate, DisplayDateEnd = DateTime.Today };
        var popup = new Popup { StaysOpen = false, Placement = PlacementMode.Bottom, AllowsTransparency = true, Child = calendar };
        var button = new Button
        {
            Content = "\uE787",
            FontFamily = (FontFamily)FindResource("IconFont"),
            Padding = new Thickness(10, 0, 10, 0),
            Height = 36,
            Margin = new Thickness(6, 0, 0, 0),
            ToolTip = "Choose a date",
        };
        AutomationProperties.SetName(button, "Choose " + AutomationProperties.GetName(box).ToLowerInvariant());
        popup.PlacementTarget = box;
        button.Click += (_, _) =>
        {
            var date = TryDate(box.Text, out var parsed) ? parsed : DateTime.Today;
            calendar.SelectedDate = date;
            calendar.DisplayDate = date;
            calendar.DisplayMode = CalendarMode.Month;
            popup.IsOpen = true;
        };
        calendar.SelectedDatesChanged += (_, _) =>
        {
            if (popup.IsOpen && calendar.SelectedDate is { } selected)
            {
                box.Text = selected.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                popup.IsOpen = false;
            }
        };
        Closed += (_, _) => popup.IsOpen = false;
        Grid.SetColumn(button, 1);
        grid.Children.Add(button);
        return grid;
    }

    private static Grid TimeField(TextBox box, string placeholder)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 12), ToolTip = "Optional. For example 09:30 or 18:45." };
        grid.Children.Add(box);
        var hint = new TextBlock
        {
            Text = placeholder,
            Margin = new Thickness(12, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Opacity = 0.7,
            Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed,
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "SubTextBrush");
        box.TextChanged += (_, _) => hint.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        grid.Children.Add(hint);
        return grid;
    }

    private static bool TryDate(string text, out DateTime date)
    {
        text = text.Trim();
        if (DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
            return true;
        if (DateTime.TryParseExact(text, CultureInfo.CurrentCulture.DateTimeFormat.ShortDatePattern, CultureInfo.CurrentCulture, DateTimeStyles.None, out date))
        {
            date = date.Date;
            return true;
        }
        return false;
    }

    private static bool TryTime(string text, out TimeSpan? time)
    {
        time = null;
        text = text.Trim();
        if (text.Length == 0)
            return true;
        string[] formats = ["H:mm", "HH:mm", "h:mm tt", "hh:mm tt", "h:mmtt", "hh:mmtt"];
        if (!DateTime.TryParseExact(text, formats, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var parsed))
            return false;
        time = parsed.TimeOfDay;
        return true;
    }

    private void Accept()
    {
        if (!TryDate(_startDate.Text, out var startDate) || !TryDate(_endDate.Text, out var endDate))
        {
            Error("Enter both dates as yyyy-MM-dd, or choose them from the calendar.");
            return;
        }
        if (!TryTime(_startTime.Text, out var startTime) || !TryTime(_endTime.Text, out var endTime))
        {
            Error("Enter times as HH:mm, for example 09:30, or leave them empty.");
            return;
        }
        if (startDate < new DateTime(2000, 1, 1) || endDate > DateTime.Today)
        {
            Error("Choose dates between 2000-01-01 and today.");
            return;
        }
        var selection = new Selection(startDate, startTime, endDate, endTime);
        if (TimeZoneInfo.Local.IsInvalidTime(selection.Start))
        {
            Error("The start time doesn't exist on that day because the clocks changed. Choose another time.");
            return;
        }
        if (selection.End <= selection.Start)
        {
            Error("The end must be the same as or later than the start.");
            return;
        }
        if (selection.Start > DateTime.Now)
        {
            Error("The start is in the future. Choose an earlier date or time.");
            return;
        }
        _result = selection;
        DialogResult = true;
    }

    private void Error(string message)
    {
        _error.Text = message;
        _error.Visibility = Visibility.Visible;
    }

    public static Selection? Ask(Window? owner, Selection initial)
    {
        var dialog = new DateRangeDialog(initial);
        if (owner is not null)
            dialog.Owner = owner;
        else
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return dialog.ShowDialog() == true ? dialog._result : null;
    }
}
