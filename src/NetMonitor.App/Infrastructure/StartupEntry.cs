using System.IO;
using Microsoft.Win32;

namespace NetMonitor.App.Infrastructure;

/// <summary>The per-user "start in the tray when I sign in" entry (HKCU Run), shared by Settings and the installer.</summary>
public static class StartupEntry
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "NetMonitor";
    private const string AppKey = @"Software\NetMonitor";
    private const string OfferedValue = "StartupOffered";

    public static bool Enabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(RunValue) is not null;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value && Environment.ProcessPath is { } exe)
                key.SetValue(RunValue, $"\"{exe}\" --minimized");
            else
                key.DeleteValue(RunValue, throwOnMissingValue: false);
        }
    }

    /// <summary>
    /// At start-up: adds the entry once per user when the installer's "start when I sign in" option was chosen, and
    /// points an existing entry at this exe if the one it names is gone (moved or reinstalled elsewhere).
    /// </summary>
    public static void Apply()
    {
        try
        {
            using (var run = Registry.CurrentUser.OpenSubKey(RunKey))
            {
                if (run?.GetValue(RunValue) is string command && !File.Exists(ExePath(command)))
                    Enabled = true;
            }

            using var app = Registry.CurrentUser.CreateSubKey(AppKey);
            if (app.GetValue(OfferedValue) is not null)
                return;
            using var machine = Registry.LocalMachine.OpenSubKey(AppKey);
            if (machine?.GetValue("StartWithWindows") is 1)
            {
                Enabled = true;
                app.SetValue(OfferedValue, 1, RegistryValueKind.DWord);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
        }
    }

    private static string ExePath(string command)
    {
        command = command.Trim();
        if (command.StartsWith('"'))
        {
            var end = command.IndexOf('"', 1);
            return end > 0 ? command[1..end] : command.Trim('"');
        }
        var space = command.IndexOf(' ');
        return space > 0 ? command[..space] : command;
    }
}
