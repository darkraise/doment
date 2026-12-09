using Doment.Core.Seams;
using Doment.Core.TestStream;
using Doment.Simulation;

namespace Doment.Core.Tests;

public sealed class TraceReplayTests
{
    // 30,000 kbit/s at 120 fps: a budget of 31,250 bytes.
    private const int OwnKbps = 30_000;
    private const int OwnBudget = 31_250;

    [Fact]
    public void a4_scales_by_budget()
    {
        Trace trace = TraceOf(60_000, 100, 31_250, 90_000);

        Assert.Equal([60_000, 100, 31_250, 90_000], Play(trace, 120, OwnKbps, 4 * OwnBudget, 4));
        Assert.Equal([30_000, 50, 15_625, 45_000], Play(trace, 120, 15_000, 4 * 15_625, 4));
        Assert.Equal([6_000, 24, 3_125, 9_000], Play(trace, 120, 3_000, 12_500, 4));
        Assert.Equal([60_000, 100, 31_250, 90_000], Play(trace, 60, 15_000, 4 * OwnBudget, 4));

        Assert.Equal([60_000, 125_000], Play(TraceOf(60_000, 200_000), 120, OwnKbps, 125_000, 2));
    }

    [Fact]
    public void a5_answers_requests()
    {
        var replay = new TraceReplay(TraceOf(60_000, 100, -70_000, 200, 300));

        Assert.Equal(60_000, replay.Next(FrameKind.Key, OwnBudget));
        Assert.Equal(100, replay.Next(FrameKind.Delta, OwnBudget));
        // A recorded key frame reached without a request is a delta of its size.
        Assert.Equal(70_000, replay.Next(FrameKind.Delta, OwnBudget));
        // A key request at position 3 takes the next key size and advances the position by one.
        Assert.Equal(70_000, replay.Next(FrameKind.Key, OwnBudget));
        Assert.Equal(300, replay.Next(FrameKind.Recovery, OwnBudget));
        // After the last frame comes frame 1's size, and the key sizes cycle too.
        Assert.Equal(60_000, replay.Next(FrameKind.Delta, OwnBudget));
        Assert.Equal(60_000, replay.Next(FrameKind.Key, OwnBudget));
        Assert.Equal(70_000, replay.Next(FrameKind.Recovery, OwnBudget));
        // Scaled to half the budget, and a key frame is at least the budget.
        Assert.Equal(100, replay.Next(FrameKind.Delta, OwnBudget / 2));
        Assert.Equal(35_000, replay.Next(FrameKind.Key, OwnBudget / 2));

        var small = new TraceReplay(TraceOf(1_000, 100));
        Assert.Equal(OwnBudget, small.Next(FrameKind.Key, OwnBudget));
    }

    [Fact]
    public void a_trace_without_a_key_frame_is_refused() =>
        Assert.Throws<ArgumentException>(() =>
            new TraceReplay(new Trace("game", 2560, 1440, 120, OwnKbps, "x264", [100, 200], [false, false], null))
        );

    // A16: a 5,400-frame run of a 3,600-frame trace, so the wrap is measured.
    [Fact]
    public void allocates_nothing_per_frame()
    {
        int[] sizes = new int[3600];
        for (int i = 0; i < sizes.Length; i++)
        {
            sizes[i] = i % 120 == 0 ? -100_000 : 1_000 + 37 * (i % 500);
        }
        using var encoder = new ReferenceEncoder(new ManualClock(), TimeSpan.Zero, new TraceReplay(TraceOf(sizes)));
        Assert.Equal(CodecStatus.Ok, encoder.Start(new VideoFormat(64, 64, 120)));
        var destination = new byte[4 * OwnBudget];
        var directive = new FrameDirective(OwnKbps, false, null);
        var surface = new Surface();
        long before = 0;
        int failed = 0;
        for (uint frame = 1; frame <= 5400; frame++)
        {
            if (frame == 121)
            {
                before = GC.GetAllocatedBytesForCurrentThread();
            }
            var captured = new CapturedFrame(frame, 0, 64, 64, surface);
            if (encoder.Encode(captured, directive, destination, out EncodedFrame _) != CodecStatus.Ok)
            {
                failed++;
            }
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, failed);
        Assert.Equal(0, allocated);
    }

    private static int[] Play(Trace trace, int fps, int kbps, int destinationBytes, int frames)
    {
        using var encoder = new ReferenceEncoder(new ManualClock(), TimeSpan.Zero, new TraceReplay(trace));
        Assert.Equal(CodecStatus.Ok, encoder.Start(new VideoFormat(64, 64, fps)));
        var destination = new byte[destinationBytes];
        var directive = new FrameDirective(kbps, false, null);
        var written = new int[frames];
        for (int i = 0; i < frames; i++)
        {
            var captured = new CapturedFrame((uint)i, 0, 64, 64, new Surface());
            Assert.Equal(CodecStatus.Ok, encoder.Encode(captured, directive, destination, out EncodedFrame encoded));
            Assert.Equal(i == 0 ? FrameKind.Key : FrameKind.Delta, encoded.Kind);
            written[i] = encoded.Written;
        }
        return written;
    }

    // A negative entry is a recorded key frame of that size; the trace is 30,000 kbit/s at 120 fps.
    private static Trace TraceOf(params int[] sizes) =>
        new(
            "game",
            2560,
            1440,
            120,
            OwnKbps,
            "x264",
            [.. sizes.Select(Math.Abs)],
            [.. sizes.Select((s, i) => i == 0 || s < 0)],
            null
        );

    private sealed class Surface : IFrameSurface;
}
