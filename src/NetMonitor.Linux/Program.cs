using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using NetMonitor.Service;
using NetMonitor.Shared;
using NetMonitor.Core;

namespace NetMonitor.Linux;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.Contains("--self-test")) return SelfTest.Run();
            if (args.Contains("--help") || args.Contains("-h"))
            {
                Console.WriteLine("""
                    NetMonitor Linux service
                      --data-dir PATH       Store data in PATH (default /var/lib/netmonitor)
                      --socket PATH         Unix domain socket (default /run/netmonitor/netmonitor.sock)
                      --no-firewall         Disable firewall enforcement (development only)
                      --remove-firewall     Remove NetMonitor's nftables table and exit
                      --install             Install the service from this directory
                      --uninstall           Remove the installed service and desktop app
                      --console             Run in the foreground
                      --test-instance       Run an isolated test instance (requires --data-dir and --socket)
                      --self-test           Run built-in parser and storage tests
                      --request OPERATION   Send a read-only request to the running service
                    """);
                return 0;
            }
            if (!OperatingSystem.IsLinux())
            {
                Console.Error.WriteLine("The NetMonitor Linux service must run on Linux. Use --self-test to run portable tests.");
                return 1;
            }

            var dataDir = Option(args, "--data-dir") ?? "/var/lib/netmonitor";
            var socketPath = Option(args, "--socket") ?? Wire.DefaultSocket;

            if (Option(args, "--request") is { } op)
            {
                if (op == "snapshot") op = Ops.Live;
                if (op == "history") op = Ops.ConnectionHistory;
                if (!IpcServer.ReadOnly.Contains(op))
                    throw new ArgumentException("Only read-only requests are supported by --request.");
                var now = ByteFormat.UnixNow();
                var response = await LinuxIpc.SendAsync(socketPath, new NetMonitor.Core.Request { Op = op, From = now - 86400, To = now + 60, BucketSeconds = 60 });
                Console.WriteLine(JsonSerializer.Serialize(response, ProtocolJson.Default.Response));
                return response.Ok ? 0 : 1;
            }

            if (Native.geteuid() != 0)
                throw new UnauthorizedAccessException("Run the NetMonitor service as root.");

            if (args.Contains("--remove-firewall"))
            {
                try
                {
                    Firewall.RemoveTable();
                }
                finally
                {
                    NetMonitor.Service.Protection.ProtectionManager.RemoveHostsSection();
                }
                return 0;
            }

            if (args.Contains("--uninstall"))
            {
                var debian = false;
                try
                {
                    var query = new System.Diagnostics.ProcessStartInfo("dpkg-query")
                    {
                        UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
                    };
                    foreach (var a in new[] { "-W", "-f=${Status}", "netmonitor" }) query.ArgumentList.Add(a);
                    using var q = System.Diagnostics.Process.Start(query);
                    if (q != null)
                    {
                        var status = q.StandardOutput.ReadToEnd();
                        q.WaitForExit();
                        debian = q.ExitCode == 0 && status.Contains("install ok installed", StringComparison.Ordinal);
                    }
                }
                catch (System.ComponentModel.Win32Exception) { }

                var remove = new System.Diagnostics.ProcessStartInfo(debian ? "dpkg" : "/bin/sh")
                {
                    UseShellExecute = false,
                    WorkingDirectory = "/"
                };
                if (debian)
                {
                    remove.ArgumentList.Add("--remove");
                    remove.ArgumentList.Add("netmonitor");
                }
                else
                {
                    const string script = "/opt/netmonitor/uninstall.sh";
                    if (!File.Exists(script)) throw new FileNotFoundException("The NetMonitor uninstaller was not found.", script);
                    remove.ArgumentList.Add(script);
                }
                using var removal = System.Diagnostics.Process.Start(remove) ?? throw new IOException("Could not start the uninstaller.");
                removal.WaitForExit();
                return removal.ExitCode;
            }

            if (args.Contains("--install"))
            {
                var installer = Path.Combine(AppContext.BaseDirectory, "install.sh");
                if (!File.Exists(installer)) throw new FileNotFoundException("The installer was not found.", installer);
                var psi = new System.Diagnostics.ProcessStartInfo("/bin/sh") { UseShellExecute = false };
                psi.ArgumentList.Add(installer);
                var user = Environment.GetEnvironmentVariable("PKEXEC_UID");
                if (user is not null && uint.TryParse(user, out var uid))
                {
                    var name = Native.UserName(uid);
                    if (name is not null && name != "root")
                    {
                        psi.ArgumentList.Add("--user");
                        psi.ArgumentList.Add(name);
                    }
                }
                using var process = System.Diagnostics.Process.Start(psi) ?? throw new IOException("Could not start the installer.");
                process.WaitForExit();
                return process.ExitCode;
            }

            var test = args.Contains("--test-instance");
            if (test)
            {
                if (Option(args, "--data-dir") is null || Option(args, "--socket") is null ||
                    Path.GetFullPath(dataDir) == "/var/lib/netmonitor" || socketPath == Wire.DefaultSocket)
                    throw new ArgumentException("--test-instance requires separate --data-dir and --socket paths.");
                LinuxPlatform.HostsPath = Path.Combine(Path.GetFullPath(dataDir), "hosts");
            }

            Native.umask(0x1ff & 0x3f); // 0077: private files created by the daemon
            PrepareDataDirectory(dataDir);
            Log.Init(dataDir);

            var socketDir = Path.GetDirectoryName(Path.GetFullPath(socketPath))!;
            PrepareSocketDirectory(socketDir);

            using var instance = new FileStream(Path.Combine(dataDir, "service.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            using var stop = new CancellationTokenSource();
            using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; stop.Cancel(); });
            using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, c => { c.Cancel = true; stop.Cancel(); });

            LinuxPlatform.DisableFirewall = args.Contains("--no-firewall");
            try
            {
                LegacyMigration.Run(dataDir);
                using var runtime = new ServiceRuntime(dataDir, resolveHostNames: !test);
                var server = new IpcServer(runtime, socketPath);
                runtime.Start(capture: true, servePipe: false);
                await server.RunAsync(stop.Token);
            }
            finally
            {
                LinuxPlatform.Shutdown();
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static string? Option(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        if (i < 0) return null;
        if (i + 1 >= args.Length) throw new ArgumentException($"{name} requires a value.");
        return args[i + 1];
    }

    private static void PrepareDataDirectory(string path)
    {
        var info = new DirectoryInfo(path);
        if (info.Exists && info.LinkTarget is not null)
            throw new IOException("The data directory must not be a symbolic link.");
        Directory.CreateDirectory(path);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static void PrepareSocketDirectory(string path)
    {
        var info = new DirectoryInfo(path);
        if (info.Exists && info.LinkTarget is not null)
            throw new IOException("The socket directory must not be a symbolic link.");
        var created = !info.Exists;
        Directory.CreateDirectory(path);
        var mode = File.GetUnixFileMode(path);
        if ((mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0 && info.Exists)
        {
            // Refuse shared writable directories where another user could replace the socket.
            throw new IOException($"The socket directory {path} is writable by other users.");
        }
        if (created || path == "/run/netmonitor" || path == "/var/run/netmonitor")
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    }
}

internal sealed class IpcServer(ServiceRuntime runtime, string path)
{
    private readonly SemaphoreSlim _slots = new(32);

    public async Task RunAsync(CancellationToken ct)
    {
        if (File.Exists(path) || new FileInfo(path).LinkTarget is not null)
        {
            // Only replace a stale socket; never delete a regular file or symlink.
            if (!IsSocket(path)) throw new IOException($"Refusing to replace existing path {path}.");
            try
            {
                using var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                probe.Connect(new UnixDomainSocketEndPoint(path));
                throw new IOException($"Another service is already listening on {path}.");
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
            {
                File.Delete(path);
            }
        }

        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var bound = false;
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(path));
            bound = true;
            ConfigurePermissions();
            listener.Listen(32);
            Log.Info($"Listening on {path}");
            while (!ct.IsCancellationRequested)
            {
                Socket client;
                try { client = await listener.AcceptAsync(ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }

                if (!_slots.Wait(0))
                {
                    client.Dispose();
                    continue;
                }
                _ = Task.Run(async () =>
                {
                    try { await Serve(client, ct); }
                    catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
                    catch (Exception ex) { Log.Error("IPC request failed", ex); }
                    finally
                    {
                        client.Dispose();
                        _slots.Release();
                    }
                }, CancellationToken.None);
            }
        }
        finally
        {
            try { if (bound && IsSocket(path)) File.Delete(path); } catch (IOException) { }
        }
    }

    private void ConfigurePermissions()
    {
        var readers = Native.GroupId("netmonitor");
        var admins = Native.GroupId("netmonitor-admin");
        if (Native.chmod(path, 0x180) != 0) // 0600
            throw new System.ComponentModel.Win32Exception(Native.Err);

        if (readers is { } gid)
        {
            if (Native.lchown(path, 0, gid) != 0 || Native.chmod(path, 0x1b0) != 0) // 0660
                throw new System.ComponentModel.Win32Exception(Native.Err);
        }

        // Grant both dedicated groups access when POSIX ACLs are available.
        var groups = new List<uint>();
        if (admins is { } a && a != readers) groups.Add(a);
        if (groups.Count > 0)
        {
            var entries = new List<(ushort Tag, ushort Perm, uint Id)>
            {
                (0x01, 6, uint.MaxValue), // owner
                (0x04, (ushort)(readers is null ? 0 : 6), uint.MaxValue), // owning group
            };
            foreach (var g in groups.Order()) entries.Add((0x08, 6, g));
            entries.Add((0x10, 6, uint.MaxValue)); // mask
            entries.Add((0x20, 0, uint.MaxValue)); // other
            var acl = new byte[4 + entries.Count * 8];
            BitConverter.GetBytes(2u).CopyTo(acl, 0);
            for (var i = 0; i < entries.Count; i++)
            {
                var o = 4 + i * 8;
                BitConverter.GetBytes(entries[i].Tag).CopyTo(acl, o);
                BitConverter.GetBytes(entries[i].Perm).CopyTo(acl, o + 2);
                BitConverter.GetBytes(entries[i].Id).CopyTo(acl, o + 4);
            }
            if (Native.setxattr(path, "system.posix_acl_access", acl, (nuint)acl.Length, 0) != 0)
                Log.Warn("Could not set socket ACL; administrators must also belong to the netmonitor group.");
        }
    }

    private static bool IsSocket(string p)
    {
        // UnixFileMode does not expose file type. Use statx to identify an existing socket.
        var buffer = new byte[256];
        const int atFdCwd = -100;
        const int atSymlinkNoFollow = 0x100;
        if (statx(atFdCwd, p, atSymlinkNoFollow, 1, buffer) != 0) return false;
        var mode = BitConverter.ToUInt16(buffer, 28); // stx_mode
        return (mode & 0xf000) == 0xc000; // S_IFSOCK
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int statx(int dirfd, string pathname, int flags, uint mask, byte[] statxbuf);

    public static (bool Read, bool Manage) Authorize(uint uid, uint gid)
    {
        if (uid == 0) return (true, true);
        var groups = Native.GroupsOf(uid, gid);
        var admin = Native.GroupId("netmonitor-admin");
        var reader = Native.GroupId("netmonitor");
        var manage = admin is { } a && groups.Contains(a);
        var read = manage || (reader is { } r && groups.Contains(r));
        return (read, manage);
    }

    public static readonly HashSet<string> ReadOnly = new(StringComparer.Ordinal)
    {
        Ops.Live, Ops.Apps, Ops.Series, Ops.AppUsage, Ops.HostUsage, Ops.Alerts, Ops.Devices,
        Ops.GetSettings, Ops.GeoStatus, Ops.Map, Ops.AppStarts, Ops.DataUsage, Ops.Connections,
        Ops.ConnectionHistory, Ops.Protection, Ops.TrafficTypes, Ops.Totals, Ops.Firewall,
        Ops.Blocked, Ops.NetworkUsage
    };

    private async Task Serve(Socket client, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var peer = Native.Peer((int)client.Handle);
        var access = Authorize(peer.Uid, peer.Gid);
        await using var stream = new NetworkStream(client, ownsSocket: false);

        NetMonitor.Core.Response response;
        if (!access.Read)
        {
            response = NetMonitor.Core.Response.Fail("Access denied. Ask an administrator to add your user to the netmonitor group.");
        }
        else
        {
            var line = await Wire.ReadLineAsync(stream, Wire.MaxRequest, timeout.Token);
            if (line is null) return;
            try
            {
                var request = JsonSerializer.Deserialize(line, ProtocolJson.Default.Request) ?? throw new JsonException("Empty request.");
                // Re-evaluate authorization for every request so removed group membership takes effect immediately.
                access = Authorize(peer.Uid, peer.Gid);
                if (!access.Read) throw new UnauthorizedAccessException("Access denied.");
                var mutation = !ReadOnly.Contains(request.Op);
                if (mutation && !access.Manage)
                    throw new UnauthorizedAccessException("Changing NetMonitor requires root or membership in the netmonitor-admin group.");
                if (request.Op == Ops.ApplyUpdate)
                    timeout.CancelAfter(TimeSpan.FromMinutes(5));
                response = await runtime.HandleLinuxAsync(request, timeout.Token);
                if (mutation && response.Ok)
                    Log.Info($"UID {peer.Uid} performed {request.Op}.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (ex is UnauthorizedAccessException)
                    Log.Warn($"UID {peer.Uid} was denied an IPC operation.");
                else
                    Log.Error("IPC request failed", ex);
                response = NetMonitor.Core.Response.Fail(string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message);
            }
        }
        await Wire.WriteAsync(stream, JsonSerializer.Serialize(response, ProtocolJson.Default.Response), timeout.Token);
    }
}

internal static class LinuxIpc
{
    public static async Task<NetMonitor.Core.Response> SendAsync(string path, NetMonitor.Core.Request request, CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), timeout.Token);
        await using var stream = new NetworkStream(socket, ownsSocket: false);
        await Wire.WriteAsync(stream, JsonSerializer.Serialize(request, ProtocolJson.Default.Request), timeout.Token);
        var line = await Wire.ReadLineAsync(stream, Wire.MaxResponse, timeout.Token) ?? throw new IOException("The service closed the connection.");
        return JsonSerializer.Deserialize(line, ProtocolJson.Default.Response) ?? throw new IOException("Invalid service response.");
    }
}
