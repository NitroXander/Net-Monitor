using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace NetMonitor.App.Infrastructure;

/// <summary>Locates and launches the service executable with elevation (install / uninstall / console mode).</summary>
public static class ServiceControl
{
    private const string ExeName = "NetMonitor.Service.exe";

    public static string? FindServiceExe()
    {
        var local = Path.Combine(AppContext.BaseDirectory, ExeName);
        if (File.Exists(local))
            return local;

        // Development layout: src/NetMonitor.App/bin/<cfg>/<tfm>/ -> src/NetMonitor.Service/bin/<cfg>/<tfm>/
        var tfmDir = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var configuration = tfmDir.Parent?.Name;
        var srcDir = tfmDir.Parent?.Parent?.Parent?.Parent;
        if (srcDir is null || configuration is null)
            return null;
        var dev = Path.Combine(srcDir.FullName, "NetMonitor.Service", "bin", configuration, tfmDir.Name, ExeName);
        return File.Exists(dev) ? dev : null;
    }

    /// <summary>Runs the service exe elevated. Returns an error message, or null on success.</summary>
    public static string? RunElevated(string arguments, bool wait)
    {
        var exe = FindServiceExe();
        if (exe is null)
            return $"Could not find {ExeName} next to NetMonitor.";
        try
        {
            using var process = Process.Start(new ProcessStartInfo(exe, arguments)
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = wait ? ProcessWindowStyle.Hidden : ProcessWindowStyle.Minimized,
            });
            if (wait)
            {
                process?.WaitForExit(30_000);
                if (process is { HasExited: true, ExitCode: not 0 })
                    return $"The service command failed (exit code {process.ExitCode}).";
            }
            return null;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return "Administrator permission was declined.";
        }
    }
}
