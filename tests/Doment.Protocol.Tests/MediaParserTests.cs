using System.Buffers.Binary;
using Doment.Protocol.Media;

namespace Doment.Protocol.Tests;

public sealed class MediaParserTests
{
    private static readonly byte[] FeedbackBitmap = [0xDF, 0x03];
    private static readonly short[] FeedbackDeltas = [10, 20, -3, 0, 7, 15, 1, 2, 3];

    public static TheoryData<byte> Types => [42, 43, 44, 45, 46, 47, 48, 49];

    [Theory]
    [MemberData(nameof(Types))]
    public void ParsesEveryType(byte type)
    {
        byte[] datagram = WellFormed((MediaType)type);

        Assert.Equal(MediaRejection.None, MediaParser.Parse(datagram, out MediaMessage message));

        Assert.Equal((MediaType)type, message.Type);
        switch ((MediaType)type)
        {
            case MediaType.Control:
                Assert.Equal(9u, message.Sequence);
                Assert.Equal(8u, message.Ack);
                Assert.Equal(new byte[] { 5, 0, 0 }, message.Records.ToArray());
                break;
            case MediaType.Media:
                Assert.Equal(7u, message.Frame);
                Assert.Equal(1, message.Block);
                Assert.Equal(2, message.Blocks);
                Assert.Equal(3, message.Shard);
                Assert.Equal(4, message.DataShards);
                Assert.Equal(2, message.ParityShards);
                Assert.True(message.Key);
                Assert.False(message.Recovery);
                Assert.Equal(7u, message.Reference);
                Assert.Equal(9000u, message.FrameBytes);
                Assert.Equal(1144, message.Payload.Length);
                Assert.True(message.Payload.SequenceEqual(datagram.AsSpan(24)));
                break;
            case MediaType.Timing:
                Assert.Equal(11u, message.Frame);
                Assert.Equal(TimingOutcome.RingDrop, message.Outcome);
                Assert.Equal(-5, message.CaptureNs);
                Assert.Equal(6, message.EncodedNs);
                Assert.Equal(7, message.SentNs);
                break;
            case MediaType.Probe:
                Assert.Equal(7u, message.Sequence);
                Assert.Equal(1000, message.T1);
                break;
            case MediaType.ProbeReply:
                Assert.Equal(7u, message.Sequence);
                Assert.Equal(1000, message.T1);
                Assert.Equal(2000, message.T2);
                Assert.Equal(3000, message.T3);
                break;
            case MediaType.Feedback:
                Assert.Equal(1000ul, message.FirstPacket);
                Assert.Equal(10, message.Count);
                Assert.Equal(FeedbackBitmap, message.Received.ToArray());
                Assert.Equal(123_456_789, message.BaseArrivalNs);
                Assert.Equal(2 * FeedbackDeltas.Length, message.Deltas.Length);
                for (int i = 0; i < FeedbackDeltas.Length; i++)
                {
                    Assert.Equal(FeedbackDeltas[i], BinaryPrimitives.ReadInt16BigEndian(message.Deltas[(2 * i)..]));
                }
                Assert.Equal(0xFFFFFFFFu, message.NewestDecoded);
                break;
            case MediaType.Recover:
                Assert.Equal(5u, message.FirstUndecodable);
                Assert.Equal(4u, message.NewestDecoded);
                Assert.Equal(5u, message.NewestDeclared);
                break;
            case MediaType.Keepalive:
                Assert.Equal(4, datagram.Length);
                break;
            default:
                Assert.Fail($"type {type}");
                break;
        }
    }

    public static TheoryData<string, MediaRejection, string> RejectionCases =>
        new()
        {
            { "3-byte datagram", MediaRejection.Short, "short" },
            { "bad magic", MediaRejection.Magic, "magic" },
            { "wire-format-0 Hello", MediaRejection.Version, "version" },
            { "type 40", MediaRejection.Type, "type" },
            { "type 50", MediaRejection.Type, "type" },
            { "Control of 11 bytes", MediaRejection.Length, "length" },
            { "Media of 23 bytes", MediaRejection.Length, "length" },
            { "Media k 0", MediaRejection.MediaK, "media-k" },
            { "Media k 200 m 56", MediaRejection.MediaShards, "media-shards" },
            { "Media shard 6 of k 4 m 2", MediaRejection.MediaShard, "media-shard" },
            { "Media blocks 0", MediaRejection.MediaBlock, "media-block" },
            { "Media block 2 of 2", MediaRejection.MediaBlock, "media-block" },
            { "Media shard bytes 0", MediaRejection.MediaShardBytes, "media-shard-bytes" },
            { "Media shard bytes 1145", MediaRejection.MediaShardBytes, "media-shard-bytes" },
            { "Media shard bytes 100 with 99", MediaRejection.MediaLength, "media-length" },
            { "Media frame bytes 0", MediaRejection.MediaFrameBytes, "media-frame-bytes" },
            { "Media frame bytes 8388609", MediaRejection.MediaFrameBytes, "media-frame-bytes" },
            { "Media frame bytes 2001 in 1 block of 10-byte shards", MediaRejection.MediaFrameBound, "media-frame-bound" },
            { "Media flag bit 2", MediaRejection.MediaFlags, "media-flags" },
            { "Media key and recovery", MediaRejection.MediaKind, "media-kind" },
            { "Control record past the end", MediaRejection.ControlRecordLength, "control-record-length" },
            { "Control record of 2 bytes", MediaRejection.ControlRecordLength, "control-record-length" },
            { "Control record kind 9", MediaRejection.ControlRecordKind, "control-record-kind" },
            { "Control StreamRequest of 18", MediaRejection.ControlRecordSize, "control-record-size" },
            { "Control StreamAccept of 20", MediaRejection.ControlRecordSize, "control-record-size" },
            { "Control StreamBusy of 0", MediaRejection.ControlRecordSize, "control-record-size" },
            { "Control StreamEnd of 16", MediaRejection.ControlRecordSize, "control-record-size" },
            { "Control Bye of 1", MediaRejection.ControlRecordSize, "control-record-size" },
            { "Control sequence 0 with Bye", MediaRejection.ControlSequence, "control-sequence" },
            { "Feedback of 13 bytes", MediaRejection.Length, "length" },
            { "Feedback count 0", MediaRejection.FeedbackCount, "feedback-count" },
            { "Feedback count 513", MediaRejection.FeedbackCount, "feedback-count" },
            { "Feedback one delta short", MediaRejection.FeedbackDeltas, "feedback-deltas" },
            { "Feedback one delta long", MediaRejection.FeedbackDeltas, "feedback-deltas" },
            { "Timing outcome 4", MediaRejection.TimingOutcome, "timing-outcome" },
            { "Timing short", MediaRejection.Length, "length" },
            { "Timing long", MediaRejection.Length, "length" },
            { "Recover short", MediaRejection.Length, "length" },
            { "Recover long", MediaRejection.Length, "length" },
            { "Probe short", MediaRejection.Length, "length" },
            { "Probe long", MediaRejection.Length, "length" },
            { "ProbeReply short", MediaRejection.Length, "length" },
            { "ProbeReply long", MediaRejection.Length, "length" },
            { "Keepalive long", MediaRejection.Length, "length" },
        };

    [Theory]
    [MemberData(nameof(RejectionCases))]
    public void RejectsEachRule(string datagram, MediaRejection expected, string identifier)
    {
        MediaRejection rejection = MediaParser.Parse(Malformed(datagram), out _);

        Assert.Equal(expected, rejection);
        Assert.Equal(identifier, rejection.Identifier());
    }

    [Fact]
    public void RecordsReadInOrder()
    {
        byte[] datagram = Concat(
            Header(MediaType.Control),
            U32(3),
            U32(2),
            Record(RecordKind.StreamRequest, Concat(U32(120), U16(60), U16(64), U16(64), U32(8000), U32(9000), [1])),
            Record(RecordKind.StreamEnd, Concat(U32(120), U32(1), U32(2), U32(3), [5])),
            Record(RecordKind.Bye, [])
        );

        Assert.Equal(MediaRejection.None, MediaParser.Parse(datagram, out MediaMessage message));
        Assert.Equal(3u, message.Sequence);
        Assert.Equal(2u, message.Ack);
        var reader = new RecordReader(message.Records);

        Assert.Equal(MediaRejection.None, reader.Next(out ControlRecord request, out bool done));
        Assert.False(done);
        Assert.Equal(RecordKind.StreamRequest, request.Kind);
        Assert.Equal(new StreamParameters(120, 60, 64, 64, 8000, 9000, true), request.Parameters);

        Assert.Equal(MediaRejection.None, reader.Next(out ControlRecord end, out done));
        Assert.False(done);
        Assert.Equal(RecordKind.StreamEnd, end.Kind);
        Assert.Equal(120u, end.FramesSent);
        Assert.Equal(1u, end.RingDrops);
        Assert.Equal(2u, end.EncodeFailures);
        Assert.Equal(3u, end.CongestionSkips);
        Assert.Equal(EndReason.ControlTimeout, end.End);

        Assert.Equal(MediaRejection.None, reader.Next(out ControlRecord bye, out done));
        Assert.False(done);
        Assert.Equal(RecordKind.Bye, bye.Kind);

        Assert.Equal(MediaRejection.None, reader.Next(out _, out done));
        Assert.True(done);
        Assert.Equal("control-timeout", EndReason.ControlTimeout.Identifier());
    }

    [Fact]
    public void FuzzNeverThrows()
    {
        var random = new Random(20261206);
        var buffer = new byte[1300];
        for (int i = 0; i < 100_000; i++)
        {
            Span<byte> datagram = buffer.AsSpan(0, random.Next(0, 1301));
            random.NextBytes(datagram);
            if (i % 2 == 0 && datagram.Length >= 4)
            {
                datagram[0] = 0x44;
                datagram[1] = 0x4D;
                datagram[2] = 1;
                datagram[3] = (byte)random.Next(42, 50);
            }

            MediaRejection rejection = MediaParser.Parse(datagram, out _);

            Assert.True(Enum.IsDefined(rejection));
            Assert.False(string.IsNullOrEmpty(rejection.Identifier()));
        }
    }

    private static byte[] WellFormed(MediaType type) =>
        type switch
        {
            MediaType.Control => Concat(Header(type), U32(9), U32(8), Record(RecordKind.Bye, [])),
            MediaType.Media => MediaDatagram(),
            MediaType.Timing => Concat(Header(type), U32(11), [2], I64(-5), I64(6), I64(7)),
            MediaType.Probe => Concat(Header(type), U32(7), I64(1000)),
            MediaType.ProbeReply => Concat(Header(type), U32(7), I64(1000), I64(2000), I64(3000)),
            MediaType.Feedback => FeedbackDatagram(FeedbackDeltas.Length),
            MediaType.Recover => Concat(Header(type), U32(5), U32(4), U32(5)),
            _ => Header(type),
        };

    private static byte[] Malformed(string name) =>
        name switch
        {
            "3-byte datagram" => [0x44, 0x4D, 1],
            "bad magic" => [0x44, 0x4E, 1, 49],
            "wire-format-0 Hello" => Concat([0x44, 0x4D, 0, 1], U32(1), U32(120), U16(60), U16(64), U16(64)),
            "type 40" => Concat(Header((MediaType)40), [1]),
            "type 50" => Header((MediaType)50),
            "Control of 11 bytes" => Concat(Header(MediaType.Control), U32(1), [0, 0, 0]),
            "Media of 23 bytes" => MediaDatagram()[..23],
            "Media k 0" => MediaDatagram(shard: 0, k: 0),
            "Media k 200 m 56" => MediaDatagram(k: 200, m: 56),
            "Media shard 6 of k 4 m 2" => MediaDatagram(shard: 6),
            "Media blocks 0" => MediaDatagram(block: 0, blocks: 0),
            "Media block 2 of 2" => MediaDatagram(block: 2),
            "Media shard bytes 0" => MediaDatagram(shardBytes: 0, payload: 0),
            "Media shard bytes 1145" => MediaDatagram(shardBytes: 1145, payload: 1145),
            "Media shard bytes 100 with 99" => MediaDatagram(shardBytes: 100, payload: 99),
            "Media frame bytes 0" => MediaDatagram(frameBytes: 0),
            "Media frame bytes 8388609" => MediaDatagram(blocks: 255, frameBytes: 8_388_609),
            "Media frame bytes 2001 in 1 block of 10-byte shards" => MediaDatagram(
                block: 0,
                blocks: 1,
                frameBytes: 2001,
                shardBytes: 10,
                payload: 10
            ),
            "Media flag bit 2" => MediaDatagram(flags: 0b101),
            "Media key and recovery" => MediaDatagram(flags: 0b11),
            "Control record past the end" => Concat(Header(MediaType.Control), U32(1), U32(0), [1], U16(30), new byte[19]),
            "Control record of 2 bytes" => Concat(Header(MediaType.Control), U32(1), U32(0), [5, 0]),
            "Control record kind 9" => Concat(Header(MediaType.Control), U32(1), U32(0), [9], U16(0)),
            "Control StreamRequest of 18" => Control(RecordKind.StreamRequest, 18),
            "Control StreamAccept of 20" => Control(RecordKind.StreamAccept, 20),
            "Control StreamBusy of 0" => Control(RecordKind.StreamBusy, 0),
            "Control StreamEnd of 16" => Control(RecordKind.StreamEnd, 16),
            "Control Bye of 1" => Control(RecordKind.Bye, 1),
            "Control sequence 0 with Bye" => Concat(Header(MediaType.Control), U32(0), U32(4), Record(RecordKind.Bye, [])),
            "Feedback of 13 bytes" => FeedbackDatagram(FeedbackDeltas.Length)[..13],
            "Feedback count 0" => Concat(Header(MediaType.Feedback), U64(1), U16(0), I64(0), U32(0)),
            "Feedback count 513" => Concat(Header(MediaType.Feedback), U64(1), U16(513), new byte[65], I64(0), U32(0)),
            "Feedback one delta short" => FeedbackDatagram(FeedbackDeltas.Length - 1),
            "Feedback one delta long" => FeedbackDatagram(FeedbackDeltas.Length + 1),
            "Timing outcome 4" => Concat(Header(MediaType.Timing), U32(11), [4], I64(0), I64(0), I64(0)),
            "Timing short" => WellFormed(MediaType.Timing)[..^1],
            "Timing long" => Concat(WellFormed(MediaType.Timing), [0]),
            "Recover short" => WellFormed(MediaType.Recover)[..^1],
            "Recover long" => Concat(WellFormed(MediaType.Recover), [0]),
            "Probe short" => WellFormed(MediaType.Probe)[..^1],
            "Probe long" => Concat(WellFormed(MediaType.Probe), [0]),
            "ProbeReply short" => WellFormed(MediaType.ProbeReply)[..^1],
            "ProbeReply long" => Concat(WellFormed(MediaType.ProbeReply), [0]),
            "Keepalive long" => Concat(Header(MediaType.Keepalive), [0]),
            _ => throw new ArgumentOutOfRangeException(nameof(name), name, null),
        };

    private static byte[] MediaDatagram(
        byte block = 1,
        byte blocks = 2,
        byte shard = 3,
        byte k = 4,
        byte m = 2,
        byte flags = 0b01,
        uint frameBytes = 9000,
        ushort shardBytes = 1144,
        int payload = 1144
    )
    {
        byte[] bytes = new byte[payload];
        for (int i = 0; i < payload; i++)
        {
            bytes[i] = (byte)(i * 7);
        }
        return Concat(
            Header(MediaType.Media),
            U32(7),
            [block, blocks, shard, k, m, flags],
            U32(7),
            U32(frameBytes),
            U16(shardBytes),
            bytes
        );
    }

    private static byte[] FeedbackDatagram(int deltas)
    {
        var body = new List<byte>();
        for (int i = 0; i < deltas; i++)
        {
            body.AddRange(I16(i < FeedbackDeltas.Length ? FeedbackDeltas[i] : (short)1));
        }
        return Concat(
            Header(MediaType.Feedback),
            U64(1000),
            U16(10),
            FeedbackBitmap,
            I64(123_456_789),
            [.. body],
            U32(0xFFFFFFFF)
        );
    }

    private static byte[] Control(RecordKind kind, int bodyBytes) =>
        Concat(Header(MediaType.Control), U32(1), U32(0), Record(kind, new byte[bodyBytes]));

    private static byte[] Record(RecordKind kind, byte[] body) => Concat([(byte)kind], U16((ushort)body.Length), body);

    private static byte[] Header(MediaType type) => [0x44, 0x4D, 1, (byte)type];

    private static byte[] U16(ushort value)
    {
        var bytes = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] I16(short value)
    {
        var bytes = new byte[2];
        BinaryPrimitives.WriteInt16BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] U32(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] U64(ulong value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] I64(long value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] Concat(params byte[][] parts) => [.. parts.SelectMany(p => p)];
}
