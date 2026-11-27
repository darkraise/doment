using Doment.Core.Transport;
using Doment.Protocol.Skeleton;

namespace Doment.Core.Tests;

public sealed class FragmenterTests
{
    private static SortedSet<int> Lengths()
    {
        var lengths = new SortedSet<int> { 1, 2, 1179, 1180, 1181, 2359, 2360, 2361, 16384, 262144 };
        for (int m = SkeletonLimits.MaxPayload; m <= SkeletonLimits.MaxFrameBytes; m += SkeletonLimits.MaxPayload)
        {
            lengths.Add(m - 1);
            lengths.Add(m);
            if (m + 1 <= SkeletonLimits.MaxFrameBytes)
            {
                lengths.Add(m + 1);
            }
        }

        return lengths;
    }

    [Fact]
    public void EveryLengthRoundTrips()
    {
        var datagram = new byte[SkeletonLimits.MaxDatagram];
        foreach (int length in Lengths())
        {
            var frame = new byte[length];
            new Random(length).NextBytes(frame);
            var sink = new RecordingSink();
            var reassembler = new Reassembler(10, length, sink);

            int count = Fragmenter.Count(length);

            Assert.Equal((length + 1179) / 1180, count);
            for (int i = 0; i < count; i++)
            {
                int n = Fragmenter.Write(datagram, 0x11223344, 3, frame, i);
                Assert.True(n <= SkeletonLimits.MaxDatagram, $"length {length} fragment {i} is {n} bytes");
                Assert.Equal(Rejection.None, SkeletonParser.Parse(datagram.AsSpan(0, n), out var message));
                Assert.Equal(Rejection.None, reassembler.Offer(message));
            }

            Assert.Single(sink.Frames);
            Assert.Equal(3u, sink.Frames[0].Number);
            Assert.True(frame.AsSpan().SequenceEqual(sink.Frames[0].Bytes), $"length {length} came back different");
            Assert.Equal(1, reassembler.Complete);
        }
    }
}

internal sealed class RecordingSink(bool verdict = true) : IFrameSink
{
    public List<(uint Number, byte[] Bytes)> Frames { get; } = [];

    public bool Frame(uint frameNumber, ReadOnlySpan<byte> bytes)
    {
        Frames.Add((frameNumber, bytes.ToArray()));
        return verdict;
    }
}
