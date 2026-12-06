using Doment.Core.Transport;
using Doment.Protocol.Media;
using Doment.Protocol.Skeleton;

namespace Doment.Core.Tests;

public sealed class ReassemblerTests
{
    private const uint Frames = 1000;
    private const int FrameBytes = 2400;

    [Fact]
    public void OrderAndDuplicatesDoNotMatter()
    {
        int frameBytes = new StreamParameters(10, 60, 64, 64).FrameBytes;
        var frame = new byte[frameBytes];
        new Random(64).NextBytes(frame);
        var sink = new RecordingSink();
        var reassembler = new Reassembler(10, frameBytes, sink);
        List<byte[]> fragments = Fragments(frame, 4);
        Assert.Equal(14, fragments.Count);

        for (int i = fragments.Count - 1; i >= 0; i--)
        {
            Offer(reassembler, fragments[i]);
            Offer(reassembler, fragments[i]);
        }

        Assert.Equal(1, reassembler.Complete);
        Assert.Single(sink.Frames);
        Assert.Equal(frame, sink.Frames[0].Bytes);
        Assert.Equal(0, reassembler.Incomplete);
    }

    [Theory]
    [InlineData(nameof(MissingFragmentIsIncompleteWhenFrame64Arrives))]
    [InlineData(nameof(MissingFragmentIsIncompleteAtEnd))]
    [InlineData(nameof(FragmentOfClosedFrameIsLateAndChangesNothingElse))]
    [InlineData(nameof(FragmentOfFrameClosedByEndIsLate))]
    [InlineData(nameof(FragmentOfDeliveredFrameIsLate))]
    [InlineData(nameof(FrameSixtyFourBehindNewestIsLateAndOpensNothing))]
    [InlineData(nameof(FrameSixtyThreeBehindNewestStillCompletes))]
    [InlineData(nameof(FrameCompletedAfterNewerOneIsOutOfOrder))]
    [InlineData(nameof(FrameNumberAtAcceptedCountIsRejected))]
    [InlineData(nameof(FrameLengthOtherThanAcceptedIsRejected))]
    [InlineData(nameof(SinkReturningFalseCountsCorrupt))]
    public void Rules(string rule)
    {
        switch (rule)
        {
            case nameof(MissingFragmentIsIncompleteWhenFrame64Arrives):
                MissingFragmentIsIncompleteWhenFrame64Arrives();
                break;
            case nameof(MissingFragmentIsIncompleteAtEnd):
                MissingFragmentIsIncompleteAtEnd();
                break;
            case nameof(FragmentOfClosedFrameIsLateAndChangesNothingElse):
                FragmentOfClosedFrameIsLateAndChangesNothingElse();
                break;
            case nameof(FragmentOfFrameClosedByEndIsLate):
                FragmentOfFrameClosedByEndIsLate();
                break;
            case nameof(FragmentOfDeliveredFrameIsLate):
                FragmentOfDeliveredFrameIsLate();
                break;
            case nameof(FrameSixtyFourBehindNewestIsLateAndOpensNothing):
                FrameSixtyFourBehindNewestIsLateAndOpensNothing();
                break;
            case nameof(FrameSixtyThreeBehindNewestStillCompletes):
                FrameSixtyThreeBehindNewestStillCompletes();
                break;
            case nameof(FrameCompletedAfterNewerOneIsOutOfOrder):
                FrameCompletedAfterNewerOneIsOutOfOrder();
                break;
            case nameof(FrameNumberAtAcceptedCountIsRejected):
                FrameNumberAtAcceptedCountIsRejected();
                break;
            case nameof(FrameLengthOtherThanAcceptedIsRejected):
                FrameLengthOtherThanAcceptedIsRejected();
                break;
            case nameof(SinkReturningFalseCountsCorrupt):
                SinkReturningFalseCountsCorrupt();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(rule), rule, null);
        }
    }

    private static void MissingFragmentIsIncompleteWhenFrame64Arrives()
    {
        var (reassembler, _) = Create();
        Offer(reassembler, 0, 0, 1);

        Offer(reassembler, 64, 0);

        Assert.Equal(1, reassembler.Incomplete);
        Assert.Equal(0, reassembler.Complete);
    }

    private static void MissingFragmentIsIncompleteAtEnd()
    {
        var (reassembler, sink) = Create();
        Offer(reassembler, 0, 0, 1);

        reassembler.End();

        Assert.Equal(1, reassembler.Incomplete);
        Assert.Empty(sink.Frames);
    }

    private static void FragmentOfClosedFrameIsLateAndChangesNothingElse()
    {
        var (reassembler, sink) = Create();
        Offer(reassembler, 0, 0, 1);
        Offer(reassembler, 70, 0);
        var before = Counters(reassembler);

        Offer(reassembler, 0, 2);

        Assert.Equal(before with { Late = before.Late + 1 }, Counters(reassembler));
        Assert.Empty(sink.Frames);
    }

    private static void FragmentOfFrameClosedByEndIsLate()
    {
        var (reassembler, sink) = Create();
        Offer(reassembler, 0, 0, 1);
        reassembler.End();
        var before = Counters(reassembler);

        Offer(reassembler, 0, 2);

        Assert.Equal(before with { Late = before.Late + 1 }, Counters(reassembler));
        Assert.Empty(sink.Frames);
    }

    private static void FragmentOfDeliveredFrameIsLate()
    {
        var (reassembler, sink) = Create();
        Offer(reassembler, 3, 0, 1, 2);
        var before = Counters(reassembler);

        Offer(reassembler, 3, 1);

        Assert.Equal(before with { Late = before.Late + 1 }, Counters(reassembler));
        Assert.Single(sink.Frames);
    }

    private static void FrameSixtyFourBehindNewestIsLateAndOpensNothing()
    {
        var (reassembler, sink) = Create();
        Offer(reassembler, 100, 0);

        Offer(reassembler, 36, 0, 1, 2);

        Assert.Equal(3, reassembler.Late);
        Assert.Equal(0, reassembler.Complete);
        Assert.Empty(sink.Frames);
        reassembler.End();
        Assert.Equal(1, reassembler.Incomplete);
    }

    private static void FrameSixtyThreeBehindNewestStillCompletes()
    {
        var (reassembler, sink) = Create();
        Offer(reassembler, 100, 0);

        Offer(reassembler, 37, 0, 1, 2);

        Assert.Equal(0, reassembler.Late);
        Assert.Equal(1, reassembler.Complete);
        Assert.Equal(37u, Assert.Single(sink.Frames).Number);
    }

    private static void FrameCompletedAfterNewerOneIsOutOfOrder()
    {
        var (reassembler, sink) = Create();
        Offer(reassembler, 6, 0, 1, 2);

        Offer(reassembler, 5, 0, 1, 2);

        Assert.Equal(1, reassembler.OutOfOrder);
        Assert.Equal(2, reassembler.Complete);
        Assert.Equal([6u, 5u], sink.Frames.Select(f => f.Number));
        Assert.True(sink.Frames[1].Bytes.AsSpan().SequenceEqual(Frame(5)));
    }

    private static void FrameNumberAtAcceptedCountIsRejected()
    {
        var (reassembler, sink) = Create();
        var datagram = new byte[SkeletonLimits.MaxDatagram];
        int n = Fragmenter.Write(datagram, 1, Frames, Frame(0), 0);
        SkeletonParser.Parse(datagram.AsSpan(0, n), out var message);

        Assert.Equal(Rejection.FrameNumber, reassembler.Offer(message));
        Assert.Equal(Counters(Create().Reassembler), Counters(reassembler));
        Assert.Empty(sink.Frames);
    }

    private static void FrameLengthOtherThanAcceptedIsRejected()
    {
        var (reassembler, sink) = Create();
        var datagram = new byte[SkeletonLimits.MaxDatagram];
        int n = Fragmenter.Write(datagram, 1, 0, new byte[FrameBytes - 4], 0);
        SkeletonParser.Parse(datagram.AsSpan(0, n), out var message);

        Assert.Equal(Rejection.FrameSize, reassembler.Offer(message));
        Assert.Equal(Counters(Create().Reassembler), Counters(reassembler));
        Assert.Empty(sink.Frames);
    }

    private static void SinkReturningFalseCountsCorrupt()
    {
        var sink = new RecordingSink(verdict: false);
        var reassembler = new Reassembler(Frames, FrameBytes, sink);

        Offer(reassembler, 2, 0, 1, 2);

        Assert.Equal(1, reassembler.Corrupt);
        Assert.Equal(1, reassembler.Complete);
    }

    private sealed record Snapshot(long Complete, long Incomplete, long Late, long Corrupt, long OutOfOrder);

    private static Snapshot Counters(Reassembler r) => new(r.Complete, r.Incomplete, r.Late, r.Corrupt, r.OutOfOrder);

    private static (Reassembler Reassembler, RecordingSink Sink) Create()
    {
        var sink = new RecordingSink();
        return (new Reassembler(Frames, FrameBytes, sink), sink);
    }

    private static byte[] Frame(uint number)
    {
        var frame = new byte[FrameBytes];
        new Random((int)number).NextBytes(frame);
        return frame;
    }

    private static List<byte[]> Fragments(byte[] frame, uint number)
    {
        var fragments = new List<byte[]>();
        var datagram = new byte[SkeletonLimits.MaxDatagram];
        for (int i = 0; i < Fragmenter.Count(frame.Length); i++)
        {
            int n = Fragmenter.Write(datagram, 1, number, frame, i);
            fragments.Add(datagram[..n]);
        }

        return fragments;
    }

    private static void Offer(Reassembler reassembler, uint number, params int[] indices)
    {
        List<byte[]> fragments = Fragments(Frame(number), number);
        foreach (int i in indices)
        {
            Offer(reassembler, fragments[i]);
        }
    }

    private static void Offer(Reassembler reassembler, byte[] datagram)
    {
        Assert.Equal(Rejection.None, SkeletonParser.Parse(datagram, out var message));
        Assert.Equal(Rejection.None, reassembler.Offer(message));
    }
}
