using System.Buffers.Binary;
using System.Net;

namespace Doment.Bench.Tests;

public sealed class PacketTests
{
    [Theory]
    [InlineData("udp", true, false, 40000, 4000)]
    [InlineData("tcp", false, false, 0, 0)]
    [InlineData("icmp", false, false, 0, 0)]
    [InlineData("first fragment", true, true, 40000, 4000)]
    [InlineData("later fragment", true, true, 0, 0)]
    public void ParsesUdpAndRejectsOthers(string kind, bool udp, bool fragment, int sourcePort, int destinationPort)
    {
        byte[] packet = kind switch
        {
            "udp" => Udp("192.168.1.2", 40000, "203.0.113.20", 4000, [1, 2, 3]),
            "tcp" => Ipv4(6, "192.168.1.2", "203.0.113.20", new byte[20], 0),
            "icmp" => Ipv4(1, "192.168.1.2", "203.0.113.20", [8, 0, 0, 0, 0, 1, 0, 1], 0),
            "first fragment" => WithFragment(Udp("192.168.1.2", 40000, "203.0.113.20", 4000, new byte[16]), 0x2000),
            _ => WithFragment(Udp("192.168.1.2", 40000, "203.0.113.20", 4000, new byte[16]), 0x0002),
        };

        var view = Packet.Parse(packet);

        Assert.Equal(udp, view.IsUdp);
        Assert.Equal(fragment, view.IsFragment);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("192.168.1.2"), sourcePort), view.Source);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("203.0.113.20"), destinationPort), view.Destination);
        Assert.Equal(packet.Length, view.Length);
    }

    [Fact]
    public void RewriteKeepsChecksumsValid()
    {
        byte[] packet = Udp("192.168.1.2", 40000, "203.0.113.20", 4000, [9, 8, 7, 6, 5]);
        Assert.True(ChecksumsValid(packet));
        var outside = new IPEndPoint(IPAddress.Parse("203.0.113.10"), 40001);
        var inside = new IPEndPoint(IPAddress.Parse("10.0.0.7"), 5000);

        Packet.RewriteSource(packet, outside);
        Assert.True(ChecksumsValid(packet));
        Packet.RewriteDestination(packet, inside);

        Assert.True(ChecksumsValid(packet));
        var view = Packet.Parse(packet);
        Assert.Equal(outside, view.Source);
        Assert.Equal(inside, view.Destination);
    }

    [Fact]
    public void RewriteKeepsAZeroUdpChecksumZero()
    {
        byte[] packet = Udp("192.168.1.2", 40000, "203.0.113.20", 4000, [1]);
        packet[26] = 0;
        packet[27] = 0;

        Packet.RewriteSource(packet, new IPEndPoint(IPAddress.Parse("203.0.113.10"), 40001));

        Assert.Equal(0, BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(26)));
        Assert.Equal(0xFFFF, Sum(packet.AsSpan(0, 20)));
    }

    internal static byte[] Udp(string source, int sourcePort, string destination, int destinationPort, byte[] payload)
    {
        var segment = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt16BigEndian(segment, (ushort)sourcePort);
        BinaryPrimitives.WriteUInt16BigEndian(segment.AsSpan(2), (ushort)destinationPort);
        BinaryPrimitives.WriteUInt16BigEndian(segment.AsSpan(4), (ushort)segment.Length);
        payload.CopyTo(segment, 8);
        byte[] packet = Ipv4(17, source, destination, segment, 0);
        ushort sum = (ushort)~Sum(Pseudo(packet));
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(26), sum == 0 ? (ushort)0xFFFF : sum);
        return packet;
    }

    private static byte[] Ipv4(byte protocol, string source, string destination, byte[] body, ushort fragment)
    {
        var packet = new byte[20 + body.Length];
        packet[0] = 0x45;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)packet.Length);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(6), fragment);
        packet[8] = 64;
        packet[9] = protocol;
        IPAddress.Parse(source).GetAddressBytes().CopyTo(packet, 12);
        IPAddress.Parse(destination).GetAddressBytes().CopyTo(packet, 16);
        body.CopyTo(packet, 20);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(10), (ushort)~Sum(packet.AsSpan(0, 20)));
        return packet;
    }

    private static byte[] WithFragment(byte[] packet, ushort fragment)
    {
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(6), fragment);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(10), 0);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(10), (ushort)~Sum(packet.AsSpan(0, 20)));
        return packet;
    }

    private static bool ChecksumsValid(byte[] packet) => Sum(packet.AsSpan(0, 20)) == 0xFFFF && Sum(Pseudo(packet)) == 0xFFFF;

    // The UDP pseudo-header (addresses, protocol, length) followed by the UDP segment.
    private static byte[] Pseudo(byte[] packet)
    {
        int length = packet.Length - 20;
        var pseudo = new byte[12 + length];
        packet.AsSpan(12, 8).CopyTo(pseudo);
        pseudo[9] = 17;
        BinaryPrimitives.WriteUInt16BigEndian(pseudo.AsSpan(10), (ushort)length);
        packet.AsSpan(20).CopyTo(pseudo.AsSpan(12));
        return pseudo;
    }

    private static int Sum(ReadOnlySpan<byte> data)
    {
        long sum = 0;
        for (int i = 0; i + 1 < data.Length; i += 2)
        {
            sum += BinaryPrimitives.ReadUInt16BigEndian(data[i..]);
        }
        if (data.Length % 2 == 1)
        {
            sum += data[^1] << 8;
        }
        while (sum >> 16 != 0)
        {
            sum = (sum & 0xFFFF) + (sum >> 16);
        }
        return (int)sum;
    }
}
