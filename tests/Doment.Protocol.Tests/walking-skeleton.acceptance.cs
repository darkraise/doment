using Doment.Protocol.Media;

namespace Doment.Protocol.Tests;

/// <summary>
/// Acceptance tests of the walking skeleton spec for the wire format's parser (A8). Wire format 0 is retired, so the
/// statement is held against the media format that replaced it (media transport spec, A2 and A3). Datagrams are built
/// byte by byte from that spec's section 2, never through the writer, and expectations are section 12's literal
/// identifiers.
/// </summary>
public sealed class WalkingSkeletonAcceptance
{
    private static byte[] Header(byte type, int total, byte version = 1, byte magic1 = 0x44, byte magic2 = 0x4D)
    {
        var bytes = new byte[total];
        bytes[0] = magic1;
        bytes[1] = magic2;
        bytes[2] = version;
        bytes[3] = type;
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

    // A record: kind, the length it declares, and a body of bodyBytes zero bytes.
    private static byte[] Record(byte kind, int declared, int bodyBytes)
    {
        var record = new byte[3 + bodyBytes];
        record[0] = kind;
        U16(record, 1, declared);
        return record;
    }

    private static byte[] Request(uint frames, int fps, int width, int height, uint bitrate, uint maximum, byte kind = 1)
    {
        byte[] record = Record(kind, 19, 19);
        U32(record, 3, frames);
        U16(record, 7, fps);
        U16(record, 9, width);
        U16(record, 11, height);
        U32(record, 13, bitrate);
        U32(record, 17, maximum);
        return record;
    }

    private static byte[] Control(uint sequence, uint ack, params byte[][] records)
    {
        byte[] d = Header(42, 12 + records.Sum(r => r.Length));
        U32(d, 4, sequence);
        U32(d, 8, ack);
        int at = 12;
        foreach (byte[] record in records)
        {
            record.CopyTo(d, at);
            at += record.Length;
        }
        return d;
    }

    private static byte[] Media(
        byte block = 0,
        byte blocks = 1,
        byte shard = 0,
        byte k = 2,
        byte m = 1,
        byte flags = 0,
        uint frameBytes = 2000,
        int shardBytes = 1000,
        int payload = 1000
    )
    {
        byte[] d = Header(43, 24 + payload);
        U32(d, 4, 5);
        d[8] = block;
        d[9] = blocks;
        d[10] = shard;
        d[11] = k;
        d[12] = m;
        d[13] = flags;
        U32(d, 14, 4);
        U32(d, 18, frameBytes);
        U16(d, 22, shardBytes);
        return d;
    }

    private static byte[] Timing(byte outcome, int total = 33)
    {
        byte[] d = Header(44, total);
        d[8] = outcome;
        return d;
    }

    // count packets, the first `received` of them marked received, with `deltas` arrival deltas.
    private static byte[] Feedback(int count, int received, int deltas)
    {
        int bitmap = (count + 7) / 8;
        byte[] d = Header(47, 4 + 8 + 2 + bitmap + 8 + 2 * deltas + 4);
        U16(d, 12, count);
        for (int i = 0; i < received; i++)
        {
            d[14 + i / 8] |= (byte)(1 << (i % 8));
        }
        return d;
    }

    private static string Reject(byte[] datagram)
    {
        MediaRejection rejection = MediaParser.Parse(datagram, out _);
        return rejection.Identifier();
    }

    public static TheoryData<string, string> ParserCases =>
        new()
        {
            { "short", "short:empty" },
            { "short", "short:three" },
            { "magic", "magic:first byte" },
            { "magic", "magic:second byte" },
            { "version", "version:0" },
            { "version", "version:2" },
            { "version", "version:255" },
            { "type", "type:0" },
            { "type", "type:40" },
            { "type", "type:41" },
            { "type", "type:50" },
            { "type", "type:255" },
            { "length", "length:keepalive of 5" },
            { "length", "length:probe of 15" },
            { "length", "length:probe of 17" },
            { "length", "length:probe reply of 31" },
            { "length", "length:probe reply of 33" },
            { "length", "length:timing of 32" },
            { "length", "length:timing of 34" },
            { "length", "length:recover of 15" },
            { "length", "length:recover of 17" },
            { "length", "length:control of 11" },
            { "length", "length:media of 23" },
            { "length", "length:feedback of 13" },
            { "media-k", "media-k:0" },
            { "media-shards", "media-shards:200 and 56" },
            { "media-shard", "media-shard:equal to k + m" },
            { "media-block", "media-block:blocks 0" },
            { "media-block", "media-block:equal to blocks" },
            { "media-shard-bytes", "media-shard-bytes:0" },
            { "media-shard-bytes", "media-shard-bytes:1145" },
            { "media-length", "media-length:one byte short" },
            { "media-length", "media-length:one byte long" },
            { "media-frame-bytes", "media-frame-bytes:0" },
            { "media-frame-bytes", "media-frame-bytes:above maximum" },
            { "media-frame-bound", "media-frame-bound:2001 in 200 shards of 10" },
            { "media-flags", "media-flags:bit 2" },
            { "media-kind", "media-kind:key and recovery" },
            { "control-record-length", "control-record-length:past the end" },
            { "control-record-length", "control-record-length:two-byte tail" },
            { "control-record-kind", "control-record-kind:0" },
            { "control-record-kind", "control-record-kind:6" },
            { "control-record-size", "control-record-size:request of 18" },
            { "control-record-size", "control-record-size:busy of 2" },
            { "control-record-size", "control-record-size:end of 16" },
            { "control-record-size", "control-record-size:bye of 1" },
            { "control-sequence", "control-sequence:0 with a record" },
            { "feedback-count", "feedback-count:0" },
            { "feedback-count", "feedback-count:513" },
            { "feedback-deltas", "feedback-deltas:one too few" },
            { "feedback-deltas", "feedback-deltas:one too many" },
            { "timing-outcome", "timing-outcome:4" },
        };

    private static byte[] Build(string name) =>
        name switch
        {
            "short:empty" => [],
            "short:three" => [0x44, 0x4D, 1],
            "magic:first byte" => Header(49, 4, magic1: 0x45),
            "magic:second byte" => Header(49, 4, magic2: 0x00),
            // A wire-format-0 Bye: its header's version byte is 0.
            "version:0" => Header(6, 8, version: 0),
            "version:2" => Header(49, 4, version: 2),
            "version:255" => Header(49, 4, version: 255),
            "type:0" => Header(0, 4),
            "type:40" => Header(40, 5),
            "type:41" => Header(41, 5),
            "type:50" => Header(50, 4),
            "type:255" => Header(255, 4),
            "length:keepalive of 5" => Header(49, 5),
            "length:probe of 15" => Header(45, 15),
            "length:probe of 17" => Header(45, 17),
            "length:probe reply of 31" => Header(46, 31),
            "length:probe reply of 33" => Header(46, 33),
            "length:timing of 32" => Timing(0, 32),
            "length:timing of 34" => Timing(0, 34),
            "length:recover of 15" => Header(48, 15),
            "length:recover of 17" => Header(48, 17),
            "length:control of 11" => Header(42, 11),
            "length:media of 23" => Header(43, 23),
            "length:feedback of 13" => Header(47, 13),
            "media-k:0" => Media(k: 0),
            "media-shards:200 and 56" => Media(k: 200, m: 56),
            "media-shard:equal to k + m" => Media(shard: 3),
            "media-block:blocks 0" => Media(blocks: 0),
            "media-block:equal to blocks" => Media(block: 1),
            "media-shard-bytes:0" => Media(shardBytes: 0, payload: 0),
            "media-shard-bytes:1145" => Media(shardBytes: 1145, payload: 1145),
            "media-length:one byte short" => Media(payload: 999),
            "media-length:one byte long" => Media(payload: 1001),
            "media-frame-bytes:0" => Media(frameBytes: 0),
            "media-frame-bytes:above maximum" => Media(frameBytes: 8388609),
            "media-frame-bound:2001 in 200 shards of 10" => Media(frameBytes: 2001, shardBytes: 10, payload: 10),
            "media-flags:bit 2" => Media(flags: 4),
            "media-kind:key and recovery" => Media(flags: 3),
            "control-record-length:past the end" => Control(1, 0, Record(5, 1, 0)),
            "control-record-length:two-byte tail" => Control(1, 0, Record(5, 0, 0), [5, 0]),
            "control-record-kind:0" => Control(1, 0, Record(0, 0, 0)),
            "control-record-kind:6" => Control(1, 0, Record(6, 0, 0)),
            "control-record-size:request of 18" => Control(1, 0, Record(1, 18, 18)),
            "control-record-size:busy of 2" => Control(1, 0, Record(3, 2, 2)),
            "control-record-size:end of 16" => Control(1, 0, Record(4, 16, 16)),
            "control-record-size:bye of 1" => Control(1, 0, Record(5, 1, 1)),
            "control-sequence:0 with a record" => Control(0, 0, Record(5, 0, 0)),
            "feedback-count:0" => Feedback(0, 0, 0),
            "feedback-count:513" => Feedback(513, 0, 0),
            "feedback-deltas:one too few" => Feedback(10, 3, 2),
            "feedback-deltas:one too many" => Feedback(10, 3, 4),
            "timing-outcome:4" => Timing(4),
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
    public void a8_parser_accepts_well_formed_datagrams_whatever_a_stream_request_holds()
    {
        Assert.Equal(
            MediaRejection.None,
            MediaParser.Parse(Control(1, 0, Request(300, 60, 64, 64, 20000, 100000)), out MediaMessage control)
        );
        Assert.Equal(MediaType.Control, control.Type);
        Assert.Equal(1u, control.Sequence);
        var reader = new RecordReader(control.Records);
        Assert.Equal(MediaRejection.None, reader.Next(out ControlRecord request, out bool done));
        Assert.False(done);
        Assert.Equal(RecordKind.StreamRequest, request.Kind);
        Assert.Equal(new StreamParameters(300, 60, 64, 64, 20000, 100000), request.Parameters);
        Assert.Equal(MediaRejection.None, reader.Next(out _, out done));
        Assert.True(done);

        // The parser reads a request's values and judges none of them: the host answers out-of-range ones.
        Assert.Equal(
            MediaRejection.None,
            MediaParser.Parse(Control(2, 0, Request(0, 9, 7681, 0, 0, 0)), out MediaMessage outside)
        );
        reader = new RecordReader(outside.Records);
        Assert.Equal(MediaRejection.None, reader.Next(out ControlRecord outOfBounds, out _));
        Assert.Equal(new StreamParameters(0, 9, 7681, 0, 0, 0), outOfBounds.Parameters);

        Assert.Equal(MediaRejection.None, MediaParser.Parse(Control(0, 7), out MediaMessage ack));
        Assert.Equal(7u, ack.Ack);
        Assert.True(ack.Records.IsEmpty);
        Assert.Equal(MediaRejection.None, MediaParser.Parse(Control(3, 1, Record(5, 0, 0)), out MediaMessage bye));
        reader = new RecordReader(bye.Records);
        Assert.Equal(MediaRejection.None, reader.Next(out ControlRecord byeRecord, out _));
        Assert.Equal(RecordKind.Bye, byeRecord.Kind);
        byte[] busyRecord = Record(3, 1, 1);
        busyRecord[3] = 3;
        Assert.Equal(MediaRejection.None, MediaParser.Parse(Control(4, 1, busyRecord), out MediaMessage busy));
        reader = new RecordReader(busy.Records);
        Assert.Equal(MediaRejection.None, reader.Next(out ControlRecord busyRead, out _));
        Assert.Equal(BusyReason.CaptureUnavailable, busyRead.Busy);
        byte[] endRecord = Record(4, 17, 17);
        endRecord[19] = 4;
        Assert.Equal(MediaRejection.None, MediaParser.Parse(Control(5, 1, endRecord), out MediaMessage end));
        reader = new RecordReader(end.Records);
        Assert.Equal(MediaRejection.None, reader.Next(out ControlRecord endRead, out _));
        Assert.Equal(EndReason.CaptureStalled, endRead.End);

        Assert.Equal(MediaRejection.None, MediaParser.Parse(Header(49, 4), out MediaMessage keepalive));
        Assert.Equal(MediaType.Keepalive, keepalive.Type);
        Assert.Equal(MediaRejection.None, MediaParser.Parse(Media(), out MediaMessage media));
        Assert.Equal(MediaType.Media, media.Type);
        Assert.Equal(1000, media.Payload.Length);
        Assert.Equal(MediaRejection.None, MediaParser.Parse(Media(shardBytes: 1144, payload: 1144), out _));
        Assert.Equal(MediaRejection.None, MediaParser.Parse(Media(frameBytes: 1, shardBytes: 1, payload: 1), out _));
        Assert.Equal(MediaRejection.None, MediaParser.Parse(Media(frameBytes: 2000, shardBytes: 10, payload: 10), out _));
        Assert.Equal(MediaRejection.None, MediaParser.Parse(Media(k: 200, m: 55, shard: 254), out _));
        Assert.Equal(MediaRejection.None, MediaParser.Parse(Media(flags: 1), out MediaMessage key));
        Assert.True(key.Key);
        Assert.Equal(MediaRejection.None, MediaParser.Parse(Media(flags: 2), out MediaMessage recovery));
        Assert.True(recovery.Recovery);
        Assert.Equal(MediaRejection.None, MediaParser.Parse(Feedback(10, 3, 3), out MediaMessage feedback));
        Assert.Equal(10, feedback.Count);
        Assert.Equal(MediaRejection.None, MediaParser.Parse(Feedback(512, 0, 0), out _));
        Assert.Equal(MediaRejection.None, MediaParser.Parse(Timing(3), out MediaMessage timing));
        Assert.Equal(TimingOutcome.EncodeFailed, timing.Outcome);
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
            if (length >= 4 && i % 2 == 0)
            {
                datagram[0] = 0x44;
                datagram[1] = 0x4D;
                datagram[2] = 1;
                datagram[3] = (byte)random.Next(41, 51);
            }

            MediaRejection rejection = MediaParser.Parse(datagram, out MediaMessage message);
            if (rejection == MediaRejection.None)
            {
                Assert.InRange((int)message.Type, 42, 49);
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
