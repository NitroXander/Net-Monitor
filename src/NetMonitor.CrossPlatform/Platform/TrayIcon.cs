using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NetMonitor.Core;
using AC = Avalonia.Controls;

namespace NetMonitor.App.Infrastructure;

public sealed class TrayIcon : IDisposable
{
    private readonly AC.TrayIcon _icon;
    private readonly AC.NativeMenuItem _firewall = Check("Firewall on");
    private readonly AC.NativeMenuItem _blockAll = Check("Block all traffic");
    private readonly AC.NativeMenuItem _profiles = new("Firewall profile");
    private readonly AC.NativeMenuItem _snooze = Check("Snooze alerts for 1 hour");
    private readonly AC.NativeMenuItem _meter = Check("Show speed on desktop");
    private readonly AC.NativeMenu _profileMenu = new();
    private FirewallState? _state;

    private static AC.NativeMenuItem Check(string text) => new(text) { ToggleType = AC.NativeMenuItemToggleType.CheckBox };

    private static AC.NativeMenuItem Item(string text, Action action)
    {
        var item = new AC.NativeMenuItem(text);
        item.Click += (_, _) => action();
        return item;
    }

    public TrayIcon(Action open, Action exit)
    {
        var menu = new AC.NativeMenu();
        menu.Items.Add(Item("Open NetMonitor", open));
        menu.Items.Add(Item("Show Mini Viewer", App.ShowMiniViewer));
        menu.Items.Add(_meter);
        menu.Items.Add(new AC.NativeMenuItemSeparator());
        menu.Items.Add(_firewall);
        menu.Items.Add(_blockAll);
        menu.Items.Add(_profiles);
        menu.Items.Add(_snooze);
        menu.Items.Add(new AC.NativeMenuItemSeparator());
        menu.Items.Add(Item("Exit", exit));
        _profiles.Menu = _profileMenu;

        _firewall.Click += (_, _) => _ = ChangeAsync(new FirewallChange { Enabled = !(_state?.Enabled ?? true) });
        _blockAll.Click += (_, _) => _ = ChangeAsync(new FirewallChange { BlockAll = !(_state?.BlockAll ?? false) });
        _snooze.Click += (_, _) => AlertState.SnoozedUntil = AlertState.Snoozed ? default : DateTime.Now.AddHours(1);
        _meter.Click += (_, _) => TaskbarMeter.Enabled = !TaskbarMeter.IsShown;
        menu.Opening += (_, _) => RefreshMenu();
        menu.NeedsUpdate += (_, _) => RefreshMenu();

        _icon = new AC.TrayIcon { ToolTipText = "NetMonitor", Menu = menu, IsVisible = true };
        using (var stream = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/NetMonitor.ico"))!.Stream)
            _icon.Icon = new AC.WindowIcon(stream);
        _icon.Clicked += (_, _) => open();
        if (Avalonia.Application.Current is { } app)
            AC.TrayIcon.SetIcons(app, new AC.TrayIcons { _icon });
        _ = RefreshStateAsync();
    }

    private void RefreshMenu()
    {
        _meter.IsChecked = TaskbarMeter.IsShown;
        _snooze.IsChecked = AlertState.Snoozed;
        _snooze.Header = AlertState.Snoozed ? $"Alerts snoozed until {AlertState.SnoozedUntil:t}" : "Snooze alerts for 1 hour";
        ShowState();
        _ = RefreshStateAsync();
    }

    private async Task RefreshStateAsync()
    {
        var response = await App.Service.SendAsync(new Request { Op = Ops.Firewall });
        _state = response.Firewall;
        ShowState();
    }

    private void ShowState()
    {
        var connected = _state is { Busy: false };
        _firewall.IsEnabled = _blockAll.IsEnabled = _profiles.IsEnabled = connected;
        _firewall.IsChecked = _state?.Enabled ?? false;
        _blockAll.IsChecked = _state?.BlockAll ?? false;
        _profileMenu.Items.Clear();
        foreach (var profile in _state?.Profiles ?? [])
        {
            var item = Check(profile);
            item.IsChecked = profile == _state!.ActiveProfile;
            item.Click += (_, _) => _ = ChangeAsync(new FirewallChange { SwitchProfile = profile });
            _profileMenu.Items.Add(item);
        }
        _profiles.Header = _state is null ? "Firewall profile" : $"Firewall profile: {_state.ActiveProfile}";
    }

    private async Task ChangeAsync(FirewallChange change)
    {
        var response = await App.Service.SendAsync(new Request { Op = Ops.SetFirewall, Firewall = change });
        if (response.Firewall is { } state)
            _state = state;
        if (!response.Ok && !string.IsNullOrEmpty(response.Error))
            App.Toasts.Show("NetMonitor", response.Error, null);
        ShowState();
    }

    public void SetRates(long bytesIn, long bytesOut)
    {
        var text = $"NetMonitor\n\u2193 {ByteFormat.Rate(bytesIn)}  \u2191 {ByteFormat.Rate(bytesOut)}";
        _icon.ToolTipText = text.Length > 127 ? text[..127] : text;
    }

    public void ClearRates() => _icon.ToolTipText = "NetMonitor";

    public void Dispose()
    {
        _icon.IsVisible = false;
        _icon.Dispose();
    }
}

public static class AppIcon
{
    private static readonly Uri Source = new("pack://application:,,,/Assets/NetMonitor.ico");
    private static ImageSource? s_image;

    public static ImageSource Image
    {
        get
        {
            if (s_image is null)
            {
                var frame = BitmapFrame.Create(Source, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                frame.Freeze();
                s_image = frame;
            }
            return s_image;
        }
    }
}
