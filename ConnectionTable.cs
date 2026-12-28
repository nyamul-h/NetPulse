using System;
using System.Collections.Generic;
using System.Net;
using System.Runtime.InteropServices;
using NetPulse.Core;

namespace NetPulse.App.Native;

public sealed record Connection(int Pid, Protocol Protocol, IPEndPoint Local, IPEndPoint? Remote, string State);

/// <summary>TCP and UDP tables with owning PID, from the IP Helper API.</summary>
public static class ConnectionTable
{
    [DllImport("iphlpapi.dll")]
    static extern int GetExtendedTcpTable(IntPtr table, ref int size, bool order, int family, int tableClass, int reserved);
    [DllImport("iphlpapi.dll")]
    static extern int GetExtendedUdpTable(IntPtr table, ref int size, bool order, int family, int tableClass, int reserved);

    static readonly string[] States =
    {
        "Unknown", "Closed", "Listening", "SYN sent", "SYN received", "Established",
        "FIN wait 1", "FIN wait 2", "Close wait", "Closing", "Last ACK", "Time wait", "Delete TCB"
    };

    public static List<Connection> Read()
    {
        var list = new List<Connection>(256);
        // TCP over IPv4: state, local address, local port, remote address, remote port, pid
        Each(true, 2, 24, b => list.Add(new(BitConverter.ToInt32(b, 20), Protocol.TCP,
            End(b, 4, 4, 8), End(b, 12, 4, 16), State(BitConverter.ToInt32(b, 0)))));
        // TCP over IPv6: local address, scope, port, remote address, scope, port, state, pid
        Each(true, 23, 56, b => list.Add(new(BitConverter.ToInt32(b, 52), Protocol.TCP,
            End(b, 0, 16, 20), End(b, 24, 16, 44), State(BitConverter.ToInt32(b, 48)))));
        Each(false, 2, 12, b => list.Add(new(BitConverter.ToInt32(b, 8), Protocol.UDP,
            End(b, 0, 4, 4), null, "Open")));
        Each(false, 23, 28, b => list.Add(new(BitConverter.ToInt32(b, 24), Protocol.UDP,
            End(b, 0, 16, 20), null, "Open")));
        return list;
    }

    static string State(int s) => s >= 0 && s < States.Length ? States[s] : "Unknown";

    static IPEndPoint End(byte[] row, int address, int length, int port) =>
        new(new IPAddress(row.AsSpan(address, length)), (row[port] << 8) | row[port + 1]);

    static void Each(bool tcp, int family, int rowSize, Action<byte[]> add)
    {
        int size = 0;
        Query(IntPtr.Zero, ref size);
        // The table can grow between the two calls, so retry.
        for (int attempt = 0; attempt < 4 && size > 0; attempt++)
        {
            size += 4096;
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                int rc = Query(buffer, ref size);
                if (rc == 122 /* insufficient buffer */) continue;
                if (rc != 0) return;
                int count = Marshal.ReadInt32(buffer);
                var row = new byte[rowSize];
                for (int i = 0; i < count; i++)
                {
                    Marshal.Copy(buffer + 4 + i * rowSize, row, 0, rowSize);
                    add(row);
                }
                return;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        int Query(IntPtr buffer, ref int length) => tcp
            ? GetExtendedTcpTable(buffer, ref length, false, family, 5 /* owner PID, all */, 0)
            : GetExtendedUdpTable(buffer, ref length, false, family, 1 /* owner PID */, 0);
    }
}
