using System.Buffers.Binary;

namespace Doment.Protocol.Media;

// Writes the version-1 inner types 42-49 (spec section 2) for trusted callers: each method returns the bytes written
// and throws ArgumentException only when the destination is too short or a record kind does not match its body.
public static class MediaWriter
{
    private const int RecordHeaderBytes = 3;
    private const int ParametersBytes = 19;
    private const int EndBytes = 17;
    private const byte KeyFlag = 0b01;
    private const byte RecoveryFlag = 0b10;

    public static int WriteControlHead(Span<byte> d, uint sequence, uint ack)
    {
        Header(d, MediaType.Control, 12);
        BinaryPrimitives.WriteUInt32BigEndian(d[4..], sequence);
        BinaryPrimitives.WriteUInt32BigEndian(d[8..], ack);
        return 12;
    }

    // StreamRequest or StreamAccept.
    public static int WriteRecord(Span<byte> d, RecordKind kind, in StreamParameters parameters)
    {
        if (kind is not (RecordKind.StreamRequest or RecordKind.StreamAccept))
        {
            throw new ArgumentException($"{kind} carries no stream parameters", nameof(kind));
        }
        Span<byte> body = RecordHead(d, kind, ParametersBytes);
        BinaryPrimitives.WriteUInt32BigEndian(body, parameters.Frames);
        BinaryPrimitives.WriteUInt16BigEndian(body[4..], parameters.FramesPerSecond);
        BinaryPrimitives.WriteUInt16BigEndian(body[6..], parameters.Width);
        BinaryPrimitives.WriteUInt16BigEndian(body[8..], parameters.Height);
        BinaryPrimitives.WriteUInt32BigEndian(body[10..], parameters.BitrateKbps);
        BinaryPrimitives.WriteUInt32BigEndian(body[14..], parameters.MaxBitrateKbps);
        body[18] = parameters.Fixed ? (byte)1 : (byte)0;
        return RecordHeaderBytes + ParametersBytes;
    }

    public static int WriteRecord(Span<byte> d, RecordKind kind, BusyReason busy)
    {
        Expect(kind, RecordKind.StreamBusy);
        RecordHead(d, kind, 1)[0] = (byte)busy;
        return RecordHeaderBytes + 1;
    }

    public static int WriteRecord(
        Span<byte> d,
        RecordKind kind,
        uint framesSent,
        uint ringDrops,
        uint encodeFailures,
        uint congestionSkips,
        EndReason end
    )
    {
        Expect(kind, RecordKind.StreamEnd);
        Span<byte> body = RecordHead(d, kind, EndBytes);
        BinaryPrimitives.WriteUInt32BigEndian(body, framesSent);
        BinaryPrimitives.WriteUInt32BigEndian(body[4..], ringDrops);
        BinaryPrimitives.WriteUInt32BigEndian(body[8..], encodeFailures);
        BinaryPrimitives.WriteUInt32BigEndian(body[12..], congestionSkips);
        body[16] = (byte)end;
        return RecordHeaderBytes + EndBytes;
    }

    // Bye.
    public static int WriteRecord(Span<byte> d, RecordKind kind)
    {
        Expect(kind, RecordKind.Bye);
        RecordHead(d, kind, 0);
        return RecordHeaderBytes;
    }

    // The 24-byte Media header; the caller writes the shard of shardBytes bytes after it.
    public static int WriteMediaHead(
        Span<byte> d,
        uint frame,
        byte block,
        byte blocks,
        byte shard,
        byte dataShards,
        byte parityShards,
        bool key,
        bool recovery,
        uint reference,
        uint frameBytes,
        ushort shardBytes
    )
    {
        Header(d, MediaType.Media, MediaLimits.MediaHeaderBytes);
        BinaryPrimitives.WriteUInt32BigEndian(d[4..], frame);
        d[8] = block;
        d[9] = blocks;
        d[10] = shard;
        d[11] = dataShards;
        d[12] = parityShards;
        d[13] = (byte)((key ? KeyFlag : 0) | (recovery ? RecoveryFlag : 0));
        BinaryPrimitives.WriteUInt32BigEndian(d[14..], reference);
        BinaryPrimitives.WriteUInt32BigEndian(d[18..], frameBytes);
        BinaryPrimitives.WriteUInt16BigEndian(d[22..], shardBytes);
        return MediaLimits.MediaHeaderBytes;
    }

    public static int WriteTiming(Span<byte> d, uint frame, TimingOutcome outcome, long captureNs, long encodedNs, long sentNs)
    {
        Header(d, MediaType.Timing, 33);
        BinaryPrimitives.WriteUInt32BigEndian(d[4..], frame);
        d[8] = (byte)outcome;
        BinaryPrimitives.WriteInt64BigEndian(d[9..], captureNs);
        BinaryPrimitives.WriteInt64BigEndian(d[17..], encodedNs);
        BinaryPrimitives.WriteInt64BigEndian(d[25..], sentNs);
        return 33;
    }

    public static int WriteProbe(Span<byte> d, uint sequence, long t1)
    {
        Header(d, MediaType.Probe, 16);
        BinaryPrimitives.WriteUInt32BigEndian(d[4..], sequence);
        BinaryPrimitives.WriteInt64BigEndian(d[8..], t1);
        return 16;
    }

    public static int WriteProbeReply(Span<byte> d, uint sequence, long t1, long t2, long t3)
    {
        Header(d, MediaType.ProbeReply, 32);
        BinaryPrimitives.WriteUInt32BigEndian(d[4..], sequence);
        BinaryPrimitives.WriteInt64BigEndian(d[8..], t1);
        BinaryPrimitives.WriteInt64BigEndian(d[16..], t2);
        BinaryPrimitives.WriteInt64BigEndian(d[24..], t3);
        return 32;
    }

    // received is the bitmap of count bits (packet first + i at bit i % 8 of byte i / 8); deltas are the arrival
    // deltas of the received packets in packet-number order, in 64 µs units.
    public static int WriteFeedback(
        Span<byte> d,
        ulong firstPacket,
        ushort count,
        ReadOnlySpan<byte> received,
        long baseArrivalNs,
        ReadOnlySpan<short> deltas,
        uint newestDecoded
    )
    {
        int bitmapBytes = (count + 7) / 8;
        if (received.Length != bitmapBytes)
        {
            throw new ArgumentException($"a bitmap of {count} bits is {bitmapBytes} bytes", nameof(received));
        }
        int length = 4 + 8 + 2 + bitmapBytes + 8 + 2 * deltas.Length + 4;
        Header(d, MediaType.Feedback, length);
        BinaryPrimitives.WriteUInt64BigEndian(d[4..], firstPacket);
        BinaryPrimitives.WriteUInt16BigEndian(d[12..], count);
        received.CopyTo(d[14..]);
        int at = 14 + bitmapBytes;
        BinaryPrimitives.WriteInt64BigEndian(d[at..], baseArrivalNs);
        at += 8;
        for (int i = 0; i < deltas.Length; i++)
        {
            BinaryPrimitives.WriteInt16BigEndian(d[at..], deltas[i]);
            at += 2;
        }
        BinaryPrimitives.WriteUInt32BigEndian(d[at..], newestDecoded);
        return length;
    }

    public static int WriteRecover(Span<byte> d, uint firstUndecodable, uint newestDecoded, uint newestDeclared)
    {
        Header(d, MediaType.Recover, 16);
        BinaryPrimitives.WriteUInt32BigEndian(d[4..], firstUndecodable);
        BinaryPrimitives.WriteUInt32BigEndian(d[8..], newestDecoded);
        BinaryPrimitives.WriteUInt32BigEndian(d[12..], newestDeclared);
        return 16;
    }

    public static int WriteKeepalive(Span<byte> d)
    {
        Header(d, MediaType.Keepalive, 4);
        return 4;
    }

    private static void Header(Span<byte> d, MediaType type, int length)
    {
        Need(d, length);
        d[0] = MediaParser.Magic0;
        d[1] = MediaParser.Magic1;
        d[2] = MediaParser.Version;
        d[3] = (byte)type;
    }

    private static Span<byte> RecordHead(Span<byte> d, RecordKind kind, int bodyBytes)
    {
        Need(d, RecordHeaderBytes + bodyBytes);
        d[0] = (byte)kind;
        BinaryPrimitives.WriteUInt16BigEndian(d[1..], (ushort)bodyBytes);
        return d.Slice(RecordHeaderBytes, bodyBytes);
    }

    private static void Expect(RecordKind kind, RecordKind expected)
    {
        if (kind != expected)
        {
            throw new ArgumentException($"this record body is {expected}'s, not {kind}'s", nameof(kind));
        }
    }

    private static void Need(Span<byte> d, int length)
    {
        if (d.Length < length)
        {
            throw new ArgumentException($"the destination holds {d.Length} bytes; {length} are needed", nameof(d));
        }
    }
}
