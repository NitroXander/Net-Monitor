using System.Runtime;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using NetMonitor.App.Infrastructure;
using NetMonitor.Core;

namespace NetMonitor.App;

public partial class App : Application
{
    private const string MutexName = "NetMonitor.App.Singleton";
    private const string ShowEventName = "NetMonitor.App.Show";

    public static ServiceClient Service { get; } = new();
    public static LiveStore Live { get; } = new();
    public static ToastNotifier Toasts { get; } = new(() => ((App)Current).ShowMainWindow());

    private Mutex? _mutex;
    private EventWaitHandle? _showSignal;
    private TrayIcon? _tray;
    private MainWindow? _window;
    private readonly DispatcherTimer _alertTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private long _lastAlertId = -1;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var wait = Array.FindIndex(e.Args, a => string.Equals(a, "--wait-pid", StringComparison.OrdinalIgnoreCase));
        if (wait >= 0 && wait + 1 < e.Args.Length && int.TryParse(e.Args[wait + 1], out var previousPid))
        {
            try
            {
                using var previous = System.Diagnostics.Process.GetProcessById(previousPid);
                previous.WaitForExit(15000);
            }
            catch (ArgumentException)
            {
                // The previous process has already exited.
            }
            catch (InvalidOperationException)
            {
            }
        }

        _mutex = new Mutex(true, MutexName, out var isFirstInstance);
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        if (!isFirstInstance)
        {
            _showSignal.Set();
            Shutdown();
            return;
        }

        ThemeManager.Load();
        ServiceClient.PromptPassword = message => Dispatcher.InvokeAsync(() =>
            PasswordDialog.Ask(Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? _window, message)).Task;

        var minimized = e.Args.Contains("--minimized", StringComparer.OrdinalIgnoreCase);
        if (UpdateInstaller.Pending is not null && UpdateInstaller.UnsupportedReason() is null)
        {
            Dispatcher.BeginInvoke(async () =>
            {
                if (!await UpdateInstaller.ApplyAsync(minimized, startup: true))
                    StartNormal(minimized, updated: false);
            });
            return;
        }
        StartNormal(minimized, e.Args.Contains("--updated", StringComparer.OrdinalIgnoreCase));
    }

    private void StartNormal(bool minimized, bool updated)
    {
        UpdateInstaller.CleanupPortable();
        StartupEntry.Apply();
        HomeLocation.Start();
        ThreadPool.RegisterWaitForSingleObject(_showSignal!,
            (_, _) => Dispatcher.BeginInvoke(ShowMainWindow), null, Timeout.Infinite, executeOnlyOnce: false);

        _tray = new TrayIcon(ShowMainWindow, ExitApplication);
        Live.Updated += () =>
        {
            if (Live.Samples.Count > 0)
                _tray?.SetRates(Live.Samples[^1].In, Live.Samples[^1].Out);
        };
        _alertTimer.Tick += async (_, _) => await PollAlertsAsync();
        _alertTimer.Start();
        _ = PollAlertsAsync();
        UpdateChecker.Start();
        if (TaskbarMeter.Enabled)
            TaskbarMeter.ShowMeter();

        if (!minimized)
            ShowMainWindow();
        if (updated)
            Toasts.Show($"NetMonitor updated to {UpdateChecker.CurrentVersionText}", "The new version is now running.", null);
    }

    private bool _restartingForUpdate;

    public async void RestartForUpdate()
    {
        if (_restartingForUpdate || UpdateInstaller.Pending is null)
            return;
        _restartingForUpdate = true;
        _alertTimer.Stop();
        UpdateChecker.Stop();
        Toasts.CloseAll();
        var minimized = _window is null;
        try
        {
            if (!await UpdateInstaller.ApplyAsync(minimized, startup: false))
            {
                _restartingForUpdate = false;
                _alertTimer.Start();
                UpdateChecker.Start();
            }
        }
        catch (Exception ex)
        {
            _restartingForUpdate = false;
            _alertTimer.Start();
            UpdateChecker.Start();
            Toasts.Show("Could not install the update", ex.Message, null);
        }
    }

    internal void ReleaseSingleInstance()
    {
        try
        {
            _mutex?.ReleaseMutex();
        }
        catch (ApplicationException)
        {
        }
        _mutex?.Dispose();
        _mutex = null;
    }

    public void ShowMainWindow()
    {
        if (_window is null)
        {
            _window = new MainWindow();
            _window.Closed += (_, _) =>
            {
                _window = null;
                Live.Stop();
                _tray?.ClearRates();
                ServiceClient.Password = null;
                IconCache.Clear();
                TrimMemory();
            };
            Live.Start();
            _window.Show();
        }

        if (_window.WindowState == WindowState.Minimized)
            _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    private static async Task SetBlockedAsync(string appKey, bool blocked)
    {
        var response = await Service.SendAsync(new Request { Op = Ops.SetBlocked, AppKey = appKey, Flag = blocked });
        if (!response.Ok)
            Toasts.Show("Could not change the firewall rule", response.Error ?? "", appKey);
    }

    private bool _pollingAlerts;
    private readonly List<AlertInfo> _pendingDataAlerts = [];

    private async Task PollAlertsAsync()
    {
        if (_pollingAlerts)
            return;
        _pollingAlerts = true;
        try
        {
            await PollAlertsCoreAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
        finally
        {
            _pollingAlerts = false;
        }
    }

    private async Task PollAlertsCoreAsync()
    {
        var response = await Service.SendAsync(new Request { Op = Ops.Alerts, Since = Math.Max(0, _lastAlertId) });
        if (!response.Ok || response.Alerts is not { } alerts)
            return;

        // Data plan alerts are important: show them even when they happened before the tray app started,
        // when many other alerts arrived at the same time, or while notifications were snoozed.
        var notified = AlertState.DataAlertNotifiedId;
        var now = ByteFormat.UnixNow();
        foreach (var alert in alerts.Where(a => a.Kind == AlertKinds.DataLimit).OrderBy(a => a.Id))
        {
            if (_pendingDataAlerts.Any(a => a.Id == alert.Id))
                continue;
            if (_lastAlertId >= 0 || (alert.Id > notified && now - alert.Time <= 31 * 86400 &&
                                      (notified >= 0 || alert.Id > AlertState.LastReadId)))
                _pendingDataAlerts.Add(alert);
        }

        if (!AlertState.Snoozed)
        {
            foreach (var alert in alerts.Where(a => a.Kind != AlertKinds.DataLimit).OrderBy(a => a.Id).TakeLast(4))
            {
                if (_lastAlertId < 0)
                    break;
                if (alert.Kind == AlertKinds.AskToConnect && alert.AppKey is { } key)
                {
                    Toasts.Show(alert.Title, alert.Detail, key,
                        new ToastAction("Allow", () => _ = SetBlockedAsync(key, false), Primary: true),
                        new ToastAction("Keep blocked", () => { }));
                }
                else
                {
                    Toasts.Show(alert.Title, alert.Detail, alert.AppKey);
                }
            }

            while (_pendingDataAlerts.Count > 0)
            {
                var alert = _pendingDataAlerts[0];
                Toasts.Show(alert.Title, alert.Detail, alert.AppKey,
                    new ToastAction("Data plan", () => SettingsWindow.Show(_window, "DataPlan"), Primary: true));
                _pendingDataAlerts.RemoveAt(0);
                AlertState.MarkDataAlertNotified(alert.Id);
            }
            if (AlertState.DataAlertNotifiedId < 0)
                AlertState.MarkDataAlertNotified(Math.Max(0, alerts.Count > 0 ? alerts.Max(a => a.Id) : 0));
        }

        if (alerts.Count > 0)
            _lastAlertId = Math.Max(_lastAlertId, alerts.Max(a => a.Id));
        else if (_lastAlertId < 0)
            _lastAlertId = 0;

        if (AlertState.LastReadId < 0)
        {
            AlertState.MarkAllRead(_lastAlertId);
            return;
        }
        var unread = await Service.SendAsync(new Request { Op = Ops.Alerts, Since = AlertState.LastReadId });
        if (unread.Alerts is { } list)
            AlertState.SetUnread(list.Count);
    }

    private MiniViewer? _mini;

    public static void ShowMiniViewer()
    {
        var app = (App)Current;
        if (app._mini is null)
        {
            app._mini = new MiniViewer();
            app._mini.Closed += (_, _) => app._mini = null;
            app._mini.Show();
        }
        app._mini.Activate();
    }

    public void ExitApplication()
    {
        _alertTimer.Stop();
        UpdateChecker.Stop();
        Toasts.CloseAll();
        _mini?.Close();
        foreach (var meter in Windows.OfType<TaskbarMeter>().ToList())
            meter.Close();
        _tray?.Dispose();
        _tray = null;
        _window?.Close();
        Service.Dispose();
        Shutdown();
    }

    /// <summary>Releases UI memory once the window is gone so the tray-only footprint stays small.</summary>
    private static void TrimMemory()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        SetProcessWorkingSetSize(System.Diagnostics.Process.GetCurrentProcess().Handle, -1, -1);
    }

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSize(IntPtr process, nint minimum, nint maximum);

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
