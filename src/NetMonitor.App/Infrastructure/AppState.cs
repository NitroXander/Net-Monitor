using Microsoft.Win32;

namespace NetMonitor.App.Infrastructure;

/// <summary>Which alerts the user has seen (shown as the unread badge on the Log Analysis tab).</summary>
public static class AlertState
{
    private const string RegistryPath = @"Software\NetMonitor";
    private const string ReadValue = "AlertsReadId";

    public static long LastReadId { get; private set; } = Load();

    public static long DataAlertNotifiedId { get; private set; } = LoadDataNotified();

    public static void MarkDataAlertNotified(long id)
    {
        if (id <= DataAlertNotifiedId)
            return;
        DataAlertNotifiedId = id;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryPath);
            key.SetValue("DataAlertNotifiedId", id, RegistryValueKind.QWord);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException)
        {
        }
    }

    private static long LoadDataNotified()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryPath);
            return key?.GetValue("DataAlertNotifiedId") is long id ? id : -1;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException)
        {
            return -1;
        }
    }
    public static int Unread { get; private set; }

    /// <summary>Alerts are not shown as notifications until this time (Snooze alerts in the app menu).</summary>
    public static DateTime SnoozedUntil { get; set; }
    public static bool Snoozed => DateTime.Now < SnoozedUntil;

    public static event Action? Changed;

    public static void SetUnread(int count)
    {
        if (count == Unread)
            return;
        Unread = count;
        Changed?.Invoke();
    }

    public static void MarkAllRead(long newestId)
    {
        if (newestId <= LastReadId && Unread == 0)
            return;
        LastReadId = Math.Max(LastReadId, newestId);
        using (var key = Registry.CurrentUser.CreateSubKey(RegistryPath))
            key.SetValue(ReadValue, LastReadId, RegistryValueKind.QWord);
        Unread = 0;
        Changed?.Invoke();
    }

    private static long Load()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RegistryPath);
        // -1 until the first poll marks existing alerts as read, so upgrading doesn't show a huge badge.
        return key?.GetValue(ReadValue) is long id ? id : -1;
    }
}

/// <summary>Number of devices found by the last network scan (shown next to the Network Scanner tab).</summary>
public static class DeviceState
{
    public static int Count { get; private set; }
    public static DateTime? ScannedAt { get; private set; }

    public static event Action? Changed;

    public static void Set(int count)
    {
        Count = count;
        ScannedAt = DateTime.Now;
        Changed?.Invoke();
    }
}
