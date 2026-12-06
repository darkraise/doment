using System.Buffers.Binary;

namespace Doment.Protocol.Media;

// Parses the version-1 inner types 42-49 (spec section 2), checking spec section 12's rows in table order so a
// datagram breaking two rules gets the first row's rejection. Never throws.
public static class MediaParser
{
    internal const byte Magic0 = 0x44;
    internal const byte Magic1 = 0x4D;
    internal const byte Version = 1;
    internal const int HeaderBytes = 4;

    private const int ControlBytes = HeaderBytes + 8;
    private const int TimingBytes = HeaderBytes + 29;
    private const int ProbeBytes = HeaderBytes + 12;
    private const int ProbeReplyBytes = HeaderBytes + 28;
    private const int FeedbackFixedBytes = HeaderBytes + 8 + 2;
    private const int RecoverBytes = HeaderBytes + 12;
    private const byte KeyFlag = 0b01;
    private const byte RecoveryFlag = 0b10;

    public static MediaRejection Parse(ReadOnlySpan<byte> plaintext, out MediaMessage message)
    {
        message = default;
        if (plaintext.Length < HeaderBytes)
        {
            return MediaRejection.Short;
        }
        if (plaintext[0] != Magic0 || plaintext[1] != Magic1)
        {
            return MediaRejection.Magic;
        }
        if (plaintext[2] != Version)
        {
            return MediaRejection.Version;
        }
        ReadOnlySpan<byte> body = plaintext[HeaderBytes..];
        return (MediaType)plaintext[3] switch
        {
            MediaType.Control => ParseControl(plaintext, body, out message),
            MediaType.Media => ParseMedia(plaintext, body, out message),
            MediaType.Timing => ParseTiming(plaintext, body, out message),
            MediaType.Probe => ParseProbe(plaintext, body, out message),
            MediaType.ProbeReply => ParseProbeReply(plaintext, body, out message),
            MediaType.Feedback => ParseFeedback(plaintext, body, out message),
            MediaType.Recover => ParseRecover(plaintext, body, out message),
            MediaType.Keepalive => ParseKeepalive(plaintext, out message),
            _ => MediaRejection.Type,
        };
    }

    private static MediaRejection ParseControl(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> body, out MediaMessage message)
    {
        message = default;
        if (plaintext.Length < ControlBytes)
        {
            return MediaRejection.Length;
        }
        uint sequence = BinaryPrimitives.ReadUInt32BigEndian(body);
        ReadOnlySpan<byte> records = body[8..];
        var reader = new RecordReader(records);
        while (true)
        {
            MediaRejection rejection = reader.Next(out _, out bool done);
            if (rejection != MediaRejection.None)
            {
                return rejection;
            }
            if (done)
            {
                break;
            }
        }
        if (sequence == 0 && !records.IsEmpty)
        {
            return MediaRejection.ControlSequence;
        }
        message = new MediaMessage
        {
            Type = MediaType.Control,
            Sequence = sequence,
            Ack = BinaryPrimitives.ReadUInt32BigEndian(body[4..]),
            Records = records,
        };
        return MediaRejection.None;
    }

    private static MediaRejection ParseMedia(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> body, out MediaMessage message)
    {
        message = default;
        if (plaintext.Length < MediaLimits.MediaHeaderBytes)
        {
            return MediaRejection.Length;
        }
        byte block = body[4];
        byte blocks = body[5];
        byte shard = body[6];
        byte k = body[7];
        byte m = body[8];
        byte flags = body[9];
        uint reference = BinaryPrimitives.ReadUInt32BigEndian(body[10..]);
        uint frameBytes = BinaryPrimitives.ReadUInt32BigEndian(body[14..]);
        int shardBytes = BinaryPrimitives.ReadUInt16BigEndian(body[18..]);
        if (k == 0)
        {
            return MediaRejection.MediaK;
        }
        if (k + m > MediaLimits.MaxShards)
        {
            return MediaRejection.MediaShards;
        }
        if (shard >= k + m)
        {
            return MediaRejection.MediaShard;
        }
        if (blocks == 0 || block >= blocks)
        {
            return MediaRejection.MediaBlock;
        }
        if (shardBytes is 0 or > MediaLimits.MaxShardBytes)
        {
            return MediaRejection.MediaShardBytes;
        }
        if (shardBytes != plaintext.Length - MediaLimits.MediaHeaderBytes)
        {
            return MediaRejection.MediaLength;
        }
        if (frameBytes is 0 or > MediaLimits.MaxFrameBytes)
        {
            return MediaRejection.MediaFrameBytes;
        }
        if (frameBytes > (long)blocks * MediaLimits.MaxBlockShards * shardBytes)
        {
            return MediaRejection.MediaFrameBound;
        }
        if ((flags & ~(KeyFlag | RecoveryFlag)) != 0)
        {
            return MediaRejection.MediaFlags;
        }
        if (flags == (KeyFlag | RecoveryFlag))
        {
            return MediaRejection.MediaKind;
        }
        message = new MediaMessage
        {
            Type = MediaType.Media,
            Frame = BinaryPrimitives.ReadUInt32BigEndian(body),
            Block = block,
            Blocks = blocks,
            Shard = shard,
            DataShards = k,
            ParityShards = m,
            Key = (flags & KeyFlag) != 0,
            Recovery = (flags & RecoveryFlag) != 0,
            Reference = reference,
            FrameBytes = frameBytes,
            Payload = plaintext[MediaLimits.MediaHeaderBytes..],
        };
        return MediaRejection.None;
    }

    private static MediaRejection ParseTiming(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> body, out MediaMessage message)
    {
        message = default;
        if (body.Length > 4 && body[4] > (byte)TimingOutcome.EncodeFailed)
        {
            return MediaRejection.TimingOutcome;
        }
        if (plaintext.Length != TimingBytes)
        {
            return MediaRejection.Length;
        }
        message = new MediaMessage
        {
            Type = MediaType.Timing,
            Frame = BinaryPrimitives.ReadUInt32BigEndian(body),
            Outcome = (TimingOutcome)body[4],
            CaptureNs = BinaryPrimitives.ReadInt64BigEndian(body[5..]),
            EncodedNs = BinaryPrimitives.ReadInt64BigEndian(body[13..]),
            SentNs = BinaryPrimitives.ReadInt64BigEndian(body[21..]),
        };
        return MediaRejection.None;
    }

    private static MediaRejection ParseProbe(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> body, out MediaMessage message)
    {
        message = default;
        if (plaintext.Length != ProbeBytes)
        {
            return MediaRejection.Length;
        }
        message = new MediaMessage
        {
            Type = MediaType.Probe,
            Sequence = BinaryPrimitives.ReadUInt32BigEndian(body),
            T1 = BinaryPrimitives.ReadInt64BigEndian(body[4..]),
        };
        return MediaRejection.None;
    }

    private static MediaRejection ParseProbeReply(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> body, out MediaMessage message)
    {
        message = default;
        if (plaintext.Length != ProbeReplyBytes)
        {
            return MediaRejection.Length;
        }
        message = new MediaMessage
        {
            Type = MediaType.ProbeReply,
            Sequence = BinaryPrimitives.ReadUInt32BigEndian(body),
            T1 = BinaryPrimitives.ReadInt64BigEndian(body[4..]),
            T2 = BinaryPrimitives.ReadInt64BigEndian(body[12..]),
            T3 = BinaryPrimitives.ReadInt64BigEndian(body[20..]),
        };
        return MediaRejection.None;
    }

    // The received bitmap holds packet first + i at bit i % 8 of byte i / 8; the padding bits are not read.
    private static MediaRejection ParseFeedback(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> body, out MediaMessage message)
    {
        message = default;
        if (plaintext.Length < FeedbackFixedBytes)
        {
            return MediaRejection.Length;
        }
        int count = BinaryPrimitives.ReadUInt16BigEndian(body[8..]);
        if (count is 0 or > MediaLimits.MaxFeedbackCount)
        {
            return MediaRejection.FeedbackCount;
        }
        int bitmapBytes = (count + 7) / 8;
        ReadOnlySpan<byte> rest = body[10..];
        if (rest.Length < bitmapBytes + 8 + 4)
        {
            return MediaRejection.Length;
        }
        ReadOnlySpan<byte> received = rest[..bitmapBytes];
        int set = 0;
        for (int i = 0; i < count; i++)
        {
            if ((received[i >> 3] & (1 << (i & 7))) != 0)
            {
                set++;
            }
        }
        int deltaBytes = rest.Length - bitmapBytes - 8 - 4;
        if (deltaBytes != 2 * set)
        {
            return MediaRejection.FeedbackDeltas;
        }
        message = new MediaMessage
        {
            Type = MediaType.Feedback,
            FirstPacket = BinaryPrimitives.ReadUInt64BigEndian(body),
            Count = (ushort)count,
            Received = received,
            BaseArrivalNs = BinaryPrimitives.ReadInt64BigEndian(rest[bitmapBytes..]),
            Deltas = rest.Slice(bitmapBytes + 8, deltaBytes),
            NewestDecoded = BinaryPrimitives.ReadUInt32BigEndian(rest[(bitmapBytes + 8 + deltaBytes)..]),
        };
        return MediaRejection.None;
    }

    private static MediaRejection ParseRecover(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> body, out MediaMessage message)
    {
        message = default;
        if (plaintext.Length != RecoverBytes)
        {
            return MediaRejection.Length;
        }
        message = new MediaMessage
        {
            Type = MediaType.Recover,
            FirstUndecodable = BinaryPrimitives.ReadUInt32BigEndian(body),
            NewestDecoded = BinaryPrimitives.ReadUInt32BigEndian(body[4..]),
            NewestDeclared = BinaryPrimitives.ReadUInt32BigEndian(body[8..]),
        };
        return MediaRejection.None;
    }

    private static MediaRejection ParseKeepalive(ReadOnlySpan<byte> plaintext, out MediaMessage message)
    {
        message = default;
        if (plaintext.Length != HeaderBytes)
        {
            return MediaRejection.Length;
        }
        message = new MediaMessage { Type = MediaType.Keepalive };
        return MediaRejection.None;
    }
}
