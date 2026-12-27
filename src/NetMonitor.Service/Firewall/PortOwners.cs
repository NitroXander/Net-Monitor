using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace NetMonitor.Service.Firewall;

/// <summary>Finds which process owns each local TCP and UDP port, including connections opened before limiting started.</summary>
internal static unsafe partial class PortOwners
{
    public static Dictionary<int, int> Read()
    {
        var result = new Dictionary<int, int>();
        // key = protocol << 16 | local port
        Table(result, tcp: true, family: 2, rowSize: 24, localPort: 8, pid: 20);
        Table(result, tcp: true, family: 23, rowSize: 56, localPort: 20, pid: 52);
        Table(result, tcp: false, family: 2, rowSize: 12, localPort: 4, pid: 8);
        Table(result, tcp: false, family: 23, rowSize: 28, localPort: 20, pid: 24);
        return result;
    }

    public static int Key(byte protocol, ushort port) => (protocol << 16) | port;

    private static void Table(Dictionary<int, int> result, bool tcp, int family, int rowSize, int localPort, int pid)
    {
        uint size = 0;
        Get(tcp, null, ref size, family);
        for (var attempt = 0; attempt < 4 && size > 0; attempt++)
        {
            var buffer = (byte*)NativeMemory.Alloc(size);
            try
            {
                var allocated = size;
                var error = Get(tcp, buffer, ref size, family);
                if (error == 122) // ERROR_INSUFFICIENT_BUFFER: the table grew
                    continue;
                if (error != 0)
                    return;
                var count = *(uint*)buffer;
                for (var i = 0; i < count; i++)
                {
                    var offset = 4 + i * rowSize;
                    if (offset + rowSize > allocated)
                        break;
                    var row = buffer + offset;
                    var port = BinaryPrimitives.ReverseEndianness((ushort)(*(uint*)(row + localPort) & 0xFFFF));
                    var owner = (int)*(uint*)(row + pid);
                    // Closed TCP connections waiting to expire have no owner.
                    if (tcp && owner == 0)
                        continue;
                    var key = Key(tcp ? (byte)6 : (byte)17, port);
                    // TCP listening sockets (state 2) shouldn't override an established connection on the same port.
                    if (tcp && *(uint*)(row + (family == 2 ? 0 : 48)) == 2 && result.ContainsKey(key))
                        continue;
                    result[key] = owner;
                }
                return;
            }
            finally
            {
                NativeMemory.Free(buffer);
            }
        }
    }

    private static uint Get(bool tcp, byte* buffer, ref uint size, int family) =>
        tcp ? GetExtendedTcpTable(buffer, ref size, 0, family, 5, 0)
            : GetExtendedUdpTable(buffer, ref size, 0, family, 1, 0);

    [LibraryImport("iphlpapi.dll")]
    private static partial uint GetExtendedTcpTable(byte* table, ref uint size, int order, int family, int tableClass, int reserved);

    [LibraryImport("iphlpapi.dll")]
    private static partial uint GetExtendedUdpTable(byte* table, ref uint size, int order, int family, int tableClass, int reserved);
}
