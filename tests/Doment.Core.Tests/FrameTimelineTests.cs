using Doment.Core.Timing;
using Doment.Core.Transport;
using Doment.Protocol.Media;

namespace Doment.Core.Tests;

public sealed class FrameTimelineTests
{
    private const long Ms = 1_000_000;
    private const long Offset = 5_000_000_000;
    private static readonly OffsetEstimate Estimate = new(Offset, Ms, 2 * Ms);

    // Frame k is captured at host instant Offset + capture, encoded 2 ms later, sent 1 ms after that, completes at the
    // client 4 ms after it was sent and is decoded 1 ms later.
    private static void Arrive(FrameTimeline timeline, uint frame, long captureMs, OffsetEstimate? estimate = null)
    {
        long capture = captureMs * Ms;
        timeline.HostInstants(frame, Offset + capture, Offset + capture + 2 * Ms, Offset + capture + 3 * Ms);
        timeline.Completed(frame, capture + 7 * Ms, estimate ?? Estimate);
        timeline.Decoded(frame, capture + 8 * Ms);
    }

    private static void Refresh(FrameTimeline timeline, long atMs, uint frame, bool isNew) =>
        timeline.Refreshed(atMs * Ms, frame, isNew);

    private static string ClassOf(TimelineSummary summary, uint frame) => summary.Frames.Single(f => f.Frame == frame).Class;

    [Theory]
    [InlineData("on-time-and-late")]
    [InlineData("no-timing")]
    [InlineData("no-estimate")]
    [InlineData("late-estimate")]
    [InlineData("replaced")]
    [InlineData("decode-failed")]
    [InlineData("end-counts")]
    [InlineData("device-lost")]
    public void Delivery(string row)
    {
        var timeline = new FrameTimeline(20, 33);
        EndCounts? end = null;
        switch (row)
        {
            case "on-time-and-late":
                Arrive(timeline, 0, 0);
                Arrive(timeline, 1, 20);
                Arrive(timeline, 2, 40);
                Arrive(timeline, 3, 45);
                Refresh(timeline, 10, 0, true);
                Refresh(timeline, 30, 0, false);
                Refresh(timeline, 50, 1, true);
                Refresh(timeline, 70, 1, false);
                Refresh(timeline, 90, 2, true);
                Refresh(timeline, 110, 3, true);
                Refresh(timeline, 130, 3, false);
                break;
            case "no-timing":
                timeline.Completed(0, 7 * Ms, Estimate);
                timeline.Decoded(0, 8 * Ms);
                Refresh(timeline, 10, 0, true);
                break;
            case "no-estimate":
                timeline.HostInstants(0, Offset, Offset + 2 * Ms, Offset + 3 * Ms);
                timeline.Completed(0, 7 * Ms, null);
                timeline.Decoded(0, 8 * Ms);
                Refresh(timeline, 10, 0, true);
                break;
            case "late-estimate":
                for (uint f = 0; f < 6; f++)
                {
                    long capture = f * 17 * Ms;
                    timeline.HostInstants(f, Offset + capture, Offset + capture + 2 * Ms, Offset + capture + 3 * Ms);
                    timeline.Completed(f, capture + 7 * Ms, f < 3 ? null : Estimate);
                    timeline.Decoded(f, capture + 8 * Ms);
                    Refresh(timeline, (f * 17) + 10, f, true);
                }
                break;
            case "replaced":
                Arrive(timeline, 0, 0);
                Arrive(timeline, 1, 2);
                Refresh(timeline, 10, 1, true);
                Arrive(timeline, 3, 20);
                Refresh(timeline, 30, 3, true);
                Arrive(timeline, 2, 22);
                Refresh(timeline, 50, 3, false);
                break;
            case "decode-failed":
                Arrive(timeline, 0, 0);
                timeline.HostInstants(1, Offset + 17 * Ms, Offset + 19 * Ms, Offset + 20 * Ms);
                timeline.Completed(1, 24 * Ms, Estimate);
                timeline.DecodeFailed(1);
                Refresh(timeline, 10, 0, true);
                Refresh(timeline, 30, 0, false);
                break;
            case "end-counts":
            case "device-lost":
                for (uint f = 0; f < 8; f++)
                {
                    Arrive(timeline, f, f * 17);
                    Refresh(timeline, (f * 17) + 10, f, true);
                }
                end = new EndCounts(10, 2, 1, row == "end-counts" ? EndReason.Done : EndReason.DeviceLost);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(row), row, null);
        }

        TimelineSummary summary = timeline.Summarize(end, 15);

        Assert.Equal(summary.Shown, summary.OnTime + summary.Late + summary.Untimed);
        if (end is null)
        {
            Assert.Null(summary.Captured);
            Assert.Null(summary.Skipped);
            Assert.Null(summary.Dropped);
            Assert.Null(summary.RingDrops);
            Assert.Null(summary.EncodeFailed);
            Assert.Null(summary.LostInNetwork);
        }
        else
        {
            long dropped = summary.RingDrops!.Value + summary.EncodeFailed!.Value + summary.LostInNetwork!.Value;
            Assert.Equal(summary.Dropped, dropped + summary.DecodeFailed + summary.Replaced);
            Assert.Equal(summary.Captured - summary.Shown, summary.Dropped);
        }

        switch (row)
        {
            case "on-time-and-late":
                Assert.Equal(["onTime", "onTime", "onTime", "late"], summary.Frames.Select(f => f.Class));
                Assert.Equal(6, summary.Refreshes);
                Assert.Equal(2, summary.Duplicated);
                Assert.Equal(4, summary.EndToEnd.Count);
                break;
            case "no-timing":
                Assert.Equal("untimed", ClassOf(summary, 0));
                Assert.Equal(0, summary.EndToEnd.Count);
                Assert.Equal(0, summary.TimingsReceived);
                break;
            case "no-estimate":
                Assert.Equal(1, summary.Untimed);
                Assert.Equal(0, summary.EndToEnd.Count);
                Assert.Equal(0, summary.Encode.Count);
                Assert.Null(summary.FinalEstimate);
                Assert.Null(summary.MaxBoundNs);
                break;
            case "late-estimate":
                Assert.Equal(6, summary.OnTime);
                Assert.Equal(6, summary.EndToEnd.Count);
                Assert.All(summary.Frames, f => Assert.Equal(Offset, f.OffsetNs));
                break;
            case "replaced":
                Assert.Equal("replaced", ClassOf(summary, 0));
                Assert.Equal("replaced", ClassOf(summary, 2));
                Assert.Equal("onTime", ClassOf(summary, 1));
                Assert.Equal(2, summary.Replaced);
                Assert.Equal(2, summary.Shown);
                break;
            case "decode-failed":
                Assert.Equal("decodeFailed", ClassOf(summary, 1));
                Assert.Equal(1, summary.DecodeFailed);
                break;
            case "end-counts":
                Assert.Equal(2, summary.LostInNetwork);
                Assert.Equal(13, summary.Captured);
                Assert.Equal(2, summary.Skipped);
                Assert.Equal(5, summary.Dropped);
                break;
            default:
                Assert.Null(summary.Skipped);
                Assert.Equal(13, summary.Captured);
                break;
        }
    }

    [Fact]
    public void SevenClasses()
    {
        var timeline = new FrameTimeline(20, 33);
        for (uint f = 0; f < 8; f++)
        {
            Arrive(timeline, f, f * 17);
            Refresh(timeline, (f * 17) + 10, f, true);
        }

        TimelineSummary summary = timeline.Summarize(
            new EndCounts(10, 2, 1, EndReason.Done) { CongestionSkips = 3 },
            20,
            referenceLost: 1
        );

        Assert.Equal(16, summary.Captured);
        Assert.Equal(4, summary.Skipped);
        Assert.Equal(8, summary.Shown);
        Assert.Equal(8, summary.Dropped);
        Assert.Equal(2, summary.RingDrops);
        Assert.Equal(1, summary.EncodeFailed);
        Assert.Equal(1, summary.LostInNetwork);
        Assert.Equal(0, summary.DecodeFailed);
        Assert.Equal(0, summary.Replaced);
        Assert.Equal<long?>(2 + 1 + 3 + 1 + 1 + 0 + 0, summary.Dropped);
    }

    [Fact]
    public void Stages()
    {
        TimelineSummary after = Run(timingFirst: false, twice: false);
        TimelineSummary before = Run(timingFirst: true, twice: false);
        TimelineSummary repeated = Run(timingFirst: true, twice: true);

        Assert.Equal(new StageStats(2, 2 * Ms, 2 * Ms, 2 * Ms, 2 * Ms), after.Encode);
        Assert.Equal(new StageStats(2, Ms, Ms, Ms, Ms), after.Send);
        Assert.Equal(new StageStats(2, 4 * Ms, 4 * Ms, 4 * Ms, 4 * Ms), after.Receive);
        Assert.Equal(new StageStats(2, Ms, Ms, Ms, Ms), after.Decode);
        Assert.Equal(new StageStats(2, 2 * Ms, 3 * Ms, 2 * Ms, 3 * Ms), after.Present);
        Assert.Equal(new StageStats(2, 10 * Ms, 11 * Ms, 10 * Ms, 11 * Ms), after.EndToEnd);
        foreach (FrameRecord f in after.Frames)
        {
            long stages =
                (f.EncodedNs - f.CaptureNs)
                    + (f.SentNs - f.EncodedNs)
                    + (f.ReceivedNs - f.SentNs)
                    + (f.DecodedNs - f.ReceivedNs)
                    + (f.PresentedNs - f.DecodedNs)
                ?? 0;
            Assert.Equal(f.PresentedNs - f.CaptureNs, stages);
        }
        Assert.Equal(2, after.TimingsReceived);
        Assert.Equal(3 * Ms, after.MaxBoundNs);
        Assert.Equal(new OffsetEstimate(Offset, Ms / 2, Ms), after.FinalEstimate);
        foreach (TimelineSummary other in new[] { before, repeated })
        {
            Assert.Equal(after.EndToEnd, other.EndToEnd);
            Assert.Equal(after.Receive, other.Receive);
            Assert.Equal(after.TimingsReceived, other.TimingsReceived);
            Assert.Equal(after.Frames, other.Frames);
        }

        static TimelineSummary Run(bool timingFirst, bool twice)
        {
            var timeline = new FrameTimeline(4, 33);
            OffsetEstimate[] estimates = [new(Offset, 3 * Ms, 6 * Ms), new(Offset, Ms / 2, Ms)];
            for (uint f = 0; f < 2; f++)
            {
                long capture = f * 17 * Ms;
                void Host() => timeline.HostInstants(f, Offset + capture, Offset + capture + 2 * Ms, Offset + capture + 3 * Ms);
                if (timingFirst)
                {
                    Host();
                }
                timeline.Completed(f, capture + 7 * Ms, estimates[f]);
                if (!timingFirst)
                {
                    Host();
                }
                if (twice)
                {
                    timeline.HostInstants(f, 1, 2, 3);
                }
                timeline.Decoded(f, capture + 8 * Ms);
                timeline.Refreshed(capture + ((10 + f) * Ms), f, true);
            }
            return timeline.Summarize(new EndCounts(2, 0, 0, EndReason.Done), 2);
        }
    }

    [Fact]
    public void encoded_to_received_counts_verified_frames()
    {
        var timeline = new FrameTimeline(4, 33);
        long[] encodedMs = [1, 2, 3];
        long[] receivedMs = [5, 6, 30];
        for (uint f = 0; f < 3; f++)
        {
            long encoded = Offset + encodedMs[f] * Ms;
            timeline.HostInstants(f, encoded - Ms / 2, encoded, encoded + Ms / 4);
            timeline.Completed(f, receivedMs[f] * Ms, Estimate);
        }

        timeline.Verified(0, Offset + Ms / 2);
        timeline.Decoded(0, 7 * Ms);
        timeline.Refreshed(8 * Ms, 0, true);
        timeline.Verified(1, Offset + 3 * Ms / 2);
        timeline.Refused(2, FrameVerdict.Corrupt);

        TimelineSummary summary = timeline.Summarize(new EndCounts(3, 0, 0, EndReason.Done), 3);

        Assert.Equal("onTime", ClassOf(summary, 0));
        Assert.Equal("replaced", ClassOf(summary, 1));
        Assert.Equal("corrupt", ClassOf(summary, 2));
        Assert.Equal(2, summary.EncodedToReceived.Count);
        Assert.Equal(4 * Ms, summary.EncodedToReceived.P50Ns);
        Assert.Equal(2, summary.Verified);
        Assert.Equal(1, summary.Corrupt);
        Assert.Equal(1, summary.DecodeFailed);
    }

    // Timing is not protected by error correction, so a verified, shown frame can lack the host's instants, and a run
    // can end before any clock estimate.
    [Fact]
    public void encoded_to_received_leaves_out_untimed_frames()
    {
        var timeline = new FrameTimeline(2, 33);
        timeline.HostInstants(0, Offset + Ms / 2, Offset + Ms, Offset + 2 * Ms);
        for (uint f = 0; f < 2; f++)
        {
            timeline.Completed(f, (5 + f) * Ms, Estimate);
            timeline.Verified(f, Offset + Ms / 2);
            timeline.Decoded(f, (7 + f) * Ms);
            timeline.Refreshed((8 + f) * Ms, f, true);
        }

        TimelineSummary summary = timeline.Summarize(new EndCounts(2, 0, 0, EndReason.Done), 2);

        Assert.Equal("untimed", ClassOf(summary, 1));
        Assert.Equal(1, summary.EncodedToReceived.Count);
        Assert.Equal(4 * Ms, summary.EncodedToReceived.P50Ns);

        var noEstimate = new FrameTimeline(1, 33);
        noEstimate.HostInstants(0, Offset + Ms / 2, Offset + Ms, Offset + 2 * Ms);
        noEstimate.Completed(0, 5 * Ms, null);
        noEstimate.Verified(0, Offset + Ms / 2);
        noEstimate.Decoded(0, 7 * Ms);
        noEstimate.Refreshed(8 * Ms, 0, true);

        Assert.Equal(0, noEstimate.Summarize(new EndCounts(1, 0, 0, EndReason.Done), 1).EncodedToReceived.Count);
    }

    [Fact]
    public void capture_mismatch_counts_differences()
    {
        Assert.Equal(1, Mismatches(inBand: 1_000, timing: 2_000));
        Assert.Equal(0, Mismatches(inBand: 1_000, timing: 1_000));

        static long Mismatches(long inBand, long timing)
        {
            var timeline = new FrameTimeline(1, 33);
            timeline.HostInstants(0, timing, timing + Ms, timing + 2 * Ms);
            timeline.Completed(0, 5 * Ms, Estimate);
            timeline.Verified(0, inBand);
            timeline.Decoded(0, 6 * Ms);
            return timeline.Summarize(new EndCounts(1, 0, 0, EndReason.Done), 1).CaptureMismatch;
        }
    }

    [Fact]
    public void RecordWritesDoNotAllocate()
    {
        var timeline = new FrameTimeline(1_100, 33);
        Cycle(timeline, 0, 100);

        long before = GC.GetAllocatedBytesForCurrentThread();
        Cycle(timeline, 100, 1_100);

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        static void Cycle(FrameTimeline timeline, uint from, uint to)
        {
            for (uint f = from; f < to; f++)
            {
                long capture = f * 17 * Ms;
                timeline.HostInstants(f, Offset + capture, Offset + capture + 2 * Ms, Offset + capture + 3 * Ms);
                timeline.Completed(f, capture + 7 * Ms, Estimate);
                if (f % 10 == 0)
                {
                    timeline.DecodeFailed(f);
                    continue;
                }
                timeline.Decoded(f, capture + 8 * Ms);
                timeline.Refreshed(capture + 10 * Ms, f, true);
                timeline.Refreshed(capture + 12 * Ms, f, false);
            }
        }
    }
}
