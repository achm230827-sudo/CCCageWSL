using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace CCCageWSL.Host;

internal static class WindowsLoopback
{
    private const uint InsufficientBuffer = 122;
    private const int TcpTableOwnerPidAll = 5;
    private const uint Ipv4Loopback = 0x0100007f;
    private const uint Listen = 2;
    private const uint Established = 5;

    internal static int? ListenerOwner(int port) => Owner(port, 0, Listen);

    internal static int? PeerOwner(Socket socket)
    {
        if (socket.LocalEndPoint is not IPEndPoint local || socket.RemoteEndPoint is not IPEndPoint remote
            || !IPAddress.Loopback.Equals(local.Address) || !IPAddress.Loopback.Equals(remote.Address))
        {
            return null;
        }
        return Owner(remote.Port, local.Port, Established);
    }

    internal static async ValueTask<Socket> ConnectOwnedAsync(int port, int expectedPid, CancellationToken cancellation)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(IPAddress.Loopback, port, cancellation);
            for (int attempt = 0; attempt < 10; attempt++)
            {
                if (PeerOwner(socket) is int pid)
                {
                    if (pid != expectedPid)
                    {
                        break;
                    }
                    return socket;
                }
                await Task.Delay(15, cancellation);
            }
            throw new IOException("The connected loopback peer is not the expected process.");
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static int? Owner(int localPort, int remotePort, uint state)
    {
        int size = 0;
        uint result = GetExtendedTcpTable(IntPtr.Zero, ref size, false, (int)AddressFamily.InterNetwork, TcpTableOwnerPidAll, 0);
        for (int attempt = 0; attempt < 4 && result == InsufficientBuffer; attempt++)
        {
            int capacity = size;
            IntPtr buffer = Marshal.AllocHGlobal(capacity);
            try
            {
                result = GetExtendedTcpTable(buffer, ref size, false, (int)AddressFamily.InterNetwork, TcpTableOwnerPidAll, 0);
                if (result != 0)
                {
                    continue;
                }
                int count = Marshal.ReadInt32(buffer);
                int rowSize = Marshal.SizeOf<TcpRow>();
                if (count < 0 || count > (capacity - sizeof(int)) / rowSize)
                {
                    throw new IOException("The TCP owner table is incomplete.");
                }
                for (int index = 0; index < count; index++)
                {
                    var row = Marshal.PtrToStructure<TcpRow>(buffer + sizeof(int) + index * rowSize);
                    if (row.State == state && row.LocalAddress == Ipv4Loopback && Port(row.LocalPort) == localPort
                        && (state == Listen || row.RemoteAddress == Ipv4Loopback && Port(row.RemotePort) == remotePort))
                    {
                        return checked((int)row.Pid);
                    }
                }
                return null;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        throw new Win32Exception(unchecked((int)result));
    }

    private static int Port(uint field) => (ushort)IPAddress.NetworkToHostOrder(unchecked((short)field));

    [StructLayout(LayoutKind.Sequential)]
    private struct TcpRow
    {
        public uint State;
        public uint LocalAddress;
        public uint LocalPort;
        public uint RemoteAddress;
        public uint RemotePort;
        public uint Pid;
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool sort,
        int family, int tableClass, uint reserved);
}
