using System.Buffers.Binary;
using System.Net;

namespace NetPulse.Core;

public sealed record NetworkEvent(int Pid, long Bytes, bool IsUpload, Protocol Protocol,
                                  IPEndPoint Source, IPEndPoint Destination)
{
    public bool IsLoopback => IPAddress.IsLoopback(Source.Address) || IPAddress.IsLoopback(Destination.Address);
}

/// <summary>
/// Decodes data events of the Microsoft-Windows-Kernel-Network ETW provider.
/// Layout: PID u32, size u32, daddr, saddr, dport u16, sport u16 (addresses and ports in network order).
/// </summary>
public static class KernelPayload
{
    public static NetworkEvent? Parse(int eventId, ReadOnlySpan<byte> data)
    {
        (Protocol protocol, bool upload, bool v6) kind;
        switch (eventId)
        {
            case 10: kind = (Protocol.TCP, true, false); break;
            case 11: kind = (Protocol.TCP, false, false); break;
            case 26: kind = (Protocol.TCP, true, true); break;
            case 27: kind = (Protocol.TCP, false, true); break;
            case 42: kind = (Protocol.UDP, true, false); break;
            case 43: kind = (Protocol.UDP, false, false); break;
            case 58: kind = (Protocol.UDP, true, true); break;
            case 59: kind = (Protocol.UDP, false, true); break;
            default: return null;
        }
        int len = kind.v6 ? 16 : 4;
        if (data.Length < 8 + len * 2 + 4) return null;

        int pid = (int)BinaryPrimitives.ReadUInt32LittleEndian(data);
        long size = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        var daddr = new IPAddress(data.Slice(8, len));
        var saddr = new IPAddress(data.Slice(8 + len, len));
        int dport = BinaryPrimitives.ReadUInt16BigEndian(data[(8 + len * 2)..]);
        int sport = BinaryPrimitives.ReadUInt16BigEndian(data[(10 + len * 2)..]);
        return new NetworkEvent(pid, size, kind.upload, kind.protocol,
            new IPEndPoint(saddr, sport), new IPEndPoint(daddr, dport));
    }
}
