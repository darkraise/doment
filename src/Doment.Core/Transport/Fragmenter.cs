using Doment.Protocol.Skeleton;

namespace Doment.Core.Transport;

public static class Fragmenter
{
    public static int Count(int frameLength) => (frameLength + SkeletonLimits.MaxPayload - 1) / SkeletonLimits.MaxPayload;

    public static int Write(Span<byte> datagram, uint session, uint frameNumber, ReadOnlySpan<byte> frame, int index)
    {
        int start = index * SkeletonLimits.MaxPayload;
        int length = Math.Min(frame.Length - start, SkeletonLimits.MaxPayload);
        return SkeletonWriter.WriteFragment(
            datagram,
            session,
            frameNumber,
            (uint)frame.Length,
            (ushort)index,
            (ushort)Count(frame.Length),
            frame.Slice(start, length)
        );
    }
}
