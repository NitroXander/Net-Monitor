using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NetMonitor.App.Infrastructure;

internal static class LinuxDesktop
{
    private static long _lastInput = Environment.TickCount64;
    private static long _lastIdleQuery;
    private static long _desktopInput;
    private static int _idleQueryRunning;

    public static void RecordInput() => Interlocked.Exchange(ref _lastInput, Environment.TickCount64);

    public static int IdleSeconds()
    {
        var now = Environment.TickCount64;
        if (OperatingSystem.IsLinux() && now - Interlocked.Read(ref _lastIdleQuery) >= 5000 &&
            Interlocked.CompareExchange(ref _idleQueryRunning, 1, 0) == 0)
        {
            Interlocked.Exchange(ref _lastIdleQuery, now);
            _ = Task.Run(() =>
            {
                try
                {
                    long? idle = null;
                    // GNOME exposes session idle time through Mutter; other desktops fall back to X11 or this app.
                    var result = Run("gdbus", ["call", "--session", "--dest", "org.gnome.Mutter.IdleMonitor",
                        "--object-path", "/org/gnome/Mutter/IdleMonitor/Core",
                        "--method", "org.gnome.Mutter.IdleMonitor.GetIdletime"], 300);
                    if (result != null)
                    {
                        var m = System.Text.RegularExpressions.Regex.Match(result, @"uint64\s+(\d+)");
                        if (m.Success && long.TryParse(m.Groups[1].Value, out var ms)) idle = ms;
                    }
                    if (idle == null)
                    {
                        var x = Run("xprintidle", [], 300);
                        if (x != null && long.TryParse(x.Trim(), out var ms)) idle = ms;
                    }
                    if (idle != null)
                        Interlocked.Exchange(ref _desktopInput, Environment.TickCount64 - idle.Value);
                }
                finally { Interlocked.Exchange(ref _idleQueryRunning, 0); }
            });
        }
        var last = Math.Max(Interlocked.Read(ref _lastInput), Interlocked.Read(ref _desktopInput));
        return (int)Math.Clamp((Environment.TickCount64 - last) / 1000, 0, int.MaxValue);
    }

    private static readonly HashSet<string> Missing = new();

    public static string? Run(string file, IEnumerable<string> args, int timeoutMs = 2000)
    {
        lock (Missing) if (Missing.Contains(file)) return null;
        try
        {
            var psi = new ProcessStartInfo(file)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p == null) return null;
            var output = p.StandardOutput.ReadToEndAsync();
            var error = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(true); } catch (Exception) { }
                return null;
            }
            return p.ExitCode == 0 ? output.GetAwaiter().GetResult() : null;
        }
        catch (Win32Exception)
        {
            lock (Missing) Missing.Add(file);
            return null;
        }
        catch (Exception) { return null; }
    }

    public static string? Which(string command)
    {
        if (Path.IsPathRooted(command)) return File.Exists(command) ? command : null;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin").Split(Path.PathSeparator))
        {
            if (string.IsNullOrEmpty(dir)) continue;
            var path = Path.Combine(dir, command);
            if (File.Exists(path)) return path;
        }
        return null;
    }

    public static void Open(string target)
    {
        var psi = new ProcessStartInfo(OperatingSystem.IsWindows() ? target : "xdg-open")
        {
            UseShellExecute = OperatingSystem.IsWindows()
        };
        if (!OperatingSystem.IsWindows()) psi.ArgumentList.Add(target);
        Process.Start(psi)?.Dispose();
    }
}

public static class ServiceControl
{
    private const string ExeName = "netmonitor-service";

    public static string? FindServiceExe()
    {
        var local = Path.Combine(AppContext.BaseDirectory, ExeName);
        if (File.Exists(local)) return local;
        if (File.Exists("/opt/netmonitor/" + ExeName)) return "/opt/netmonitor/" + ExeName;
        return null;
    }

    public static string? RunElevated(string arguments, bool wait)
    {
        var exe = FindServiceExe();
        if (exe is null) return $"Could not find {ExeName} next to NetMonitor.";
        try
        {
            var args = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var psi = new ProcessStartInfo { UseShellExecute = false };
            bool root = OperatingSystem.IsLinux() && Environment.UserName == "root";
            if (root)
            {
                psi.FileName = exe;
                foreach (var a in args) psi.ArgumentList.Add(a);
            }
            else
            {
                var pkexec = LinuxDesktop.Which("pkexec");
                if (pkexec == null)
                    return "pkexec was not found. Run the following command in a terminal:\nsudo " + exe + " " + arguments;
                psi.FileName = pkexec;
                psi.ArgumentList.Add(exe);
                foreach (var a in args) psi.ArgumentList.Add(a);
            }
            using var process = Process.Start(psi);
            if (wait)
            {
                process?.WaitForExit(120_000);
                if (process is { HasExited: true, ExitCode: not 0 })
                {
                    if (process.ExitCode is 126 or 127) return "Administrator permission was declined.";
                    return $"The service command failed (exit code {process.ExitCode}).";
                }
            }
            return null;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            return ex.Message;
        }
    }
}

public static class StartupEntry
{
    private static string DesktopFile => Path.Combine(
        Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } x ? x :
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config"),
        "autostart", "netmonitor.desktop");

    public static bool Enabled
    {
        get => File.Exists(DesktopFile);
        set
        {
            if (value && Environment.ProcessPath is { } exe)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(DesktopFile)!);
                var quoted = "\"" + exe.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("`", "\\`").Replace("$", "\\$") + "\"";
                File.WriteAllText(DesktopFile,
                    "[Desktop Entry]\nType=Application\nName=NetMonitor\n" +
                    $"Exec={quoted} --minimized\nIcon=netmonitor\nTerminal=false\nX-GNOME-Autostart-enabled=true\n");
            }
            else if (File.Exists(DesktopFile)) File.Delete(DesktopFile);
        }
    }

    public static void Apply()
    {
        try
        {
            if (File.Exists(DesktopFile) && Environment.ProcessPath is { } exe)
            {
                var text = File.ReadAllText(DesktopFile);
                if (!text.Contains(exe, StringComparison.Ordinal)) Enabled = true;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
    }
}

public static class IconCache
{
    private static readonly Dictionary<string, ImageSource?> Cache = new(StringComparer.Ordinal);
    private static Dictionary<string, string>? _desktopIcons;
    private static readonly object Gate = new();

    public static ImageSource? Get(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        lock (Gate)
        {
            if (Cache.TryGetValue(path, out var cached)) return cached;
            ImageSource? source = null;
            try
            {
                _desktopIcons ??= ReadDesktopEntries();
                var name = Path.GetFileName(path);
                if (_desktopIcons.TryGetValue(path, out var icon) || _desktopIcons.TryGetValue(name, out icon))
                    source = LoadIcon(icon);
                source ??= LoadIcon(name);
            }
            catch (Exception) { }
            Cache[path] = source;
            return source;
        }
    }

    private static Dictionary<string, string> ReadDesktopEntries()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var dirs = new List<string>
        {
            Path.Combine(home, ".local", "share", "applications"),
            "/usr/local/share/applications", "/usr/share/applications",
            "/var/lib/flatpak/exports/share/applications",
            Path.Combine(home, ".local", "share", "flatpak", "exports", "share", "applications"),
            "/var/lib/snapd/desktop/applications"
        };
        foreach (var dir in dirs)
        {
            if (!Directory.Exists(dir)) continue;
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir, "*.desktop"))
                {
                    string? exec = null, icon = null;
                    bool entry = false;
                    foreach (var line in File.ReadLines(file))
                    {
                        if (line.StartsWith('[')) { entry = line == "[Desktop Entry]"; continue; }
                        if (!entry) continue;
                        if (line.StartsWith("Exec=", StringComparison.Ordinal)) exec = line[5..];
                        else if (line.StartsWith("Icon=", StringComparison.Ordinal)) icon = line[5..];
                    }
                    if (exec == null || icon == null) continue;
                    var parts = exec.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                        .Select(p => p.Trim('"')).ToList();
                    int i = 0;
                    if (parts.Count > 0 && Path.GetFileName(parts[0]) == "env")
                    {
                        i = 1;
                        while (i < parts.Count && parts[i].Contains('=')) i++;
                    }
                    if (i >= parts.Count) continue;
                    var command = parts[i];
                    map.TryAdd(command, icon);
                    map.TryAdd(Path.GetFileName(command), icon);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return map;
    }

    private static ImageSource? LoadIcon(string icon)
    {
        if (Path.IsPathRooted(icon))
            return File.Exists(icon) && IsRaster(icon) ? Load(icon) : null;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roots = new[]
        {
            Path.Combine(home, ".local", "share", "icons"), Path.Combine(home, ".icons"),
            "/usr/local/share/icons", "/usr/share/icons"
        };
        var sizes = new[] { "64x64", "48x48", "32x32", "128x128", "256x256", "24x24" };
        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) continue;
            foreach (var theme in new[] { "hicolor", "Adwaita", "breeze", "Yaru", "Papirus" })
                foreach (var size in sizes)
                {
                    var p = Path.Combine(root, theme, size, "apps", icon + ".png");
                    if (File.Exists(p)) return Load(p);
                }
        }
        foreach (var ext in new[] { ".png", ".ico" })
        {
            var p = Path.Combine("/usr/share/pixmaps", icon + ext);
            if (File.Exists(p)) return Load(p);
        }
        return null;
    }

    private static bool IsRaster(string path) =>
        path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".ico", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase);

    private static ImageSource Load(string path)
    {
        using var s = File.OpenRead(path);
        return BitmapImage.FromStream(s);
    }

    public static void Clear()
    {
        lock (Gate)
        {
            Cache.Clear();
            _desktopIcons = null;
        }
    }
}

public sealed class IconConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => IconCache.Get(value as string);
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
