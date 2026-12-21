using System.Diagnostics;

namespace NetMonitor.Service;

internal static class Installer
{
    public static int Install()
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Unknown executable path");
        Sc(true, "stop", WindowsService.Name);
        Sc(true, "delete", WindowsService.Name);

        var created = Sc(false, "create", WindowsService.Name, "binPath=", $"\"{exe}\"", "start=", "auto", "DisplayName=", "NetMonitor Service");
        if (created != 0)
            return created;

        Sc(true, "description", WindowsService.Name, "Monitors per-application network usage for NetMonitor.");
        Sc(true, "failure", WindowsService.Name, "reset=", "86400", "actions=", "restart/5000/restart/5000/restart/30000");
        return Sc(false, "start", WindowsService.Name);
    }

    public static int Uninstall()
    {
        Sc(true, "stop", WindowsService.Name);
        var result = Sc(false, "delete", WindowsService.Name);
        CleanUp();
        return result;
    }

    /// <summary>
    /// Undoes what NetMonitor changed in Windows, so nothing stays blocked once it is gone: firewall rules (app, Block All
    /// and country), the hosts file block list, and firewall auditing if the blocked log turned it on. History is kept.
    /// </summary>
    private static void CleanUp()
    {
        Run("powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
            "Get-NetFirewallRule -Group 'NetMonitor' -ErrorAction SilentlyContinue | Remove-NetFirewallRule");
        try
        {
            Protection.ProtectionManager.RemoveHostsSection();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"Could not remove the block list from the hosts file: {ex.Message}");
        }
        try
        {
            var database = Path.Combine(ServiceRuntime.DataDirectory, "netmonitor.db");
            if (File.Exists(database))
            {
                using var store = new Storage.UsageStore(database);
                if (store.LoadSettings().LogBlocked)
                    Firewall.BlockedLog.SetAuditing(false);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Could not check firewall auditing: {ex.Message}");
        }
        Console.WriteLine("Removed NetMonitor's firewall rules and block list.");
    }

    private static void Run(string file, params string[] arguments)
    {
        var info = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit(60_000);
    }

    private static int Sc(bool quiet, params string[] arguments)
    {
        var info = new ProcessStartInfo("sc.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);

        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (!quiet || process.ExitCode == 0)
            Console.WriteLine(output.Trim());
        return process.ExitCode;
    }
}
