using System;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;

namespace CodexLink
{
    internal static class SocketOwner
    {
        [DllImport("iphlpapi.dll")]
        static extern uint GetExtendedTcpTable(IntPtr table, ref int length, bool sort, int family, int tableClass, uint reserved);
        static int Port(int field) { return (int)(ushort)IPAddress.NetworkToHostOrder((short)field); }
        private const int Loopback = 0x0100007f;
        private const int ListenerTable = 3, ConnectionTable = 4;
        private static int listenerCapacity = 4096, connectionCapacity = 65536;

        // MIB_TCPTABLE_OWNER_PID, IPv4 loopback only. Match both ends of the client row.
        public static int ClientProcess(TcpClient accepted)
        {
            var client = (IPEndPoint)accepted.Client.RemoteEndPoint;
            var server = (IPEndPoint)accepted.Client.LocalEndPoint;
            if (!client.Address.Equals(IPAddress.Loopback)) return 0;
            return LoopbackConnection(client.Port,server.Port);
        }

        internal static int LoopbackConnection(int localPort,int remotePort)
        {
            return FindOwner(ConnectionTable, ref connectionCapacity, row =>
                Marshal.ReadInt32(row) == 5 &&
                Marshal.ReadInt32(row, 4) == Loopback && Marshal.ReadInt32(row, 12) == Loopback &&
                Port(Marshal.ReadInt32(row, 8)) == localPort && Port(Marshal.ReadInt32(row, 16)) == remotePort);
        }

        internal static int LoopbackListener(int port,int expectedPid=0)
        {
            return FindOwner(ListenerTable, ref listenerCapacity, row => Marshal.ReadInt32(row) == 2 &&
                Marshal.ReadInt32(row, 4) == Loopback && Port(Marshal.ReadInt32(row, 8)) == port &&
                (expectedPid==0 || Marshal.ReadInt32(row,20)==expectedPid));
        }

        private static int FindOwner(int tableClass, ref int capacityHint, Predicate<IntPtr> matches)
        {
            const int maxTableSize = 64*1024*1024;
            // Remember only a buffer size. Every socket still gets a fresh kernel ownership check.
            int allocated = Volatile.Read(ref capacityHint);
            for (int retry = 0; retry < 4; retry++)
            {
                int length = allocated;
                IntPtr block = Marshal.AllocHGlobal(allocated);
                try
                {
                    uint code = GetExtendedTcpTable(block, ref length, false, 2, tableClass, 0);
                    if (code == 122)
                    {
                        if (length <= allocated || length > maxTableSize) return 0;
                        allocated = Math.Min(maxTableSize, length + 4096);
                        Volatile.Write(ref capacityHint, Math.Min(allocated, 2*1024*1024));
                        continue;
                    }
                    if (code != 0) return 0;
                    int count = Marshal.ReadInt32(block);
                    if (count < 0 || count > (allocated - 4) / 24) return 0;
                    for (int i = 0; i < count; i++)
                    {
                        var row = IntPtr.Add(block, 4 + i * 24);
                        if (matches(row)) return Marshal.ReadInt32(row, 20);
                    }
                    return 0;
                }
                finally { Marshal.FreeHGlobal(block); }
            }
            return 0;
        }
    }
}
