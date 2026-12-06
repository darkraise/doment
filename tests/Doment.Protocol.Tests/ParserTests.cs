using System.Buffers.Binary;
using Doment.Protocol.Media;
using Doment.Protocol.Skeleton;

namespace Doment.Protocol.Tests;

public sealed class ParserTests
{
    private const uint Session = 7;

    public static TheoryData<string, Rejection, string> RejectionCases =>
        new()
        {
            { "seven bytes", Rejection.Short, "short" },
            { "wrong magic", Rejection.Magic, "magic" },
            { "version 1", Rejection.Version, "version" },
            { "type 11", Rejection.Type, "type" },
            { "Bye of 9 bytes", Rejection.Length, "length" },
            { "Fragment of 19 bytes", Rejection.Length, "length" },
            { "datagram of 1201 bytes", Rejection.Length, "length" },
            { "Accept with fps 121", Rejection.AcceptBounds, "accept-bounds" },
            { "Busy reason 4", Rejection.BusyReason, "busy-reason" },
            { "End reason 0", Rejection.EndReason, "end-reason" },
            { "End reason 5", Rejection.EndReason, "end-reason" },
            { "frame length 0", Rejection.FragmentLength, "fragment-length" },
            { "frame length 262145", Rejection.FragmentLength, "fragment-length" },
            { "length 2361 with count 2", Rejection.FragmentCount, "fragment-count" },
            { "index equal to count", Rejection.FragmentIndex, "fragment-index" },
            { "last fragment one byte short", Rejection.FragmentPayload, "fragment-payload" },
        };

    [Theory]
    [MemberData(nameof(RejectionCases))]
    public void EachRejectionHasItsIdentifier(string datagram, Rejection expected, string identifier)
    {
        byte[] bytes = Datagram(datagram);

        Rejection actual = SkeletonParser.Parse(bytes, out _);

        Assert.Equal(expected, actual);
        Assert.Equal(identifier, actual.Identifier());
    }

    [Theory]
    [InlineData(5u, (ushort)121, (ushort)64, (ushort)64)]
    [InlineData(5u, (ushort)60, (ushort)257, (ushort)1)]
    [InlineData(0u, (ushort)60, (ushort)64, (ushort)64)]
    public void HelloOutOfBoundsStillParses(uint frames, ushort fps, ushort width, ushort height)
    {
        var buffer = new byte[18];
        SkeletonWriter.WriteHello(buffer, Session, new(frames, fps, width, height));

        Rejection actual = SkeletonParser.Parse(buffer, out var message);

        Assert.Equal(Rejection.None, actual);
        Assert.Equal(MessageType.Hello, message.Type);
        Assert.False(message.Parameters.InBounds);
    }

    [Theory]
    [InlineData(MessageType.Timing, 36)]
    [InlineData(MessageType.Probe, 20)]
    [InlineData(MessageType.ProbeReply, 36)]
    public void NewTypesWrongLength(MessageType type, int total)
    {
        var buffer = new byte[64];
        SkeletonWriter.WriteBye(buffer, Session);
        buffer[3] = (byte)type;

        Assert.Equal(Rejection.Length, SkeletonParser.Parse(buffer.AsSpan(0, total - 1), out _));
        Assert.Equal(Rejection.Length, SkeletonParser.Parse(buffer.AsSpan(0, total + 1), out _));
        Assert.Equal(Rejection.None, SkeletonParser.Parse(buffer.AsSpan(0, total), out var message));
        Assert.Equal(type, message.Type);

        buffer[3] = 11;
        Assert.Equal(Rejection.Type, SkeletonParser.Parse(buffer.AsSpan(0, total), out _));
    }

    [Fact]
    public void RandomBytesNeverThrow()
    {
        var random = new Random(20261127);
        var buffer = new byte[1300];
        int parsed = 0;
        for (int i = 0; i < 100_000; i++)
        {
            int length = random.Next(0, 1301);
            Span<byte> datagram = buffer.AsSpan(0, length);
            random.NextBytes(datagram);
            if (length >= 4 && (i & 1) == 0)
            {
                datagram[0] = 0x44;
                datagram[1] = 0x4D;
                datagram[2] = 0;
                datagram[3] = (byte)random.Next(1, 8);
            }

            Rejection r = SkeletonParser.Parse(datagram, out _);

            Assert.True(Enum.IsDefined(r), $"datagram {i} returned {(int)r}");
            if (r == Rejection.None)
            {
                parsed++;
            }
        }

        Assert.True(parsed > 0, "no random datagram parsed; the prefixed half never reached a type's body");
    }

    [Fact]
    public void ClientOnlyIdentifiersAreSpelled()
    {
        Assert.Equal("frame-size", Rejection.FrameSize.Identifier());
        Assert.Equal("frame-number", Rejection.FrameNumber.Identifier());
        Assert.Equal("accept-mismatch", Rejection.AcceptMismatch.Identifier());
    }

    private static byte[] Datagram(string name)
    {
        var buffer = new byte[SkeletonLimits.MaxDatagram + 1];
        switch (name)
        {
            case "seven bytes":
                SkeletonWriter.WriteBye(buffer, Session);
                return buffer[..7];
            case "wrong magic":
                SkeletonWriter.WriteBye(buffer, Session);
                buffer[1] = 0x4E;
                return buffer[..8];
            case "version 1":
                SkeletonWriter.WriteBye(buffer, Session);
                buffer[2] = 1;
                return buffer[..8];
            case "type 11":
                SkeletonWriter.WriteBye(buffer, Session);
                buffer[3] = 11;
                return buffer[..8];
            case "Bye of 9 bytes":
                SkeletonWriter.WriteBye(buffer, Session);
                return buffer[..9];
            case "Fragment of 19 bytes":
                SkeletonWriter.WriteFragment(buffer, Session, 0, 1, 0, 1, new byte[1]);
                return buffer[..19];
            case "datagram of 1201 bytes":
                SkeletonWriter.WriteFragment(buffer, Session, 0, 1180, 0, 1, new byte[1180]);
                return buffer[..1201];
            case "Accept with fps 121":
                return buffer[..SkeletonWriter.WriteAccept(buffer, Session, new(5, 121, 64, 64))];
            case "Busy reason 4":
                return buffer[..SkeletonWriter.WriteBusy(buffer, Session, (BusyReason)4)];
            case "End reason 0":
                return buffer[..SkeletonWriter.WriteEnd(buffer, Session, 1, 0, 0, 0)];
            case "End reason 5":
                return buffer[..SkeletonWriter.WriteEnd(buffer, Session, 1, 0, 0, (EndReason)5)];
            case "frame length 0":
                return buffer[..SkeletonWriter.WriteFragment(buffer, Session, 0, 0, 0, 1, [])];
            case "frame length 262145":
                return buffer[..SkeletonWriter.WriteFragment(buffer, Session, 0, 262_145, 0, 223, new byte[1180])];
            case "length 2361 with count 2":
                return buffer[..SkeletonWriter.WriteFragment(buffer, Session, 0, 2361, 0, 2, new byte[1180])];
            case "index equal to count":
                return buffer[..SkeletonWriter.WriteFragment(buffer, Session, 0, 2361, 3, 3, new byte[1])];
            case "last fragment one byte short":
                return buffer[..SkeletonWriter.WriteFragment(buffer, Session, 0, 2361, 2, 3, [])];
            default:
                throw new ArgumentOutOfRangeException(nameof(name), name, null);
        }
    }

    [Fact]
    public void LengthBoundaryOfAValidFragmentParses()
    {
        var buffer = new byte[SkeletonLimits.MaxDatagram];
        int n = SkeletonWriter.WriteFragment(buffer, Session, 9, 2361, 2, 3, new byte[1]);

        Assert.Equal(Rejection.None, SkeletonParser.Parse(buffer.AsSpan(0, n), out var message));
        Assert.Equal(1, message.Payload.Length);
        Assert.Equal(2361u, BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(12)));
    }
}
