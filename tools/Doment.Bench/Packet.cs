using System.Buffers.Binary;
using System.Net;

namespace Doment.Bench;

internal readonly record struct PacketView(bool IsUdp, bool IsFragment, IPEndPoint Source, IPEndPoint Destination, int Length);

internal static class Packet
{
    private const byte UdpProtocol = 17;

    public static PacketView Parse(ReadOnlySpan<byte> ip)
    {
        var none = new IPEndPoint(IPAddress.Any, 0);
        if (ip.Length < 20 || ip[0] >> 4 != 4 || HeaderLength(ip) is var ihl && (ihl < 20 || ihl > ip.Length))
        {
            return new PacketView(false, false, none, none, ip.Length);
        }
        ushort fragment = BinaryPrimitives.ReadUInt16BigEndian(ip[6..]);
        bool isFragment = (fragment & 0x3FFF) != 0;
        bool isUdp = ip[9] == UdpProtocol;
        bool hasPorts = isUdp && (fragment & 0x1FFF) == 0 && ip.Length >= ihl + 8;
        var source = new IPAddress(ip.Slice(12, 4));
        var destination = new IPAddress(ip.Slice(16, 4));
        int sourcePort = hasPorts ? BinaryPrimitives.ReadUInt16BigEndian(ip[ihl..]) : 0;
        int destinationPort = hasPorts ? BinaryPrimitives.ReadUInt16BigEndian(ip[(ihl + 2)..]) : 0;
        return new PacketView(
            isUdp,
            isFragment,
            new IPEndPoint(source, sourcePort),
            new IPEndPoint(destination, destinationPort),
            ip.Length
        );
    }

    public static void RewriteSource(Span<byte> ip, IPEndPoint to) => Rewrite(ip, to, 12, 0);

    public static void RewriteDestination(Span<byte> ip, IPEndPoint to) => Rewrite(ip, to, 16, 2);

    private static void Rewrite(Span<byte> ip, IPEndPoint to, int addressOffset, int portOffset)
    {
        int ihl = HeaderLength(ip);
        to.Address.TryWriteBytes(ip.Slice(addressOffset, 4), out _);
        BinaryPrimitives.WriteUInt16BigEndian(ip[(ihl + portOffset)..], (ushort)to.Port);

        BinaryPrimitives.WriteUInt16BigEndian(ip[10..], 0);
        BinaryPrimitives.WriteUInt16BigEndian(ip[10..], (ushort)~Fold(Sum(0, ip[..ihl])));

        var segment = ip[ihl..];
        if (BinaryPrimitives.ReadUInt16BigEndian(segment[6..]) == 0)
        {
            return;
        }
        BinaryPrimitives.WriteUInt16BigEndian(segment[6..], 0);
        long sum = Sum(0, ip.Slice(12, 8)) + UdpProtocol + segment.Length;
        ushort checksum = (ushort)~Fold(Sum(sum, segment));
        BinaryPrimitives.WriteUInt16BigEndian(segment[6..], checksum == 0 ? (ushort)0xFFFF : checksum);
    }

    private static int HeaderLength(ReadOnlySpan<byte> ip) => (ip[0] & 0x0F) * 4;

    // RFC 1071: the 16-bit ones' complement sum, an odd last byte padded with zero.
    private static long Sum(long sum, ReadOnlySpan<byte> data)
    {
        int i = 0;
        for (; i + 1 < data.Length; i += 2)
        {
            sum += BinaryPrimitives.ReadUInt16BigEndian(data[i..]);
        }
        if (i < data.Length)
        {
            sum += data[i] << 8;
        }
        return sum;
    }

    private static int Fold(long sum)
    {
        while (sum >> 16 != 0)
        {
            sum = (sum & 0xFFFF) + (sum >> 16);
        }
        return (int)sum;
    }
}
