using System.Buffers.Binary;

namespace Doment.Protocol.Media;

public enum MediaType : byte
{
    Control = 42,
    Media,
    Timing,
    Probe,
    ProbeReply,
    Feedback,
    Recover,
    Keepalive,
}

public enum RecordKind : byte
{
    StreamRequest = 1,
    StreamAccept = 2,
    StreamBusy = 3,
    StreamEnd = 4,
    Bye = 5,
}

public enum TimingOutcome : byte
{
    Sent,
    Skipped,
    RingDrop,
    EncodeFailed,
}

public static class MediaLimits
{
    public const int MaxDatagram = 1200;
    public const int MaxPlaintext = 1168;
    public const int MediaHeaderBytes = 24;
    public const int MaxShardBytes = 1144;
    public const int MaxBlockShards = 200;
    public const int MaxShards = 255;
    public const int MaxFrameBytes = 8388608;
    public const int MaxRecordBytes = 1140;
    public const int MaxFeedbackCount = 512;
    public const int ControlWindow = 64;
    public const int FrameWindow = 64;
    public const int FrameBuffers = 8;
    public const int MinBitrateKbps = 500;
    public const int MaxBitrateKbps = 100000;
    public const int MaxFrames = 432000;
    public const int MinFramesPerSecond = 10;
    public const int MaxFramesPerSecond = 120;
    public const int MaxSide = 7680;
}

public enum MediaRejection
{
    None,

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Naming",
        "CA1720",
        Justification = "The wire format names this rejection `short`."
    )]
    Short,

    Magic,
    Version,
    Type,
    Length,
    MediaK,
    MediaShards,
    MediaShard,
    MediaBlock,
    MediaShardBytes,
    MediaLength,
    MediaFrameBytes,
    MediaFrameBound,
    MediaFlags,
    MediaKind,
    ControlRecordLength,
    ControlRecordKind,
    ControlRecordSize,
    ControlSequence,
    FeedbackCount,
    FeedbackDeltas,
    TimingOutcome,
}

public readonly ref struct MediaMessage
{
    public MediaType Type { get; init; }

    // Control
    public uint Sequence { get; init; }

    public uint Ack { get; init; }

    public ReadOnlySpan<byte> Records { get; init; }

    // Media
    public uint Frame { get; init; }

    public byte Block { get; init; }

    public byte Blocks { get; init; }

    public byte Shard { get; init; }

    public byte DataShards { get; init; }

    public byte ParityShards { get; init; }

    public bool Key { get; init; }

    public bool Recovery { get; init; }

    public uint Reference { get; init; }

    public uint FrameBytes { get; init; }

    public ReadOnlySpan<byte> Payload { get; init; }

    // Timing
    public TimingOutcome Outcome { get; init; }

    public long CaptureNs { get; init; }

    public long EncodedNs { get; init; }

    public long SentNs { get; init; }

    // Probe and ProbeReply; Sequence as for Control
    public long T1 { get; init; }

    public long T2 { get; init; }

    public long T3 { get; init; }

    // Feedback
    public ulong FirstPacket { get; init; }

    public ushort Count { get; init; }

    public ReadOnlySpan<byte> Received { get; init; }

    public long BaseArrivalNs { get; init; }

    public ReadOnlySpan<byte> Deltas { get; init; }

    // Feedback and Recover; 0xFFFFFFFF: none
    public uint NewestDecoded { get; init; }

    // Recover
    public uint FirstUndecodable { get; init; }

    public uint NewestDeclared { get; init; }
}

public readonly ref struct ControlRecord
{
    public RecordKind Kind { get; init; }

    // StreamRequest and StreamAccept
    public StreamParameters Parameters { get; init; }

    // StreamBusy
    public BusyReason Busy { get; init; }

    // StreamEnd
    public uint FramesSent { get; init; }

    public uint RingDrops { get; init; }

    public uint EncodeFailures { get; init; }

    public uint CongestionSkips { get; init; }

    public EndReason End { get; init; }
}

public static class MediaRejections
{
    public static string Identifier(this MediaRejection r) =>
        r switch
        {
            MediaRejection.None => "none",
            MediaRejection.Short => "short",
            MediaRejection.Magic => "magic",
            MediaRejection.Version => "version",
            MediaRejection.Type => "type",
            MediaRejection.Length => "length",
            MediaRejection.MediaK => "media-k",
            MediaRejection.MediaShards => "media-shards",
            MediaRejection.MediaShard => "media-shard",
            MediaRejection.MediaBlock => "media-block",
            MediaRejection.MediaShardBytes => "media-shard-bytes",
            MediaRejection.MediaLength => "media-length",
            MediaRejection.MediaFrameBytes => "media-frame-bytes",
            MediaRejection.MediaFrameBound => "media-frame-bound",
            MediaRejection.MediaFlags => "media-flags",
            MediaRejection.MediaKind => "media-kind",
            MediaRejection.ControlRecordLength => "control-record-length",
            MediaRejection.ControlRecordKind => "control-record-kind",
            MediaRejection.ControlRecordSize => "control-record-size",
            MediaRejection.ControlSequence => "control-sequence",
            MediaRejection.FeedbackCount => "feedback-count",
            MediaRejection.FeedbackDeltas => "feedback-deltas",
            MediaRejection.TimingOutcome => "timing-outcome",
            _ => throw new ArgumentOutOfRangeException(nameof(r), r, null),
        };
}

public ref struct RecordReader
{
    private const int RecordHeaderBytes = 3;
    private const int ParametersBytes = 19;
    private const int BusyBytes = 1;
    private const int EndBytes = 17;

    private ReadOnlySpan<byte> _rest;

    public RecordReader(ReadOnlySpan<byte> records)
    {
        _rest = records;
    }

    public MediaRejection Next(out ControlRecord record, out bool done)
    {
        record = default;
        done = _rest.IsEmpty;
        if (done)
        {
            return MediaRejection.None;
        }
        if (_rest.Length < RecordHeaderBytes)
        {
            return MediaRejection.ControlRecordLength;
        }
        byte kind = _rest[0];
        int length = BinaryPrimitives.ReadUInt16BigEndian(_rest[1..]);
        if (length > _rest.Length - RecordHeaderBytes)
        {
            return MediaRejection.ControlRecordLength;
        }
        ReadOnlySpan<byte> body = _rest.Slice(RecordHeaderBytes, length);
        MediaRejection rejection = Read((RecordKind)kind, body, out record);
        if (rejection == MediaRejection.None)
        {
            _rest = _rest[(RecordHeaderBytes + length)..];
        }
        return rejection;
    }

    private static MediaRejection Read(RecordKind kind, ReadOnlySpan<byte> body, out ControlRecord record)
    {
        record = default;
        int expected = kind switch
        {
            RecordKind.StreamRequest or RecordKind.StreamAccept => ParametersBytes,
            RecordKind.StreamBusy => BusyBytes,
            RecordKind.StreamEnd => EndBytes,
            RecordKind.Bye => 0,
            _ => -1,
        };
        if (expected < 0)
        {
            return MediaRejection.ControlRecordKind;
        }
        if (body.Length != expected)
        {
            return MediaRejection.ControlRecordSize;
        }
        record = kind switch
        {
            RecordKind.StreamRequest or RecordKind.StreamAccept => new ControlRecord
            {
                Kind = kind,
                Parameters = new StreamParameters(
                    BinaryPrimitives.ReadUInt32BigEndian(body),
                    BinaryPrimitives.ReadUInt16BigEndian(body[4..]),
                    BinaryPrimitives.ReadUInt16BigEndian(body[6..]),
                    BinaryPrimitives.ReadUInt16BigEndian(body[8..]),
                    BinaryPrimitives.ReadUInt32BigEndian(body[10..]),
                    BinaryPrimitives.ReadUInt32BigEndian(body[14..]),
                    body[18] != 0
                ),
            },
            RecordKind.StreamBusy => new ControlRecord { Kind = kind, Busy = (BusyReason)body[0] },
            RecordKind.StreamEnd => new ControlRecord
            {
                Kind = kind,
                FramesSent = BinaryPrimitives.ReadUInt32BigEndian(body),
                RingDrops = BinaryPrimitives.ReadUInt32BigEndian(body[4..]),
                EncodeFailures = BinaryPrimitives.ReadUInt32BigEndian(body[8..]),
                CongestionSkips = BinaryPrimitives.ReadUInt32BigEndian(body[12..]),
                End = (EndReason)body[16],
            },
            _ => new ControlRecord { Kind = kind },
        };
        return MediaRejection.None;
    }
}
