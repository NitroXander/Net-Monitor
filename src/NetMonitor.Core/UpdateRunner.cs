using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace NetMonitor.Core;

public static class InstalledService
{
    public static string? ExecutablePath()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\NetMonitor");
            if (key?.GetValue("ImagePath") is not string image || string.IsNullOrWhiteSpace(image))
                return null;
            image = Environment.ExpandEnvironmentVariables(image.Trim());
            if (image.StartsWith('"'))
            {
                var end = image.IndexOf('"', 1);
                return end > 1 ? image[1..end] : null;
            }
            var exe = image.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            return exe >= 0 ? image[..(exe + 4)] : image;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }
}

public static class UpdateRunner
{
    public static Process Start(string stage, string install, string version, bool service)
    {
        using (var stream = File.Create(Path.Combine(stage, "config.json")))
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("Install", Path.GetFullPath(install).TrimEnd('\\', '/'));
            writer.WriteString("Version", version);
            writer.WriteBoolean("Service", service);
            writer.WriteEndObject();
        }

        var script = Path.Combine(stage, "apply.ps1");
        using (var resource = typeof(UpdateRunner).Assembly.GetManifestResourceStream("NetMonitor.ApplyUpdate.ps1")
               ?? throw new InvalidOperationException("The update script is missing."))
        using (var reader = new StreamReader(resource))
        {
            // Windows PowerShell 5.1 needs a BOM to read UTF-8 scripts reliably.
            File.WriteAllText(script, reader.ReadToEnd(), new UTF8Encoding(true));
        }

        var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe");
        var info = new ProcessStartInfo(powershell)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = stage,
        };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-WindowStyle", "Hidden", "-File", script })
            info.ArgumentList.Add(arg);
        File.WriteAllText(Path.Combine(stage, "status.txt"), "working\n");
        return Process.Start(info) ?? throw new InvalidOperationException("Could not start the update.");
    }

    public static (string State, string Message) ReadStatus(string statusPath)
    {
        try
        {
            using var stream = new FileStream(statusPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var text = reader.ReadToEnd();
            var split = text.IndexOf('\n');
            return split < 0 ? (text.Trim(), "") : (text[..split].Trim(), text[(split + 1)..].Trim());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ("working", "");
        }
    }
}
