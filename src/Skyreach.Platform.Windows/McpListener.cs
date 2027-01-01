using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;

namespace Skyreach.Platform.Windows;

/// <summary>Verify a local connection record without probing the port or invoking a shell.</summary>
internal static partial class McpListener
{
    internal static unsafe bool Owned(int pid, double started, int port)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (Math.Abs((process.StartTime.ToUniversalTime() - DateTime.UnixEpoch).TotalSeconds - started) > 0.001)
                return false;
            // AF_INET, TCP_TABLE_OWNER_PID_LISTENER. MIB_TCPTABLE_OWNER_PID begins with a DWORD count.
            int length = 0;
            if (GetExtendedTcpTable(null, ref length, 0, 2, 3, 0) != 122 || length is < 4 or > 16_777_216) return false;
            var buffer = new byte[length];
            fixed (byte* table = buffer)
            {
                if (GetExtendedTcpTable(table, ref length, 0, 2, 3, 0) != 0) return false;
                var count = *(int*)table;
                if (count < 0 || count > (buffer.Length - 4) / sizeof(Row)) return false;
                var rows = (Row*)(table + 4);
                for (int i = 0; i < count; i++)
                    if (rows[i].Pid == pid && rows[i].Address == 0x0100007f &&
                        (ushort)IPAddress.NetworkToHostOrder((short)rows[i].Port) == port) return !process.HasExited;
            }
        }
        catch (Exception) { }
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Row { public int State, Address, Port, RemoteAddress, RemotePort, Pid; }

    [LibraryImport("iphlpapi.dll")]
    private static unsafe partial int GetExtendedTcpTable(byte* table, ref int size, int sort, int family, int kind, int reserved);
}
