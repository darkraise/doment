using System.Buffers.Binary;
using Doment.Protocol.Media;

namespace Doment.Protocol.Skeleton;

public static class SkeletonParser
{
    internal const byte Magic0 = 0x44;
    internal const byte Magic1 = 0x4D;
    internal const byte Version = 0;

    public static Rejection Parse(ReadOnlySpan<byte> datagram, out SkeletonMessage message)
    {
        message = default;
        if (datagram.Length < SkeletonLimits.HeaderBytes)
        {
            return Rejection.Short;
        }

        if (datagram[0] != Magic0 || datagram[1] != Magic1)
        {
            return Rejection.Magic;
        }

        if (datagram[2] != Version)
        {
            return Rejection.Version;
        }

        byte type = datagram[3];
        if (type is < (byte)MessageType.Hello or > (byte)MessageType.ProbeReply)
        {
            return Rejection.Type;
        }

        var kind = (MessageType)type;
        if (
            datagram.Length > SkeletonLimits.MaxDatagram
            || (kind == MessageType.Fragment && datagram.Length < SkeletonLimits.FragmentHeaderBytes)
        )
        {
            return Rejection.Length;
        }

        uint session = BinaryPrimitives.ReadUInt32BigEndian(datagram[4..]);
        ReadOnlySpan<byte> body = datagram[SkeletonLimits.HeaderBytes..];
        return kind switch
        {
            MessageType.Hello or MessageType.Accept => ParseParameters(kind, session, datagram, body, out message),
            MessageType.Busy => ParseBusy(session, datagram, body, out message),
            MessageType.Fragment => ParseFragment(session, body, out message),
            MessageType.End => ParseEnd(session, datagram, body, out message),
            MessageType.Timing => ParseTiming(session, datagram, body, out message),
            MessageType.Probe or MessageType.ProbeReply => ParseProbe(kind, session, datagram, body, out message),
            _ => ParseEmpty(kind, session, datagram, out message),
        };
    }

    private static Rejection ParseParameters(
        MessageType kind,
        uint session,
        ReadOnlySpan<byte> datagram,
        ReadOnlySpan<byte> body,
        out SkeletonMessage message
    )
    {
        message = default;
        if (datagram.Length != 18)
        {
            return Rejection.Length;
        }

        var parameters = new StreamParameters(
            BinaryPrimitives.ReadUInt32BigEndian(body),
            BinaryPrimitives.ReadUInt16BigEndian(body[4..]),
            BinaryPrimitives.ReadUInt16BigEndian(body[6..]),
            BinaryPrimitives.ReadUInt16BigEndian(body[8..])
        );
        if (kind == MessageType.Accept && !parameters.InBounds)
        {
            return Rejection.AcceptBounds;
        }

        message = new SkeletonMessage
        {
            Type = kind,
            Session = session,
            Parameters = parameters,
        };
        return Rejection.None;
    }

    private static Rejection ParseBusy(
        uint session,
        ReadOnlySpan<byte> datagram,
        ReadOnlySpan<byte> body,
        out SkeletonMessage message
    )
    {
        message = default;
        if (datagram.Length != 9)
        {
            return Rejection.Length;
        }

        byte reason = body[0];
        if (reason is < (byte)BusyReason.Busy or > (byte)BusyReason.CaptureUnavailable)
        {
            return Rejection.BusyReason;
        }

        message = new SkeletonMessage
        {
            Type = MessageType.Busy,
            Session = session,
            Busy = (BusyReason)reason,
        };
        return Rejection.None;
    }

    private static Rejection ParseFragment(uint session, ReadOnlySpan<byte> body, out SkeletonMessage message)
    {
        message = default;
        uint frameNumber = BinaryPrimitives.ReadUInt32BigEndian(body);
        uint frameLength = BinaryPrimitives.ReadUInt32BigEndian(body[4..]);
        ushort index = BinaryPrimitives.ReadUInt16BigEndian(body[8..]);
        ushort count = BinaryPrimitives.ReadUInt16BigEndian(body[10..]);
        ReadOnlySpan<byte> payload = body[12..];
        if (frameLength is 0 or > SkeletonLimits.MaxFrameBytes)
        {
            return Rejection.FragmentLength;
        }

        int length = (int)frameLength;
        if (count != (length + SkeletonLimits.MaxPayload - 1) / SkeletonLimits.MaxPayload)
        {
            return Rejection.FragmentCount;
        }

        if (index >= count)
        {
            return Rejection.FragmentIndex;
        }

        int start = index * SkeletonLimits.MaxPayload;
        if (payload.Length != Math.Min(length - start, SkeletonLimits.MaxPayload))
        {
            return Rejection.FragmentPayload;
        }

        message = new SkeletonMessage
        {
            Type = MessageType.Fragment,
            Session = session,
            FrameNumber = frameNumber,
            FrameLength = frameLength,
            FragmentIndex = index,
            FragmentCount = count,
            Payload = payload,
        };
        return Rejection.None;
    }

    private static Rejection ParseEnd(
        uint session,
        ReadOnlySpan<byte> datagram,
        ReadOnlySpan<byte> body,
        out SkeletonMessage message
    )
    {
        message = default;
        if (datagram.Length != 21)
        {
            return Rejection.Length;
        }

        byte reason = body[12];
        if (reason is < (byte)EndReason.Done or > (byte)EndReason.CaptureStalled)
        {
            return Rejection.EndReason;
        }

        message = new SkeletonMessage
        {
            Type = MessageType.End,
            Session = session,
            FramesSent = BinaryPrimitives.ReadUInt32BigEndian(body),
            RingDrops = BinaryPrimitives.ReadUInt32BigEndian(body[4..]),
            EncodeFailures = BinaryPrimitives.ReadUInt32BigEndian(body[8..]),
            End = (EndReason)reason,
        };
        return Rejection.None;
    }

    private static Rejection ParseTiming(
        uint session,
        ReadOnlySpan<byte> datagram,
        ReadOnlySpan<byte> body,
        out SkeletonMessage message
    )
    {
        message = default;
        if (datagram.Length != 36)
        {
            return Rejection.Length;
        }

        message = new SkeletonMessage
        {
            Type = MessageType.Timing,
            Session = session,
            FrameNumber = BinaryPrimitives.ReadUInt32BigEndian(body),
            CaptureNs = BinaryPrimitives.ReadUInt64BigEndian(body[4..]),
            EncodedNs = BinaryPrimitives.ReadUInt64BigEndian(body[12..]),
            SentNs = BinaryPrimitives.ReadUInt64BigEndian(body[20..]),
        };
        return Rejection.None;
    }

    private static Rejection ParseProbe(
        MessageType kind,
        uint session,
        ReadOnlySpan<byte> datagram,
        ReadOnlySpan<byte> body,
        out SkeletonMessage message
    )
    {
        message = default;
        bool reply = kind == MessageType.ProbeReply;
        if (datagram.Length != (reply ? 36 : 20))
        {
            return Rejection.Length;
        }

        message = new SkeletonMessage
        {
            Type = kind,
            Session = session,
            ProbeSequence = BinaryPrimitives.ReadUInt32BigEndian(body),
            T1 = BinaryPrimitives.ReadUInt64BigEndian(body[4..]),
            T2 = reply ? BinaryPrimitives.ReadUInt64BigEndian(body[12..]) : 0,
            T3 = reply ? BinaryPrimitives.ReadUInt64BigEndian(body[20..]) : 0,
        };
        return Rejection.None;
    }

    private static Rejection ParseEmpty(MessageType kind, uint session, ReadOnlySpan<byte> datagram, out SkeletonMessage message)
    {
        message = default;
        if (datagram.Length != SkeletonLimits.HeaderBytes)
        {
            return Rejection.Length;
        }

        message = new SkeletonMessage { Type = kind, Session = session };
        return Rejection.None;
    }
}
