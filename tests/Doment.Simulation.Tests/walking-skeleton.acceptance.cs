using Doment.Core.Seams;
using Doment.Core.Tests;
using Doment.Core.TestStream;

namespace Doment.Simulation.Tests;

/// <summary>The abstract capture contract run against the simulated capture over a manual clock (A12).</summary>
public sealed class WalkingSkeletonA12Contract : FrameCaptureContract
{
    protected override IFrameCapture CreateCapture() => new SimulatedCapture(new SimulatedScreen(new ManualClock()));
}

/// <summary>Acceptance tests of the walking skeleton spec for the simulated capture (A12).</summary>
public sealed class WalkingSkeletonAcceptance
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(2);

    [Fact]
    public void a12_allocation_case_zero_bytes_from_waitframe_readpixels_and_release_over_1000_frames_after_100_warm_up()
    {
        var clock = new ManualClock();
        using var capture = new SimulatedCapture(new SimulatedScreen(clock));
        var pixels = new byte[64 * 64 * 4];
        Assert.Equal(CaptureStatus.Ok, capture.Start(new CaptureFormat(64, 64, 60)));
        IPixelReadback readback = Assert.IsAssignableFrom<IPixelReadback>(capture);

        for (int i = 0; i < 100; i++)
        {
            Assert.Equal(CaptureStatus.Ok, capture.WaitFrame(Generous, CancellationToken.None, out CapturedFrame warm));
            readback.ReadPixels(in warm, pixels);
            capture.Release(in warm);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            CaptureStatus status = capture.WaitFrame(Generous, CancellationToken.None, out CapturedFrame frame);
            int written = readback.ReadPixels(in frame, pixels);
            capture.Release(in frame);
            if (status != CaptureStatus.Ok || written != pixels.Length)
            {
                Assert.Fail($"frame {i}: {status}, {written} bytes");
            }
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void a12_frames_are_due_at_the_requested_rate()
    {
        foreach (int fps in new[] { 10, 60, 120 })
        {
            var clock = new ManualClock();
            using var capture = new SimulatedCapture(new SimulatedScreen(clock));
            long start = clock.Now;
            Assert.Equal(CaptureStatus.Ok, capture.Start(new CaptureFormat(16, 16, fps)));

            for (int k = 0; k < 30; k++)
            {
                Assert.Equal(CaptureStatus.Ok, capture.WaitFrame(Generous, CancellationToken.None, out CapturedFrame frame));
                Assert.Equal(k, frame.Sequence);
                double dueTicks = (double)k * clock.Frequency / fps;
                Assert.InRange(clock.Now - start, dueTicks - 1, dueTicks + 1);
                capture.Release(in frame);
            }
        }
    }

    [Fact]
    public void a12_waitframe_skips_frames_not_collected_in_time()
    {
        var clock = new ManualClock();
        using var capture = new SimulatedCapture(new SimulatedScreen(clock));
        long start = clock.Now;
        Assert.Equal(CaptureStatus.Ok, capture.Start(new CaptureFormat(16, 16, 60)));
        Assert.Equal(CaptureStatus.Ok, capture.WaitFrame(Generous, CancellationToken.None, out CapturedFrame first));
        Assert.Equal(0, first.Sequence);
        capture.Release(in first);

        // Ten and a half frame periods pass before the next call.
        clock.WaitUntil(start + (long)(10.5 * clock.Frequency / 60), CancellationToken.None);
        Assert.Equal(CaptureStatus.Ok, capture.WaitFrame(Generous, CancellationToken.None, out CapturedFrame second));
        Assert.Equal(10, second.Sequence);
        capture.Release(in second);

        Assert.Equal(CaptureStatus.Ok, capture.WaitFrame(Generous, CancellationToken.None, out CapturedFrame third));
        Assert.Equal(11, third.Sequence);
        capture.Release(in third);
    }

    [Fact]
    public void a12_start_returns_unavailable_when_the_screen_is_so_configured()
    {
        using var capture = new SimulatedCapture(
            new SimulatedScreen(new ManualClock(), new ScreenFaults(StartUnavailable: true))
        );

        Assert.Equal(CaptureStatus.Unavailable, capture.Start(new CaptureFormat(64, 64, 60)));
    }

    [Fact]
    public void a12_device_lost_arrives_when_the_screens_frame_n_is_next_and_a_new_capture_continues_the_sequence()
    {
        var clock = new ManualClock();
        var screen = new SimulatedScreen(clock, new ScreenFaults(LoseDeviceOnceAt: 5));
        var capture = new SimulatedCapture(screen);
        Assert.Equal(CaptureStatus.Ok, capture.Start(new CaptureFormat(16, 16, 60)));

        for (int k = 0; k < 5; k++)
        {
            Assert.Equal(CaptureStatus.Ok, capture.WaitFrame(Generous, CancellationToken.None, out CapturedFrame frame));
            Assert.Equal(k, frame.Sequence);
            capture.Release(in frame);
        }

        Assert.Equal(CaptureStatus.DeviceLost, capture.WaitFrame(Generous, CancellationToken.None, out CapturedFrame lost));
        capture.Release(in lost);
        capture.Dispose();

        using var again = new SimulatedCapture(screen);
        Assert.Equal(CaptureStatus.Ok, again.Start(new CaptureFormat(16, 16, 60)));
        Assert.Equal(CaptureStatus.Ok, again.WaitFrame(Generous, CancellationToken.None, out CapturedFrame next));
        Assert.Equal(5, next.Sequence);
        again.Release(in next);
    }

    [Fact]
    public void a12_readpixels_writes_width_times_height_times_4_bytes_equal_to_the_pattern_also_after_a_skip()
    {
        foreach ((int width, int height) in new[] { (64, 64), (32, 16), (256, 256), (1, 1) })
        {
            var clock = new ManualClock();
            using var capture = new SimulatedCapture(new SimulatedScreen(clock));
            long start = clock.Now;
            Assert.Equal(CaptureStatus.Ok, capture.Start(new CaptureFormat(width, height, 60)));
            IPixelReadback readback = Assert.IsAssignableFrom<IPixelReadback>(capture);
            var pixels = new byte[width * height * 4];
            var expected = new byte[width * height * 4];

            for (int step = 0; step < 6; step++)
            {
                if (step == 3)
                {
                    clock.WaitUntil(start + (7L * clock.Frequency / 60) + 100, CancellationToken.None);
                }

                Assert.Equal(CaptureStatus.Ok, capture.WaitFrame(Generous, CancellationToken.None, out CapturedFrame frame));
                Array.Fill(pixels, (byte)0xEE);
                int written = readback.ReadPixels(in frame, pixels);
                SyntheticPattern.Fill(frame.Sequence, width, height, expected);

                Assert.Equal(width * height * 4, written);
                Assert.True(expected.AsSpan().SequenceEqual(pixels), $"{width}x{height} sequence {frame.Sequence}");
                if (step == 3)
                {
                    Assert.True(frame.Sequence >= 7, $"sequence {frame.Sequence} after a skip");
                }

                capture.Release(in frame);
            }
        }
    }

    [Fact]
    public void a12_the_pattern_differs_between_sequences_and_verifies_only_its_own_bytes()
    {
        var a = new byte[16 * 16 * 4];
        var b = new byte[16 * 16 * 4];
        SyntheticPattern.Fill(3, 16, 16, a);
        SyntheticPattern.Fill(4, 16, 16, b);

        Assert.False(a.AsSpan().SequenceEqual(b));
        Assert.True(SyntheticPattern.Verify(3, 16, 16, a));
        Assert.False(SyntheticPattern.Verify(4, 16, 16, a));
        a[100] ^= 1;
        Assert.False(SyntheticPattern.Verify(3, 16, 16, a));
    }
}
