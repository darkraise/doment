using Doment.Protocol.Media;
using Doment.Protocol.Skeleton;

namespace Doment.Protocol.Tests;

/// <summary>
/// Acceptance tests of the walking skeleton spec for the wire format's parser. Datagrams are built byte by byte from
/// section 4, never through the writer, and expectations are the section's literal identifiers.
/// </summary>
public sealed class WalkingSkeletonAcceptance
{
    private static byte[] Header(byte type, uint session, int total, byte version = 0, byte magic1 = 0x44, byte magic2 = 0x4D)
    {
        var bytes = new byte[total];
        bytes[0] = magic1;
        bytes[1] = magic2;
        bytes[2] = version;
        bytes[3] = type;
        U32(bytes, 4, session);
        return bytes;
    }

    private static void U32(byte[] bytes, int at, uint value)
    {
        bytes[at] = (byte)(value >> 24);
        bytes[at + 1] = (byte)(value >> 16);
        bytes[at + 2] = (byte)(value >> 8);
        bytes[at + 3] = (byte)value;
    }

    private static void U16(byte[] bytes, int at, int value)
    {
        bytes[at] = (byte)(value >> 8);
        bytes[at + 1] = (byte)value;
    }

    private static byte[] Hello(uint frames, int fps, int width, int height, byte type = 1)
    {
        byte[] d = Header(type, 0xAABBCCDD, 18);
        U32(d, 8, frames);
        U16(d, 12, fps);
        U16(d, 14, width);
        U16(d, 16, height);
        return d;
    }

    private static byte[] Fragment(uint number, uint length, int index, int count, int payload)
    {
        byte[] d = Header(4, 0xAABBCCDD, 20 + payload);
        U32(d, 8, number);
        U32(d, 12, length);
        U16(d, 16, index);
        U16(d, 18, count);
        return d;
    }

    private static byte[] Busy(byte reason)
    {
        byte[] d = Header(3, 0xAABBCCDD, 9);
        d[8] = reason;
        return d;
    }

    private static byte[] End(byte reason)
    {
        byte[] d = Header(5, 0xAABBCCDD, 21);
        d[20] = reason;
        return d;
    }

    private static string Reject(byte[] datagram)
    {
        Rejection rejection = SkeletonParser.Parse(datagram, out _);
        return rejection.Identifier();
    }

    public static TheoryData<string, string> ParserCases =>
        new()
        {
            { "short", "short:empty" },
            { "short", "short:seven" },
            { "magic", "magic:first byte" },
            { "magic", "magic:second byte" },
            { "version", "version:1" },
            { "version", "version:255" },
            { "type", "type:0" },
            { "type", "type:11" },
            { "type", "type:255" },
            { "length", "length:bye of 9" },
            { "length", "length:keepalive of 9" },
            { "length", "length:hello of 17" },
            { "length", "length:hello of 19" },
            { "length", "length:accept of 17" },
            { "length", "length:busy of 8" },
            { "length", "length:busy of 10" },
            { "length", "length:end of 20" },
            { "length", "length:end of 22" },
            { "length", "length:fragment of 19" },
            { "length", "length:1201 bytes" },
            { "accept-bounds", "accept-bounds:frames 0" },
            { "accept-bounds", "accept-bounds:frames 432001" },
            { "accept-bounds", "accept-bounds:fps 9" },
            { "accept-bounds", "accept-bounds:fps 121" },
            { "accept-bounds", "accept-bounds:width 0" },
            { "accept-bounds", "accept-bounds:width 257" },
            { "accept-bounds", "accept-bounds:height 0" },
            { "accept-bounds", "accept-bounds:height 257" },
            { "busy-reason", "busy-reason:0" },
            { "busy-reason", "busy-reason:4" },
            { "end-reason", "end-reason:0" },
            { "end-reason", "end-reason:5" },
            { "fragment-length", "fragment-length:above maximum" },
            { "fragment-length", "fragment-length:0" },
            { "fragment-count", "fragment-count:too many" },
            { "fragment-count", "fragment-count:too few" },
            { "fragment-index", "fragment-index:equal to count" },
            { "fragment-index", "fragment-index:65535" },
            { "fragment-payload", "fragment-payload:short payload" },
            { "fragment-payload", "fragment-payload:one byte short" },
            { "fragment-payload", "fragment-payload:last fragment full-size" },
        };

    private static byte[] Build(string name) =>
        name switch
        {
            "short:empty" => [],
            "short:seven" => [0x44, 0x4D, 0, 6, 0, 0, 0],
            "magic:first byte" => Header(6, 1, 8, magic1: 0x45),
            "magic:second byte" => Header(6, 1, 8, magic2: 0x00),
            "version:1" => Header(6, 1, 8, version: 1),
            "version:255" => Header(6, 1, 8, version: 255),
            "type:0" => Header(0, 1, 8),
            "type:11" => Header(11, 1, 8),
            "type:255" => Header(255, 1, 8),
            "length:bye of 9" => Header(6, 1, 9),
            "length:keepalive of 9" => Header(7, 1, 9),
            "length:hello of 17" => Header(1, 1, 17),
            "length:hello of 19" => Header(1, 1, 19),
            "length:accept of 17" => Header(2, 1, 17),
            "length:busy of 8" => Header(3, 1, 8),
            "length:busy of 10" => Header(3, 1, 10),
            "length:end of 20" => Header(5, 1, 20),
            "length:end of 22" => Header(5, 1, 22),
            "length:fragment of 19" => Header(4, 1, 19),
            "length:1201 bytes" => Fragment(0, 2360, 0, 2, 1181),
            "accept-bounds:frames 0" => Hello(0, 60, 64, 64, type: 2),
            "accept-bounds:frames 432001" => Hello(432001, 60, 64, 64, type: 2),
            "accept-bounds:fps 9" => Hello(10, 9, 64, 64, type: 2),
            "accept-bounds:fps 121" => Hello(10, 121, 64, 64, type: 2),
            "accept-bounds:width 0" => Hello(10, 60, 0, 64, type: 2),
            "accept-bounds:width 257" => Hello(10, 60, 257, 64, type: 2),
            "accept-bounds:height 0" => Hello(10, 60, 64, 0, type: 2),
            "accept-bounds:height 257" => Hello(10, 60, 64, 257, type: 2),
            "busy-reason:0" => Busy(0),
            "busy-reason:4" => Busy(4),
            "end-reason:0" => End(0),
            "end-reason:5" => End(5),
            "fragment-length:above maximum" => Fragment(0, 262145, 0, 223, 1180),
            "fragment-length:0" => Fragment(0, 0, 0, 1, 0),
            "fragment-count:too many" => Fragment(0, 2360, 0, 3, 1180),
            "fragment-count:too few" => Fragment(0, 2360, 0, 1, 1180),
            "fragment-index:equal to count" => Fragment(0, 2360, 2, 2, 0),
            "fragment-index:65535" => Fragment(0, 2360, 65535, 2, 0),
            "fragment-payload:short payload" => Fragment(0, 2360, 0, 2, 1000),
            "fragment-payload:one byte short" => Fragment(0, 2360, 1, 2, 1179),
            "fragment-payload:last fragment full-size" => Fragment(0, 2000, 1, 2, 1180),
            _ => throw new ArgumentOutOfRangeException(nameof(name), name, null),
        };

    [Theory]
    [MemberData(nameof(ParserCases))]
    public void a8_parser_rejects_each_identifier_without_throwing(string identifier, string name)
    {
        byte[] datagram = Build(name);

        string actual = Reject(datagram);

        Assert.Equal(identifier, actual);
    }

    [Fact]
    public void a8_parser_accepts_well_formed_datagrams_whatever_a_hello_holds()
    {
        Assert.Equal(Rejection.None, SkeletonParser.Parse(Hello(300, 60, 64, 64), out SkeletonMessage hello));
        Assert.Equal(MessageType.Hello, hello.Type);
        Assert.Equal(0xAABBCCDDu, hello.Session);
        Assert.Equal(new StreamParameters(300, 60, 64, 64), hello.Parameters);

        Assert.Equal(Rejection.None, SkeletonParser.Parse(Hello(0, 9, 257, 0), out SkeletonMessage outOfBounds));
        Assert.Equal(MessageType.Hello, outOfBounds.Type);
        Assert.Equal(new StreamParameters(0, 9, 257, 0), outOfBounds.Parameters);

        Assert.Equal(Rejection.None, SkeletonParser.Parse(Header(6, 7, 8), out SkeletonMessage bye));
        Assert.Equal(MessageType.Bye, bye.Type);
        Assert.Equal(Rejection.None, SkeletonParser.Parse(Header(7, 7, 8), out SkeletonMessage keepalive));
        Assert.Equal(MessageType.Keepalive, keepalive.Type);
        Assert.Equal(Rejection.None, SkeletonParser.Parse(Fragment(5, 2360, 1, 2, 1180), out SkeletonMessage fragment));
        Assert.Equal(MessageType.Fragment, fragment.Type);
        Assert.Equal(1180, fragment.Payload.Length);
        Assert.Equal(Rejection.None, SkeletonParser.Parse(Fragment(5, 2000, 1, 2, 820), out _));
        Assert.Equal(Rejection.None, SkeletonParser.Parse(Fragment(5, 262144, 222, 223, 262144 - (222 * 1180)), out _));
        Assert.Equal(Rejection.None, SkeletonParser.Parse(Fragment(5, 1, 0, 1, 1), out _));
        Assert.Equal(Rejection.None, SkeletonParser.Parse(Busy(3), out SkeletonMessage busy));
        Assert.Equal(BusyReason.CaptureUnavailable, busy.Busy);
        Assert.Equal(Rejection.None, SkeletonParser.Parse(End(4), out SkeletonMessage end));
        Assert.Equal(EndReason.CaptureStalled, end.End);
    }

    [Fact]
    public void a8_one_hundred_thousand_seeded_random_datagrams_each_give_a_message_or_a_rejection()
    {
        var random = new Random(20261127);
        var buffer = new byte[1300];
        int messages = 0;
        int rejections = 0;

        for (int i = 0; i < 100_000; i++)
        {
            int length = random.Next(0, 1301);
            Span<byte> datagram = buffer.AsSpan(0, length);
            random.NextBytes(datagram);
            // Pure random bytes almost never carry the magic; steer a share of them past the first checks.
            if (length >= 8 && i % 2 == 0)
            {
                datagram[0] = 0x44;
                datagram[1] = 0x4D;
                datagram[2] = 0;
                datagram[3] = (byte)random.Next(0, 12);
            }

            Rejection rejection = SkeletonParser.Parse(datagram, out SkeletonMessage message);
            if (rejection == Rejection.None)
            {
                Assert.InRange((int)message.Type, 1, 10);
                messages++;
            }
            else
            {
                Assert.False(string.IsNullOrEmpty(rejection.Identifier()));
                rejections++;
            }
        }

        Assert.Equal(100_000, messages + rejections);
        Assert.True(rejections > 0);
    }
}
