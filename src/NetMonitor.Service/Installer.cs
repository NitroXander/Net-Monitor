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
        return Sc(false, "delete", WindowsService.Name);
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
