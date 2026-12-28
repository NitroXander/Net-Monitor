using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace NetMonitor.App.Infrastructure;

internal sealed class LinuxSingleInstance
{
    private static readonly object Gate = new();
    private static FileStream? s_lock;
    private static Socket? s_server;
    private static Action? s_show;
    private static bool s_pending;

    private static string DirectoryPath
    {
        get
        {
            var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
            if (!string.IsNullOrEmpty(runtime) && Directory.Exists(runtime))
                return Path.Combine(runtime, "netmonitor");
            var user = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))))[..12];
            return Path.Combine(Path.GetTempPath(), "netmonitor-" + user);
        }
    }

    private static string SocketPath => Path.Combine(DirectoryPath, "ui.sock");

    public static bool Acquire()
    {
        lock (Gate)
        {
            var dir = DirectoryPath;
            if (OperatingSystem.IsLinux())
            {
                Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                if (new DirectoryInfo(dir).LinkTarget != null)
                    throw new IOException("The NetMonitor runtime directory is a symbolic link.");
                var mode = File.GetUnixFileMode(dir);
                if ((mode & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                             UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0)
                    throw new IOException("The NetMonitor runtime directory is accessible to other users.");
            }
            else Directory.CreateDirectory(dir);

            try
            {
                s_lock = new FileStream(Path.Combine(dir, "ui.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                for (var attempt = 0; attempt < 10; attempt++)
                {
                    try
                    {
                        using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                        client.Connect(new UnixDomainSocketEndPoint(SocketPath));
                        client.Send([1]);
                        break;
                    }
                    catch (SocketException) { Thread.Sleep(100); }
                }
                return false;
            }

            try
            {
                File.Delete(SocketPath);
                var server = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                server.Bind(new UnixDomainSocketEndPoint(SocketPath));
                server.Listen(4);
                s_server = server;
                _ = Task.Run(() => ListenAsync(server));
            }
            catch (SocketException ex)
            {
                Console.Error.WriteLine("Could not listen for other NetMonitor instances: " + ex.Message);
            }
            return true;
        }
    }

    private static async Task ListenAsync(Socket server)
    {
        while (true)
        {
            try
            {
                using var client = await server.AcceptAsync();
                Action? show;
                lock (Gate)
                {
                    show = s_show;
                    if (show == null) s_pending = true;
                }
                show?.Invoke();
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                return;
            }
        }
    }

    public static void OnShow(Action show)
    {
        bool pending;
        lock (Gate)
        {
            s_show = show;
            pending = s_pending;
            s_pending = false;
        }
        if (pending) show();
    }

    public static void Release()
    {
        lock (Gate)
        {
            if (s_lock == null) return;
            s_server?.Dispose();
            s_server = null;
            try { File.Delete(SocketPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            s_lock.Dispose();
            s_lock = null;
            s_show = null;
        }
    }
}
