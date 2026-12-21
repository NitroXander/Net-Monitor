using System.Windows;
using System.Windows.Interop;
using NetMonitor.Core;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace NetMonitor.App.Infrastructure;

public sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ToolStripMenuItem _firewall = new("Firewall on") { CheckOnClick = false };
    private readonly Forms.ToolStripMenuItem _blockAll = new("Block all traffic");
    private readonly Forms.ToolStripMenuItem _profiles = new("Firewall profile");
    private readonly Forms.ToolStripMenuItem _snooze = new("Snooze alerts for 1 hour");
    private FirewallState? _state;

    public TrayIcon(Action open, Action exit)
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open NetMonitor", null, (_, _) => open());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_firewall);
        menu.Items.Add(_blockAll);
        menu.Items.Add(_profiles);
        menu.Items.Add(_snooze);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => exit());

        _firewall.Click += (_, _) => _ = ChangeAsync(new FirewallChange { Enabled = !(_state?.Enabled ?? true) });
        _blockAll.Click += (_, _) => _ = ChangeAsync(new FirewallChange { BlockAll = !(_state?.BlockAll ?? false) });
        _snooze.Click += (_, _) => AlertState.SnoozedUntil = AlertState.Snoozed ? default : DateTime.Now.AddHours(1);
        menu.Opening += (_, _) =>
        {
            _snooze.Checked = AlertState.Snoozed;
            _snooze.Text = AlertState.Snoozed ? $"Alerts snoozed until {AlertState.SnoozedUntil:t}" : "Snooze alerts for 1 hour";
            ShowState();
            _ = RefreshStateAsync();
        };

        _icon = new Forms.NotifyIcon
        {
            Icon = AppIcon.Win32Icon,
            Text = "NetMonitor",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
                open();
        };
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
        _firewall.Enabled = _blockAll.Enabled = _profiles.Enabled = connected;
        _firewall.Checked = _state?.Enabled ?? false;
        _blockAll.Checked = _state?.BlockAll ?? false;
        _profiles.DropDownItems.Clear();
        foreach (var profile in _state?.Profiles ?? [])
        {
            var item = new Forms.ToolStripMenuItem(profile) { Checked = profile == _state!.ActiveProfile };
            item.Click += (_, _) => _ = ChangeAsync(new FirewallChange { SwitchProfile = profile });
            _profiles.DropDownItems.Add(item);
        }
        _profiles.Text = _state is null ? "Firewall profile" : $"Firewall profile: {_state.ActiveProfile}";
    }

    private async Task ChangeAsync(FirewallChange change)
    {
        var response = await App.Service.SendAsync(new Request { Op = Ops.SetFirewall, Firewall = change });
        if (response.Firewall is { } state)
            _state = state;
        if (!response.Ok && !string.IsNullOrEmpty(response.Error))
            _icon.ShowBalloonTip(5000, "NetMonitor", response.Error, Forms.ToolTipIcon.Warning);
        ShowState();
    }

    /// <summary>Shows current download/upload rates in the tray tooltip (limited to 127 characters by Windows).</summary>
    public void SetRates(long bytesIn, long bytesOut)
    {
        var text = $"NetMonitor\n\u2193 {ByteFormat.Rate(bytesIn)}  \u2191 {ByteFormat.Rate(bytesOut)}";
        _icon.Text = text.Length > 127 ? text[..127] : text;
    }

    public void ClearRates() => _icon.Text = "NetMonitor";

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}

/// <summary>Application icon drawn at runtime: a small traffic graph in the incoming/outgoing colours.</summary>
public static class AppIcon
{
    private static Drawing.Icon? s_drawing;
    private static ImageSource? s_image;

    public static Drawing.Icon Win32Icon => s_drawing ??= Create();

    public static ImageSource Image
    {
        get
        {
            if (s_image is null)
            {
                var bitmap = Imaging.CreateBitmapSourceFromHIcon(Win32Icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                bitmap.Freeze();
                s_image = bitmap;
            }
            return s_image;
        }
    }

    private static Drawing.Icon Create()
    {
        using var bitmap = new Drawing.Bitmap(32, 32);
        using (var g = Drawing.Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var background = new Drawing.SolidBrush(Drawing.Color.FromArgb(0x1E, 0x22, 0x32));
            g.FillEllipse(background, 0, 0, 31, 31);
            using var incoming = new Drawing.Pen(Drawing.Color.FromArgb(0xF4, 0xC4, 0x30), 3f);
            using var outgoing = new Drawing.Pen(Drawing.Color.FromArgb(0xE8, 0x46, 0x7C), 3f);
            g.DrawLines(incoming, new Drawing.PointF[] { new(5, 21), new(11, 14), new(16, 18), new(22, 8), new(27, 12) });
            g.DrawLines(outgoing, new Drawing.PointF[] { new(5, 25), new(11, 22), new(16, 24), new(22, 18), new(27, 21) });
        }
        return Drawing.Icon.FromHandle(bitmap.GetHicon());
    }
}
