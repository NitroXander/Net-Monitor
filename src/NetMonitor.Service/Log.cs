namespace NetMonitor.Service;

internal static class Log
{
    private const long MaxFileBytes = 1024 * 1024;
    private static readonly Lock Gate = new();
    private static string? s_path;

    public static void Init(string directory) => s_path = Path.Combine(directory, "service.log");

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message, Exception? ex = null) => Write("ERROR", ex is null ? message : $"{message}: {ex}");

    private static void Write(string level, string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{level}] {message}";
        lock (Gate)
        {
            if (Environment.UserInteractive)
                Console.WriteLine(line);
            if (s_path is null)
                return;
            try
            {
                var info = new FileInfo(s_path);
                if (info.Exists && info.Length > MaxFileBytes)
                    File.Move(s_path, s_path + ".old", overwrite: true);
                File.AppendAllText(s_path, line + Environment.NewLine);
            }
            catch (IOException)
            {
            }
        }
    }
}
