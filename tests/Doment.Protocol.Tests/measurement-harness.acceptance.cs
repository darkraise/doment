using Doment.Protocol.Skeleton;

namespace Doment.Protocol.Tests;

/// <summary>
/// Acceptance tests of the measurement harness spec for the wire format's three new message types (A10). The
/// expected bytes are written from section 6's table, never through the writer.
/// </summary>
public sealed class MeasurementHarnessAcceptance
{
    private const uint Session = 0xAABBCCDD;

    private static byte[] Header(byte type, int total)
    {
        var bytes = new byte[total];
        bytes[0] = 0x44;
        bytes[1] = 0x4D;
        bytes[2] = 0;
        bytes[3] = type;
        U32(bytes, 4, Session);
        return bytes;
    }

    private static void U32(byte[] bytes, int at, uint value)
    {
        for (int i = 0; i < 4; i++)
        {
            bytes[at + i] = (byte)(value >> (24 - 8 * i));
        }
    }

    private static void U64(byte[] bytes, int at, ulong value)
    {
        for (int i = 0; i < 8; i++)
        {
            bytes[at + i] = (byte)(value >> (56 - 8 * i));
        }
    }

    private static byte[] Timing(uint frame, ulong capture, ulong encoded, ulong sent)
    {
        byte[] d = Header(8, 36);
        U32(d, 8, frame);
        U64(d, 12, capture);
        U64(d, 20, encoded);
        U64(d, 28, sent);
        return d;
    }

    private static byte[] Probe(uint sequence, ulong t1)
    {
        byte[] d = Header(9, 20);
        U32(d, 8, sequence);
        U64(d, 12, t1);
        return d;
    }

    private static byte[] ProbeReply(uint sequence, ulong t1, ulong t2, ulong t3)
    {
        byte[] d = Header(10, 36);
        U32(d, 8, sequence);
        U64(d, 12, t1);
        U64(d, 20, t2);
        U64(d, 28, t3);
        return d;
    }

    [Fact]
    public void a10_a_timing_round_trips_through_its_writer_and_the_parser()
    {
        var buffer = new byte[64];
        int length = SkeletonWriter.WriteTiming(
            buffer,
            Session,
            frameNumber: 77,
            captureNs: 1_000_000_001UL,
            encodedNs: 1_004_000_002UL,
            sentNs: 1_005_000_003UL
        );

        Assert.Equal(36, length);
        Assert.Equal(Timing(77, 1_000_000_001UL, 1_004_000_002UL, 1_005_000_003UL), buffer[..length]);
        Assert.Equal(Rejection.None, SkeletonParser.Parse(buffer.AsSpan(0, length), out SkeletonMessage message));
        Assert.Equal(MessageType.Timing, message.Type);
        Assert.Equal(Session, message.Session);
        Assert.Equal(77u, message.FrameNumber);
        Assert.Equal(1_000_000_001UL, message.CaptureNs);
        Assert.Equal(1_004_000_002UL, message.EncodedNs);
        Assert.Equal(1_005_000_003UL, message.SentNs);
    }

    [Fact]
    public void a10_a_probe_round_trips_through_its_writer_and_the_parser()
    {
        var buffer = new byte[64];
        int length = SkeletonWriter.WriteProbe(buffer, Session, sequence: 9, t1: 123_456_789_012UL);

        Assert.Equal(20, length);
        Assert.Equal(Probe(9, 123_456_789_012UL), buffer[..length]);
        Assert.Equal(Rejection.None, SkeletonParser.Parse(buffer.AsSpan(0, length), out SkeletonMessage message));
        Assert.Equal(MessageType.Probe, message.Type);
        Assert.Equal(Session, message.Session);
        Assert.Equal(9u, message.ProbeSequence);
        Assert.Equal(123_456_789_012UL, message.T1);
    }

    [Fact]
    public void a10_a_probe_reply_round_trips_through_its_writer_and_the_parser()
    {
        var buffer = new byte[64];
        int length = SkeletonWriter.WriteProbeReply(buffer, Session, sequence: 4, t1: 10UL, t2: 20UL, t3: 30UL);

        Assert.Equal(36, length);
        Assert.Equal(ProbeReply(4, 10, 20, 30), buffer[..length]);
        Assert.Equal(Rejection.None, SkeletonParser.Parse(buffer.AsSpan(0, length), out SkeletonMessage message));
        Assert.Equal(MessageType.ProbeReply, message.Type);
        Assert.Equal(4u, message.ProbeSequence);
        Assert.Equal(10UL, message.T1);
        Assert.Equal(20UL, message.T2);
        Assert.Equal(30UL, message.T3);
    }

    [Fact]
    public void a10_the_parser_accepts_hand_built_timing_probe_and_probe_reply_datagrams()
    {
        Assert.Equal(Rejection.None, SkeletonParser.Parse(Timing(0, 1, 2, 3), out SkeletonMessage timing));
        Assert.Equal(MessageType.Timing, timing.Type);
        Assert.Equal(Rejection.None, SkeletonParser.Parse(Probe(0, 1), out SkeletonMessage probe));
        Assert.Equal(MessageType.Probe, probe.Type);
        Assert.Equal(Rejection.None, SkeletonParser.Parse(ProbeReply(0, 1, 2, 3), out SkeletonMessage reply));
        Assert.Equal(MessageType.ProbeReply, reply.Type);
    }

    public static TheoryData<string, byte, int> Lengths =>
        new()
        {
            { "timing", 8, 36 },
            { "probe", 9, 20 },
            { "probe reply", 10, 36 },
        };

    [Theory]
    [MemberData(nameof(Lengths))]
    public void a10_each_one_byte_shorter_or_longer_is_rejected_as_length(string name, byte type, int total)
    {
        foreach (int length in new[] { total - 1, total + 1 })
        {
            byte[] datagram = Header(type, length);

            Rejection rejection = SkeletonParser.Parse(datagram, out SkeletonMessage message);

            Assert.True(rejection == Rejection.Length, $"{name} of {length} bytes: {rejection}");
            Assert.Equal("length", rejection.Identifier());
            Assert.Equal(default, message.Type);
        }
    }

    [Fact]
    public void a10_100000_datagrams_of_seeded_random_bytes_each_return_a_message_or_a_rejection_without_throwing()
    {
        var random = new Random(20261128);
        var buffer = new byte[1300];
        int messages = 0;
        var typesSeen = new HashSet<MessageType>();
        for (int i = 0; i < 100_000; i++)
        {
            int length = random.Next(0, 1301);
            Span<byte> datagram = buffer.AsSpan(0, length);
            random.NextBytes(datagram);
            // Half of them carry a valid magic and version and a type from 0 to 11, so the bodies are reached.
            if (i % 2 == 0 && length >= 4)
            {
                datagram[0] = 0x44;
                datagram[1] = 0x4D;
                datagram[2] = 0;
                datagram[3] = (byte)random.Next(0, 12);
                if (length >= 8 && random.Next(0, 3) == 0)
                {
                    // A length that fits a type, so the fixed-size bodies are parsed too.
                    int[] fits = [8, 9, 18, 20, 21, 36];
                    datagram = buffer.AsSpan(0, fits[random.Next(fits.Length)]);
                }
            }

            Rejection rejection;
            MessageType type = default;
            try
            {
                rejection = SkeletonParser.Parse(buffer.AsSpan(0, datagram.Length), out SkeletonMessage message);
                type = message.Type;
            }
            catch (Exception e)
            {
                throw new InvalidOperationException($"datagram {i} of {datagram.Length} bytes threw", e);
            }

            if (rejection == Rejection.None)
            {
                messages++;
                Assert.InRange((int)type, 1, 10);
                typesSeen.Add(type);
            }
        }

        Assert.True(messages > 0, "no random datagram parsed as a message");
        Assert.Contains(MessageType.Timing, typesSeen);
        Assert.Contains(MessageType.Probe, typesSeen);
        Assert.Contains(MessageType.ProbeReply, typesSeen);
    }
}
