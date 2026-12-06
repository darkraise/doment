using System.Buffers.Binary;
using Doment.Protocol.Media;

namespace Doment.Protocol.Skeleton;

public static class SkeletonWriter
{
    public static int WriteHello(Span<byte> destination, uint session, StreamParameters parameters) =>
        WriteParameters(destination, MessageType.Hello, session, parameters);

    public static int WriteAccept(Span<byte> destination, uint session, StreamParameters parameters) =>
        WriteParameters(destination, MessageType.Accept, session, parameters);

    public static int WriteBusy(Span<byte> destination, uint session, BusyReason reason)
    {
        Span<byte> body = Header(destination, MessageType.Busy, session, 9);
        body[0] = (byte)reason;
        return 9;
    }

    public static int WriteFragment(
        Span<byte> destination,
        uint session,
        uint frameNumber,
        uint frameLength,
        ushort index,
        ushort count,
        ReadOnlySpan<byte> payload
    )
    {
        if (payload.Length > SkeletonLimits.MaxPayload)
        {
            throw new ArgumentException("payload above the maximum", nameof(payload));
        }

        int total = SkeletonLimits.FragmentHeaderBytes + payload.Length;
        Span<byte> body = Header(destination, MessageType.Fragment, session, total);
        BinaryPrimitives.WriteUInt32BigEndian(body, frameNumber);
        BinaryPrimitives.WriteUInt32BigEndian(body[4..], frameLength);
        BinaryPrimitives.WriteUInt16BigEndian(body[8..], index);
        BinaryPrimitives.WriteUInt16BigEndian(body[10..], count);
        payload.CopyTo(body[12..]);
        return total;
    }

    public static int WriteEnd(
        Span<byte> destination,
        uint session,
        uint framesSent,
        uint ringDrops,
        uint encodeFailures,
        EndReason reason
    )
    {
        Span<byte> body = Header(destination, MessageType.End, session, 21);
        BinaryPrimitives.WriteUInt32BigEndian(body, framesSent);
        BinaryPrimitives.WriteUInt32BigEndian(body[4..], ringDrops);
        BinaryPrimitives.WriteUInt32BigEndian(body[8..], encodeFailures);
        body[12] = (byte)reason;
        return 21;
    }

    public static int WriteTiming(
        Span<byte> destination,
        uint session,
        uint frameNumber,
        ulong captureNs,
        ulong encodedNs,
        ulong sentNs
    )
    {
        Span<byte> body = Header(destination, MessageType.Timing, session, 36);
        BinaryPrimitives.WriteUInt32BigEndian(body, frameNumber);
        BinaryPrimitives.WriteUInt64BigEndian(body[4..], captureNs);
        BinaryPrimitives.WriteUInt64BigEndian(body[12..], encodedNs);
        BinaryPrimitives.WriteUInt64BigEndian(body[20..], sentNs);
        return 36;
    }

    public static int WriteProbe(Span<byte> destination, uint session, uint sequence, ulong t1)
    {
        Span<byte> body = Header(destination, MessageType.Probe, session, 20);
        BinaryPrimitives.WriteUInt32BigEndian(body, sequence);
        BinaryPrimitives.WriteUInt64BigEndian(body[4..], t1);
        return 20;
    }

    public static int WriteProbeReply(Span<byte> destination, uint session, uint sequence, ulong t1, ulong t2, ulong t3)
    {
        Span<byte> body = Header(destination, MessageType.ProbeReply, session, 36);
        BinaryPrimitives.WriteUInt32BigEndian(body, sequence);
        BinaryPrimitives.WriteUInt64BigEndian(body[4..], t1);
        BinaryPrimitives.WriteUInt64BigEndian(body[12..], t2);
        BinaryPrimitives.WriteUInt64BigEndian(body[20..], t3);
        return 36;
    }

    public static int WriteBye(Span<byte> destination, uint session)
    {
        Header(destination, MessageType.Bye, session, SkeletonLimits.HeaderBytes);
        return SkeletonLimits.HeaderBytes;
    }

    public static int WriteKeepalive(Span<byte> destination, uint session)
    {
        Header(destination, MessageType.Keepalive, session, SkeletonLimits.HeaderBytes);
        return SkeletonLimits.HeaderBytes;
    }

    private static int WriteParameters(Span<byte> destination, MessageType type, uint session, StreamParameters parameters)
    {
        Span<byte> body = Header(destination, type, session, 18);
        BinaryPrimitives.WriteUInt32BigEndian(body, parameters.Frames);
        BinaryPrimitives.WriteUInt16BigEndian(body[4..], parameters.FramesPerSecond);
        BinaryPrimitives.WriteUInt16BigEndian(body[6..], parameters.Width);
        BinaryPrimitives.WriteUInt16BigEndian(body[8..], parameters.Height);
        return 18;
    }

    private static Span<byte> Header(Span<byte> destination, MessageType type, uint session, int total)
    {
        if (destination.Length < total)
        {
            throw new ArgumentException($"{type} needs {total} bytes", nameof(destination));
        }

        destination[0] = SkeletonParser.Magic0;
        destination[1] = SkeletonParser.Magic1;
        destination[2] = SkeletonParser.Version;
        destination[3] = (byte)type;
        BinaryPrimitives.WriteUInt32BigEndian(destination[4..], session);
        return destination[SkeletonLimits.HeaderBytes..total];
    }
}
