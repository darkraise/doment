using System.Buffers.Binary;
using Doment.Protocol.Media;

namespace Doment.Protocol.Tests;

public sealed class MediaWriterTests
{
    private static readonly byte[] Bitmap = [0xDF, 0x03];
    private static readonly short[] Deltas = [10, 20, -3, 0, 7, 15, 1, 2, 3];
    private static readonly StreamParameters Parameters = new(120, 60, 64, 64, 8000, 9000, true);

    public static TheoryData<string> Messages =>
        [
            "Control",
            "Media",
            "Timing",
            "Probe",
            "ProbeReply",
            "Feedback",
            "Recover",
            "Keepalive",
            "StreamRequest",
            "StreamAccept",
            "StreamBusy",
            "StreamEnd",
            "Bye",
        ];

    [Theory]
    [MemberData(nameof(Messages))]
    public void RoundTrips(string name)
    {
        var d = new byte[MediaLimits.MaxPlaintext];
        int length = Write(name, d);

        Assert.Equal(MediaRejection.None, MediaParser.Parse(d.AsSpan(0, length), out MediaMessage m));

        switch (name)
        {
            case "Control":
                Assert.Equal(12, length);
                Assert.Equal(MediaType.Control, m.Type);
                Assert.Equal(9u, m.Sequence);
                Assert.Equal(8u, m.Ack);
                Assert.True(m.Records.IsEmpty);
                break;
            case "Media":
                Assert.Equal(1168, length);
                Assert.Equal(MediaType.Media, m.Type);
                Assert.Equal(7u, m.Frame);
                Assert.Equal(1, m.Block);
                Assert.Equal(2, m.Blocks);
                Assert.Equal(3, m.Shard);
                Assert.Equal(4, m.DataShards);
                Assert.Equal(2, m.ParityShards);
                Assert.True(m.Key);
                Assert.False(m.Recovery);
                Assert.Equal(7u, m.Reference);
                Assert.Equal(9000u, m.FrameBytes);
                Assert.True(m.Payload.SequenceEqual(Shard()));
                break;
            case "Timing":
                Assert.Equal(33, length);
                Assert.Equal(MediaType.Timing, m.Type);
                Assert.Equal(11u, m.Frame);
                Assert.Equal(TimingOutcome.RingDrop, m.Outcome);
                Assert.Equal(-5, m.CaptureNs);
                Assert.Equal(6, m.EncodedNs);
                Assert.Equal(7, m.SentNs);
                break;
            case "Probe":
                Assert.Equal(16, length);
                Assert.Equal(MediaType.Probe, m.Type);
                Assert.Equal(7u, m.Sequence);
                Assert.Equal(1000, m.T1);
                break;
            case "ProbeReply":
                Assert.Equal(32, length);
                Assert.Equal(MediaType.ProbeReply, m.Type);
                Assert.Equal(7u, m.Sequence);
                Assert.Equal(1000, m.T1);
                Assert.Equal(2000, m.T2);
                Assert.Equal(3000, m.T3);
                break;
            case "Feedback":
                Assert.Equal(MediaType.Feedback, m.Type);
                Assert.Equal(1000ul, m.FirstPacket);
                Assert.Equal(10, m.Count);
                Assert.Equal(Bitmap, m.Received.ToArray());
                Assert.Equal(123_456_789, m.BaseArrivalNs);
                Assert.Equal(2 * Deltas.Length, m.Deltas.Length);
                for (int i = 0; i < Deltas.Length; i++)
                {
                    Assert.Equal(Deltas[i], BinaryPrimitives.ReadInt16BigEndian(m.Deltas[(2 * i)..]));
                }
                Assert.Equal(0xFFFFFFFFu, m.NewestDecoded);
                break;
            case "Recover":
                Assert.Equal(16, length);
                Assert.Equal(MediaType.Recover, m.Type);
                Assert.Equal(5u, m.FirstUndecodable);
                Assert.Equal(4u, m.NewestDecoded);
                Assert.Equal(5u, m.NewestDeclared);
                break;
            case "Keepalive":
                Assert.Equal(4, length);
                Assert.Equal(MediaType.Keepalive, m.Type);
                break;
            default:
                Assert.Equal(MediaType.Control, m.Type);
                var reader = new RecordReader(m.Records);
                Assert.Equal(MediaRejection.None, reader.Next(out ControlRecord record, out bool done));
                Assert.False(done);
                Assert.Equal(Enum.Parse<RecordKind>(name), record.Kind);
                AssertRecord(name, record);
                Assert.Equal(MediaRejection.None, reader.Next(out _, out done));
                Assert.True(done);
                break;
        }
    }

    [Fact]
    public void FramerSplitsAndJoins()
    {
        byte[][] records = [Filled(1, 1), Filled(600, 2), Filled(1200, 3)];
        byte[] stream = Framed(records);

        // One byte at a time.
        AssertFramed(records, stream, [.. Enumerable.Repeat(1, stream.Length)]);
        // In one push.
        AssertFramed(records, stream, [stream.Length]);
        // Cut at every offset into two pushes.
        for (int cut = 1; cut < stream.Length; cut++)
        {
            AssertFramed(records, stream, [cut, stream.Length - cut]);
        }
    }

    [Fact]
    public void FramerMakesRoomForAPushAfterATake()
    {
        var framer = new LengthPrefixFramer(2 + 1200);
        var record = new byte[1200];
        byte[][] records = [Filled(600, 1), Filled(598, 2), Filled(600, 3)];

        Assert.Equal(FramerStatus.Ok, framer.Push(Framed([records[0], records[1]]), out int consumed));
        Assert.Equal(1202, consumed);
        Assert.Equal(FramerStatus.Ok, framer.Push(Framed([records[2]]), out consumed));
        Assert.Equal(0, consumed);

        Assert.True(framer.TryTake(record, out int length));
        Assert.Equal(records[0], record[..length]);
        Assert.Equal(FramerStatus.Ok, framer.Push(Framed([records[2]]), out consumed));
        Assert.Equal(602, consumed);
        Assert.True(framer.TryTake(record, out length));
        Assert.Equal(records[1], record[..length]);
        Assert.True(framer.TryTake(record, out length));
        Assert.Equal(records[2], record[..length]);
        Assert.False(framer.TryTake(record, out _));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1201)]
    public void FramerRejectsBadPrefix(int prefix)
    {
        var framer = new LengthPrefixFramer(2 + 1200);
        byte[] bytes = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, (ushort)prefix);

        Assert.Equal(FramerStatus.Malformed, framer.Push(bytes, out _));
        Assert.Equal(FramerStatus.Malformed, framer.Push(Framed([Filled(10, 1)]), out int consumed));
        Assert.Equal(0, consumed);
        Assert.Equal(FramerStatus.Malformed, framer.Push([1], out consumed));
        Assert.Equal(0, consumed);
        Assert.False(framer.TryTake(new byte[1200], out _));
    }

    private static void AssertFramed(byte[][] records, byte[] stream, int[] pushes)
    {
        var framer = new LengthPrefixFramer(2 + 1200);
        var record = new byte[1200];
        var taken = new List<byte[]>();
        int at = 0;
        foreach (int push in pushes)
        {
            ReadOnlySpan<byte> rest = stream.AsSpan(at, push);
            while (!rest.IsEmpty)
            {
                Assert.Equal(FramerStatus.Ok, framer.Push(rest, out int consumed));
                rest = rest[consumed..];
                while (framer.TryTake(record, out int length))
                {
                    taken.Add(record[..length]);
                }
            }
            at += push;
        }
        Assert.Equal(records.Length, taken.Count);
        for (int i = 0; i < records.Length; i++)
        {
            Assert.Equal(records[i], taken[i]);
        }
    }

    private static byte[] Framed(byte[][] records)
    {
        var stream = new List<byte>();
        var prefix = new byte[2];
        foreach (byte[] record in records)
        {
            Assert.Equal(2, LengthPrefixFramer.WritePrefix(prefix, record.Length));
            stream.AddRange(prefix);
            stream.AddRange(record);
        }
        return [.. stream];
    }

    private static byte[] Filled(int length, byte seed)
    {
        var bytes = new byte[length];
        for (int i = 0; i < length; i++)
        {
            bytes[i] = (byte)(seed + i * 13);
        }
        return bytes;
    }

    private static byte[] Shard() => Filled(1144, 5);

    private static int Write(string name, Span<byte> d)
    {
        switch (name)
        {
            case "Control":
                return MediaWriter.WriteControlHead(d, 9, 8);
            case "Media":
                int head = MediaWriter.WriteMediaHead(d, 7, 1, 2, 3, 4, 2, true, false, 7, 9000, 1144);
                Assert.Equal(24, head);
                Shard().CopyTo(d[head..]);
                return head + 1144;
            case "Timing":
                return MediaWriter.WriteTiming(d, 11, TimingOutcome.RingDrop, -5, 6, 7);
            case "Probe":
                return MediaWriter.WriteProbe(d, 7, 1000);
            case "ProbeReply":
                return MediaWriter.WriteProbeReply(d, 7, 1000, 2000, 3000);
            case "Feedback":
                return MediaWriter.WriteFeedback(d, 1000, 10, Bitmap, 123_456_789, Deltas, 0xFFFFFFFF);
            case "Recover":
                return MediaWriter.WriteRecover(d, 5, 4, 5);
            case "Keepalive":
                return MediaWriter.WriteKeepalive(d);
            default:
                int length = MediaWriter.WriteControlHead(d, 3, 2);
                return length
                    + name switch
                    {
                        "StreamRequest" => MediaWriter.WriteRecord(d[length..], RecordKind.StreamRequest, Parameters),
                        "StreamAccept" => MediaWriter.WriteRecord(d[length..], RecordKind.StreamAccept, Parameters),
                        "StreamBusy" => MediaWriter.WriteRecord(d[length..], RecordKind.StreamBusy, BusyReason.OutOfRange),
                        "StreamEnd" => MediaWriter.WriteRecord(
                            d[length..],
                            RecordKind.StreamEnd,
                            120,
                            1,
                            2,
                            3,
                            EndReason.ControlTimeout
                        ),
                        _ => MediaWriter.WriteRecord(d[length..], RecordKind.Bye),
                    };
        }
    }

    private static void AssertRecord(string name, ControlRecord record)
    {
        switch (name)
        {
            case "StreamRequest":
            case "StreamAccept":
                Assert.Equal(Parameters, record.Parameters);
                break;
            case "StreamBusy":
                Assert.Equal(BusyReason.OutOfRange, record.Busy);
                break;
            case "StreamEnd":
                Assert.Equal(120u, record.FramesSent);
                Assert.Equal(1u, record.RingDrops);
                Assert.Equal(2u, record.EncodeFailures);
                Assert.Equal(3u, record.CongestionSkips);
                Assert.Equal(EndReason.ControlTimeout, record.End);
                break;
        }
    }
}
