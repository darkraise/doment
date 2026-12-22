using System.Buffers.Binary;
using System.Reflection;
using Doment.Protocol.Media;

namespace Doment.Protocol.Tests;

/// <summary>
/// Acceptance tests of the media transport spec, written from its section 2 wire layout and section 12 table alone.
/// </summary>
public sealed class MediaTransportProtocolAcceptance
{
    private static byte[] Header(byte version, byte type, int bodyBytes)
    {
        byte[] d = new byte[4 + bodyBytes];
        d[0] = (byte)'D';
        d[1] = (byte)'M';
        d[2] = version;
        d[3] = type;
        return d;
    }

    // Media: frame u32, block, blocks, shard, k, m, flags, reference u32, frame bytes u32, shard bytes u16, shard.
    private static byte[] Media(
        uint frame = 7,
        byte block = 0,
        byte blocks = 1,
        byte shard = 0,
        byte k = 4,
        byte m = 2,
        byte flags = 0,
        uint reference = 6,
        uint frameBytes = 400,
        ushort shardBytes = 100,
        int shardLength = -1
    )
    {
        int length = shardLength < 0 ? shardBytes : shardLength;
        byte[] d = Header(1, 43, 20 + length);
        BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(4), frame);
        d[8] = block;
        d[9] = blocks;
        d[10] = shard;
        d[11] = k;
        d[12] = m;
        d[13] = flags;
        BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(14), reference);
        BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(18), frameBytes);
        BinaryPrimitives.WriteUInt16BigEndian(d.AsSpan(22), shardBytes);
        return d;
    }

    private static byte[] Control(uint sequence, params byte[] records)
    {
        byte[] d = Header(1, 42, 8 + records.Length);
        BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(4), sequence);
        BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(8), 3);
        records.CopyTo(d.AsSpan(12));
        return d;
    }

    private static byte[] Rec(byte kind, int bodyBytes, int declaredBytes = -1)
    {
        byte[] r = new byte[3 + bodyBytes];
        r[0] = kind;
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(1), (ushort)(declaredBytes < 0 ? bodyBytes : declaredBytes));
        return r;
    }

    // Feedback: first packet u64, count u16, bitmap, base arrival i64, deltas i16 each, newest decoded u32.
    private static byte[] Feedback(int count, byte[] bitmap, int deltas)
    {
        byte[] d = Header(1, 47, 8 + 2 + bitmap.Length + 8 + (2 * deltas) + 4);
        BinaryPrimitives.WriteUInt64BigEndian(d.AsSpan(4), 100);
        BinaryPrimitives.WriteUInt16BigEndian(d.AsSpan(12), (ushort)count);
        bitmap.CopyTo(d.AsSpan(14));
        return d;
    }

    private static byte[] Timing(byte outcome, int bodyBytes = 29)
    {
        byte[] d = Header(1, 44, bodyBytes);
        BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(4), 5);
        d[8] = outcome;
        return d;
    }

    public static TheoryData<string, byte[], MediaRejection> Rows =>
        new()
        {
            { "media k = 0", Media(k: 0), MediaRejection.MediaK },
            { "media k + m = 256", Media(k: 200, m: 56), MediaRejection.MediaShards },
            { "media shard = k + m", Media(shard: 6), MediaRejection.MediaShard },
            { "media shard above k + m", Media(shard: 200), MediaRejection.MediaShard },
            { "media blocks = 0", Media(blocks: 0), MediaRejection.MediaBlock },
            { "media block = blocks", Media(block: 1, blocks: 1), MediaRejection.MediaBlock },
            { "media block above blocks", Media(block: 9, blocks: 3), MediaRejection.MediaBlock },
            { "media shard bytes 0", Media(shardBytes: 0, shardLength: 0), MediaRejection.MediaShardBytes },
            { "media shard bytes 1145", Media(shardBytes: 1145, frameBytes: 1145), MediaRejection.MediaShardBytes },
            { "media datagram shorter than shard bytes", Media(shardLength: 99), MediaRejection.MediaLength },
            { "media datagram longer than shard bytes", Media(shardLength: 101), MediaRejection.MediaLength },
            { "media frame bytes 0", Media(frameBytes: 0), MediaRejection.MediaFrameBytes },
            {
                "media frame bytes above 8 MiB",
                Media(blocks: 255, frameBytes: 8388609, shardBytes: 1144),
                MediaRejection.MediaFrameBytes
            },
            { "media frame bytes above blocks x 200 x shard bytes", Media(frameBytes: 20001), MediaRejection.MediaFrameBound },
            { "media reserved flag bit 2", Media(flags: 0b100), MediaRejection.MediaFlags },
            { "media reserved flag bit 7", Media(flags: 0x80), MediaRejection.MediaFlags },
            { "media key and recovery", Media(flags: 0b11), MediaRejection.MediaKind },
            { "control record length past the end", Control(1, Rec(5, 0, declaredBytes: 4)), MediaRejection.ControlRecordLength },
            { "control record header cut short", Control(1, [5, 0]), MediaRejection.ControlRecordLength },
            { "control unknown record kind 0", Control(1, Rec(0, 0)), MediaRejection.ControlRecordKind },
            { "control unknown record kind 6", Control(1, Rec(6, 0)), MediaRejection.ControlRecordKind },
            { "control unknown record kind 255", Control(1, Rec(255, 3)), MediaRejection.ControlRecordKind },
            { "control Bye with a body", Control(1, Rec(5, 1)), MediaRejection.ControlRecordSize },
            { "control StreamBusy with no body", Control(1, Rec(3, 0)), MediaRejection.ControlRecordSize },
            { "control StreamBusy with a long body", Control(1, Rec(3, 2)), MediaRejection.ControlRecordSize },
            { "control StreamRequest with no body", Control(1, Rec(1, 0)), MediaRejection.ControlRecordSize },
            { "control StreamRequest with one byte", Control(1, Rec(1, 1)), MediaRejection.ControlRecordSize },
            { "control StreamAccept with one byte", Control(1, Rec(2, 1)), MediaRejection.ControlRecordSize },
            { "control StreamEnd with no body", Control(1, Rec(4, 0)), MediaRejection.ControlRecordSize },
            { "control StreamEnd with one byte", Control(1, Rec(4, 1)), MediaRejection.ControlRecordSize },
            { "control sequence 0 with a record", Control(0, Rec(5, 0)), MediaRejection.ControlSequence },
            { "feedback count 0", Feedback(0, [], 0), MediaRejection.FeedbackCount },
            { "feedback count 513", Feedback(513, new byte[65], 0), MediaRejection.FeedbackCount },
            { "feedback count 65535", Feedback(65535, new byte[8192], 0), MediaRejection.FeedbackCount },
            { "feedback bitmap of 3 received with 2 deltas", Feedback(8, [0b0000_0111], 2), MediaRejection.FeedbackDeltas },
            { "feedback bitmap of 1 received with 3 deltas", Feedback(8, [0b0000_0001], 3), MediaRejection.FeedbackDeltas },
            { "feedback bitmap of none with 1 delta", Feedback(8, [0], 1), MediaRejection.FeedbackDeltas },
            { "timing outcome 4", Timing(4), MediaRejection.TimingOutcome },
            { "timing outcome 255", Timing(255), MediaRejection.TimingOutcome },
            { "timing one byte short", Timing(0, 28), MediaRejection.Length },
            { "timing one byte long", Timing(0, 30), MediaRejection.Length },
            { "probe one byte short", Header(1, 45, 11), MediaRejection.Length },
            { "probe one byte long", Header(1, 45, 13), MediaRejection.Length },
            { "probe reply one byte short", Header(1, 46, 27), MediaRejection.Length },
            { "probe reply one byte long", Header(1, 46, 29), MediaRejection.Length },
            { "recover one byte short", Header(1, 48, 11), MediaRejection.Length },
            { "recover one byte long", Header(1, 48, 13), MediaRejection.Length },
            { "keepalive with a body", Header(1, 49, 1), MediaRejection.Length },
        };

    [Theory]
    [MemberData(nameof(Rows))]
    public void A3_a_malformed_datagram_gets_its_named_rejection(string condition, byte[] datagram, MediaRejection expected)
    {
        MediaRejection actual = default;
        Exception? thrown = Record.Exception(() => actual = MediaParser.Parse(datagram, out _));

        Assert.Null(thrown);
        Assert.True(expected == actual, $"{condition}: expected {expected.Identifier()}, got {actual.Identifier()}");
    }

    [Fact]
    public void A3_the_rejection_identifiers_are_the_names_of_the_table()
    {
        Assert.Equal("media-k", MediaRejection.MediaK.Identifier());
        Assert.Equal("media-shards", MediaRejection.MediaShards.Identifier());
        Assert.Equal("media-shard", MediaRejection.MediaShard.Identifier());
        Assert.Equal("media-block", MediaRejection.MediaBlock.Identifier());
        Assert.Equal("media-shard-bytes", MediaRejection.MediaShardBytes.Identifier());
        Assert.Equal("media-length", MediaRejection.MediaLength.Identifier());
        Assert.Equal("media-frame-bytes", MediaRejection.MediaFrameBytes.Identifier());
        Assert.Equal("media-frame-bound", MediaRejection.MediaFrameBound.Identifier());
        Assert.Equal("media-flags", MediaRejection.MediaFlags.Identifier());
        Assert.Equal("media-kind", MediaRejection.MediaKind.Identifier());
        Assert.Equal("control-record-length", MediaRejection.ControlRecordLength.Identifier());
        Assert.Equal("control-record-kind", MediaRejection.ControlRecordKind.Identifier());
        Assert.Equal("control-record-size", MediaRejection.ControlRecordSize.Identifier());
        Assert.Equal("control-sequence", MediaRejection.ControlSequence.Identifier());
        Assert.Equal("feedback-count", MediaRejection.FeedbackCount.Identifier());
        Assert.Equal("feedback-deltas", MediaRejection.FeedbackDeltas.Identifier());
        Assert.Equal("timing-outcome", MediaRejection.TimingOutcome.Identifier());
        Assert.Equal("length", MediaRejection.Length.Identifier());
        Assert.Equal("version", MediaRejection.Version.Identifier());
    }

    [Fact]
    public void A3_the_parser_never_throws_on_truncations_and_single_byte_changes_of_every_type()
    {
        byte[][] seeds =
        [
            Media(),
            Control(2, Rec(5, 0)),
            Timing(1),
            Header(1, 45, 12),
            Header(1, 46, 28),
            Feedback(8, [0b0000_0011], 2),
            Header(1, 48, 12),
            Header(1, 49, 0),
        ];
        var random = new Random(12345);
        foreach (byte[] seed in seeds)
        {
            for (int length = 0; length <= seed.Length; length++)
            {
                Assert.Null(Record.Exception(() => MediaParser.Parse(seed.AsSpan(0, length), out _)));
            }
            for (int round = 0; round < 500; round++)
            {
                byte[] copy = (byte[])seed.Clone();
                copy[random.Next(copy.Length)] = (byte)random.Next(256);
                if (random.Next(3) == 0)
                {
                    copy[random.Next(copy.Length)] = (byte)random.Next(256);
                }
                Assert.Null(Record.Exception(() => MediaParser.Parse(copy, out _)));
            }
        }
    }

    [Theory]
    [InlineData(42)]
    [InlineData(43)]
    [InlineData(44)]
    [InlineData(45)]
    [InlineData(46)]
    [InlineData(47)]
    [InlineData(48)]
    [InlineData(49)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(40)]
    [InlineData(41)]
    public void A2_a_version_0_datagram_is_rejected_as_version(byte type)
    {
        byte[] body = new byte[64];
        byte[] datagram = Header(0, type, body.Length);

        Assert.Equal(MediaRejection.Version, MediaParser.Parse(datagram, out _));
        Assert.Equal("version", MediaRejection.Version.Identifier());
    }

    [Fact]
    public void A2_no_skeleton_message_remains_and_the_shared_types_are_in_the_media_namespace()
    {
        Assembly protocol = typeof(MediaParser).Assembly;
        Type[] all = protocol.GetTypes();

        Assert.DoesNotContain(all, t => t.Namespace is not null && t.Namespace.Contains("Skeleton", StringComparison.Ordinal));
        Assert.DoesNotContain(all, t => t.Name is "Fragmenter" or "Reassembler");

        foreach (string name in new[] { "EndReason", "BusyReason", "StreamParameters", "MediaRejection", "MediaRejections" })
        {
            Type? type = protocol.GetType("Doment.Protocol.Media." + name);
            Assert.True(type is not null, name + " is not in Doment.Protocol.Media");
        }

        Assert.Equal("control-timeout", EndReason.ControlTimeout.Identifier());
        Assert.Contains(Enum.GetNames<EndReason>(), n => n == "ControlTimeout");
        Assert.Equal(6, Enum.GetValues<EndReason>().Length);
    }
}
