using Doment.Protocol.Media;

namespace Doment.Protocol.Tests;

/// <summary>
/// Acceptance tests of the measurement harness spec for the wire format's three measurement message types (A10).
/// Wire format 0 is retired, so the statement is held against the media format's Timing (44), Probe (45) and
/// ProbeReply (46) (media transport spec, A2 and A3). The expected bytes are written from that spec's section 2,
/// never through the writer.
/// </summary>
public sealed class MeasurementHarnessAcceptance
{
    private static byte[] Header(byte type, int total)
    {
        var bytes = new byte[total];
        bytes[0] = 0x44;
        bytes[1] = 0x4D;
        bytes[2] = 1;
        bytes[3] = type;
        return bytes;
    }

    private static void U32(byte[] bytes, int at, uint value)
    {
        for (int i = 0; i < 4; i++)
        {
            bytes[at + i] = (byte)(value >> (24 - 8 * i));
        }
    }

    private static void I64(byte[] bytes, int at, long value)
    {
        for (int i = 0; i < 8; i++)
        {
            bytes[at + i] = (byte)(value >> (56 - 8 * i));
        }
    }

    private static byte[] Timing(uint frame, byte outcome, long capture, long encoded, long sent)
    {
        byte[] d = Header(44, 33);
        U32(d, 4, frame);
        d[8] = outcome;
        I64(d, 9, capture);
        I64(d, 17, encoded);
        I64(d, 25, sent);
        return d;
    }

    private static byte[] Probe(uint sequence, long t1)
    {
        byte[] d = Header(45, 16);
        U32(d, 4, sequence);
        I64(d, 8, t1);
        return d;
    }

    private static byte[] ProbeReply(uint sequence, long t1, long t2, long t3)
    {
        byte[] d = Header(46, 32);
        U32(d, 4, sequence);
        I64(d, 8, t1);
        I64(d, 16, t2);
        I64(d, 24, t3);
        return d;
    }

    [Fact]
    public void a10_a_timing_round_trips_through_its_writer_and_the_parser()
    {
        var buffer = new byte[64];
        int length = MediaWriter.WriteTiming(
            buffer,
            frame: 77,
            TimingOutcome.Sent,
            captureNs: 1_000_000_001L,
            encodedNs: 1_004_000_002L,
            sentNs: 1_005_000_003L
        );

        Assert.Equal(33, length);
        Assert.Equal(Timing(77, 0, 1_000_000_001L, 1_004_000_002L, 1_005_000_003L), buffer[..length]);
        Assert.Equal(MediaRejection.None, MediaParser.Parse(buffer.AsSpan(0, length), out MediaMessage message));
        Assert.Equal(MediaType.Timing, message.Type);
        Assert.Equal(77u, message.Frame);
        Assert.Equal(TimingOutcome.Sent, message.Outcome);
        Assert.Equal(1_000_000_001L, message.CaptureNs);
        Assert.Equal(1_004_000_002L, message.EncodedNs);
        Assert.Equal(1_005_000_003L, message.SentNs);
    }

    [Fact]
    public void a10_a_probe_round_trips_through_its_writer_and_the_parser()
    {
        var buffer = new byte[64];
        int length = MediaWriter.WriteProbe(buffer, sequence: 9, t1: 123_456_789_012L);

        Assert.Equal(16, length);
        Assert.Equal(Probe(9, 123_456_789_012L), buffer[..length]);
        Assert.Equal(MediaRejection.None, MediaParser.Parse(buffer.AsSpan(0, length), out MediaMessage message));
        Assert.Equal(MediaType.Probe, message.Type);
        Assert.Equal(9u, message.Sequence);
        Assert.Equal(123_456_789_012L, message.T1);
    }

    [Fact]
    public void a10_a_probe_reply_round_trips_through_its_writer_and_the_parser()
    {
        var buffer = new byte[64];
        int length = MediaWriter.WriteProbeReply(buffer, sequence: 4, t1: 10L, t2: 20L, t3: 30L);

        Assert.Equal(32, length);
        Assert.Equal(ProbeReply(4, 10, 20, 30), buffer[..length]);
        Assert.Equal(MediaRejection.None, MediaParser.Parse(buffer.AsSpan(0, length), out MediaMessage message));
        Assert.Equal(MediaType.ProbeReply, message.Type);
        Assert.Equal(4u, message.Sequence);
        Assert.Equal(10L, message.T1);
        Assert.Equal(20L, message.T2);
        Assert.Equal(30L, message.T3);
    }

    [Fact]
    public void a10_the_parser_accepts_hand_built_timing_probe_and_probe_reply_datagrams()
    {
        Assert.Equal(MediaRejection.None, MediaParser.Parse(Timing(0, 2, 1, 2, 3), out MediaMessage timing));
        Assert.Equal(MediaType.Timing, timing.Type);
        Assert.Equal(TimingOutcome.RingDrop, timing.Outcome);
        Assert.Equal(MediaRejection.None, MediaParser.Parse(Probe(0, 1), out MediaMessage probe));
        Assert.Equal(MediaType.Probe, probe.Type);
        Assert.Equal(MediaRejection.None, MediaParser.Parse(ProbeReply(0, 1, 2, 3), out MediaMessage reply));
        Assert.Equal(MediaType.ProbeReply, reply.Type);
    }

    public static TheoryData<string, byte, int> Lengths =>
        new()
        {
            { "timing", 44, 33 },
            { "probe", 45, 16 },
            { "probe reply", 46, 32 },
        };

    [Theory]
    [MemberData(nameof(Lengths))]
    public void a10_each_one_byte_shorter_or_longer_is_rejected_as_length(string name, byte type, int total)
    {
        foreach (int length in new[] { total - 1, total + 1 })
        {
            byte[] datagram = Header(type, length);

            MediaRejection rejection = MediaParser.Parse(datagram, out MediaMessage message);

            Assert.True(rejection == MediaRejection.Length, $"{name} of {length} bytes: {rejection}");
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
        var typesSeen = new HashSet<MediaType>();
        for (int i = 0; i < 100_000; i++)
        {
            int length = random.Next(0, 1301);
            Span<byte> datagram = buffer.AsSpan(0, length);
            random.NextBytes(datagram);
            // Half of them carry a valid magic and version and a type from 41 to 50, so the bodies are reached.
            if (i % 2 == 0 && length >= 4)
            {
                datagram[0] = 0x44;
                datagram[1] = 0x4D;
                datagram[2] = 1;
                datagram[3] = (byte)random.Next(41, 51);
                if (length >= 8 && random.Next(0, 3) == 0)
                {
                    // A length that fits a type, so the fixed-size bodies are parsed too.
                    int[] fits = [4, 12, 16, 32, 33];
                    datagram = buffer.AsSpan(0, fits[random.Next(fits.Length)]);
                    // A Timing's outcome is in range in one of two, so some reach the length rule and pass it.
                    if (datagram.Length > 8 && random.Next(0, 2) == 0)
                    {
                        datagram[8] = (byte)random.Next(0, 4);
                    }
                }
            }

            MediaRejection rejection;
            MediaType type = default;
            try
            {
                rejection = MediaParser.Parse(buffer.AsSpan(0, datagram.Length), out MediaMessage message);
                type = message.Type;
            }
            catch (Exception e)
            {
                throw new InvalidOperationException($"datagram {i} of {datagram.Length} bytes threw", e);
            }

            if (rejection == MediaRejection.None)
            {
                messages++;
                Assert.InRange((int)type, 42, 49);
                typesSeen.Add(type);
            }
        }

        Assert.True(messages > 0, "no random datagram parsed as a message");
        Assert.Contains(MediaType.Timing, typesSeen);
        Assert.Contains(MediaType.Probe, typesSeen);
        Assert.Contains(MediaType.ProbeReply, typesSeen);
    }
}
