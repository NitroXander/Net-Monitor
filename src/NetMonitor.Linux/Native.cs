using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NetMonitor.Linux;

internal static class Native
{
    public const int AF_PACKET = 17, AF_NETLINK = 16;
    public const int SOCK_DGRAM = 2, SOCK_RAW = 3;
    public const int SOCK_CLOEXEC = 0x80000;
    public const int SOL_SOCKET = 1, SO_RCVBUF = 8, SO_RCVTIMEO = 20, SO_PEERCRED = 17;
    public const int EINTR = 4, EAGAIN = 11, ENOBUFS = 105;

    [DllImport("libc", SetLastError = true)] public static extern int socket(int domain, int type, int protocol);
    [DllImport("libc", SetLastError = true)] public static extern int close(int fd);
    [DllImport("libc", SetLastError = true)] public static extern int bind(int fd, byte[] addr, int len);
    [DllImport("libc", SetLastError = true)] public static extern int setsockopt(int fd, int level, int name, ref int value, int len);
    [DllImport("libc", SetLastError = true)] public static extern int setsockopt(int fd, int level, int name, byte[] value, int len);
    [DllImport("libc", SetLastError = true)] public static extern int getsockopt(int fd, int level, int name, byte[] value, ref int len);
    [DllImport("libc", SetLastError = true)] public static extern nint recvfrom(int fd, byte[] buf, nuint len, int flags, [Out] byte[] addr, ref int addrlen);
    [DllImport("libc", SetLastError = true)] public static extern nint recv(int fd, byte[] buf, nuint len, int flags);
    [DllImport("libc", SetLastError = true)] public static extern nint send(int fd, byte[] buf, nuint len, int flags);
    [DllImport("libc", SetLastError = true)] public static extern uint geteuid();
    [DllImport("libc", SetLastError = true)] public static extern int chmod(string path, uint mode);
    [DllImport("libc", SetLastError = true)] public static extern int lchown(string path, uint owner, uint group);
    [DllImport("libc", SetLastError = true)] public static extern uint umask(uint mask);
    [DllImport("libc", SetLastError = true)] public static extern int setxattr(string path, string name, byte[] value, nuint size, int flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct Passwd
    {
        public IntPtr Name, Password;
        public uint Uid, Gid;
        public IntPtr Gecos, Dir, Shell;
    }

    [DllImport("libc")] private static extern int getpwuid_r(uint uid, out Passwd pwd, byte[] buf, nuint len, out IntPtr result);
    [DllImport("libc")] private static extern int getgrouplist(string user, uint group, [Out] uint[]? groups, ref int count);

    public static int Err => Marshal.GetLastPInvokeError();

    public static void SetTimeout(int fd, int milliseconds)
    {
        var tv = new byte[16];
        BitConverter.GetBytes((long)(milliseconds / 1000)).CopyTo(tv, 0);
        BitConverter.GetBytes((long)(milliseconds % 1000) * 1000).CopyTo(tv, 8);
        if (setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, tv, tv.Length) != 0)
            throw new Win32Exception(Err);
    }

    public static void SetInt(int fd, int option, int value) => setsockopt(fd, SOL_SOCKET, option, ref value, 4);

    public static ushort Htons(ushort v) => BitConverter.IsLittleEndian ? System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(v) : v;

    public static (uint Uid, uint Gid, int Pid) Peer(int fd)
    {
        var data = new byte[12];
        var len = data.Length;
        if (getsockopt(fd, SOL_SOCKET, SO_PEERCRED, data, ref len) != 0 || len != 12)
            throw new Win32Exception(Err, "Could not identify the IPC client.");
        return (BitConverter.ToUInt32(data, 4), BitConverter.ToUInt32(data, 8), BitConverter.ToInt32(data, 0));
    }

    public static HashSet<uint> GroupsOf(uint uid, uint primaryGid)
    {
        var result = new HashSet<uint>();
        var buf = new byte[16384];
        if (getpwuid_r(uid, out var pwd, buf, (nuint)buf.Length, out var p) != 0 || p == IntPtr.Zero)
            return result;
        var name = Marshal.PtrToStringUTF8(pwd.Name);
        if (name is null) return result;
        result.Add(pwd.Gid);
        var count = 32;
        var groups = new uint[count];
        if (getgrouplist(name, pwd.Gid, groups, ref count) < 0)
        {
            if (count <= 0 || count > 65536) return result;
            groups = new uint[count];
            if (getgrouplist(name, pwd.Gid, groups, ref count) < 0) return result;
        }
        for (var i = 0; i < count; i++) result.Add(groups[i]);
        return result;
    }

    public static string? UserName(uint uid)
    {
        var buf = new byte[16384];
        if (getpwuid_r(uid, out var pwd, buf, (nuint)buf.Length, out var p) != 0 || p == IntPtr.Zero) return null;
        return Marshal.PtrToStringUTF8(pwd.Name);
    }

    public static uint? GroupId(string name)
    {
        try
        {
            foreach (var line in File.ReadLines("/etc/group"))
            {
                var p = line.Split(':');
                if (p.Length >= 3 && p[0] == name && uint.TryParse(p[2], out var id)) return id;
            }
        }
        catch (IOException) { }
        return null;
    }

    public static string FindTool(string name)
    {
        foreach (var dir in new[] { "/usr/sbin", "/usr/bin", "/sbin", "/bin" })
        {
            var p = Path.Combine(dir, name);
            if (File.Exists(p)) return p;
        }
        throw new FileNotFoundException($"{name} is not installed.");
    }

    public static string Run(string tool, IEnumerable<string> args, string? input = null, int timeoutMs = 10000)
    {
        var psi = new ProcessStartInfo(FindTool(tool))
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.Environment["PATH"] = "/usr/sbin:/usr/bin:/sbin:/bin";
        psi.Environment["LC_ALL"] = "C";
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new IOException($"Could not start {tool}.");
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        try
        {
            if (input is not null) p.StandardInput.Write(input);
            p.StandardInput.Close();
        }
        catch (IOException) { }
        if (!p.WaitForExit(timeoutMs))
        {
            try { p.Kill(true); } catch { }
            throw new TimeoutException($"{tool} timed out.");
        }
        var output = stdout.GetAwaiter().GetResult();
        var error = stderr.GetAwaiter().GetResult();
        if (p.ExitCode != 0)
            throw new IOException($"{tool} failed ({p.ExitCode}): {(string.IsNullOrWhiteSpace(error) ? output : error).Trim()}");
        return output;
    }
}
