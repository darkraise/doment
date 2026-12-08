using Doment.Core.Seams;
using Doment.Core.Tests;
using Doment.Core.TestStream;

namespace Doment.Simulation.Tests;

public sealed class SimulatedCaptureContract : FrameCaptureContract
{
    protected override IFrameCapture CreateCapture() => new SimulatedCapture(new SimulatedScreen(new ManualClock()));
}

public sealed class TestCaptureContract : FrameCaptureContract
{
    protected override IFrameCapture CreateCapture() => new TestCapture(new TestScreen(new ManualClock()));
}

public sealed class SimulationOnlyCases
{
    private static readonly CaptureFormat Format = new(64, 64, 60);
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(2);

    [Fact]
    public void FrameKIsDueKSixtiethsAfterFirstStart()
    {
        var clock = new ManualClock();
        clock.WaitUntil(3_000_000, CancellationToken.None);
        using var capture = new SimulatedCapture(new SimulatedScreen(clock));
        Assert.Equal(CaptureStatus.Ok, capture.Start(Format));

        for (int k = 0; k < 5; k++)
        {
            Assert.Equal(CaptureStatus.Ok, capture.WaitFrame(Generous, CancellationToken.None, out var frame));
            Assert.Equal(k, frame.Sequence);
            Assert.Equal(3_000_000 + ((k * 1_000_000) + 59) / 60, clock.Now);
            capture.Release(frame);
        }
    }

    [Fact]
    public void TimestampIsDueTick()
    {
        const long start = 3_000_000;
        var clock = new ManualClock();
        clock.WaitUntil(start, CancellationToken.None);
        using var capture = new SimulatedCapture(new SimulatedScreen(clock));
        Assert.Equal(CaptureStatus.Ok, capture.Start(Format));
        static long Due(long sequence) => start + ((sequence * 1_000_000) + 59) / 60;

        for (int k = 0; k < 3; k++)
        {
            Assert.Equal(CaptureStatus.Ok, capture.WaitFrame(Generous, CancellationToken.None, out var frame));
            Assert.Equal(k, frame.Sequence);
            Assert.Equal(Due(k), frame.Timestamp);
        }

        clock.WaitUntil(Due(5) + 1, CancellationToken.None);

        Assert.Equal(CaptureStatus.Ok, capture.WaitFrame(Generous, CancellationToken.None, out var skipped));
        Assert.Equal(5, skipped.Sequence);
        Assert.Equal(Due(5), skipped.Timestamp);
        Assert.NotEqual(clock.Now, skipped.Timestamp);
    }

    [Fact]
    public void SkippedFramesAreNeverReturned()
    {
        var clock = new ManualClock();
        using var capture = new SimulatedCapture(new SimulatedScreen(clock));
        capture.Start(Format);
        capture.WaitFrame(Generous, CancellationToken.None, out var first);
        Assert.Equal(0, first.Sequence);

        clock.WaitUntil(5 * 1_000_000 / 60 + 1, CancellationToken.None);

        Assert.Equal(CaptureStatus.Ok, capture.WaitFrame(Generous, CancellationToken.None, out var frame));
        Assert.Equal(5, frame.Sequence);
        Assert.Equal(CaptureStatus.Ok, capture.WaitFrame(Generous, CancellationToken.None, out var next));
        Assert.Equal(6, next.Sequence);

        var pixels = new byte[16_384];
        Assert.Equal(16_384, capture.ReadPixels(frame, pixels));
        var expected = new byte[16_384];
        SyntheticPattern.Fill(5, 64, 64, expected);
        Assert.Equal(expected, pixels);
    }

    [Fact]
    public void StartUnavailable()
    {
        var screen = new SimulatedScreen(new ManualClock(), new ScreenFaults(StartUnavailable: true));
        using var capture = new SimulatedCapture(screen);

        Assert.Equal(CaptureStatus.Unavailable, capture.Start(Format));
    }

    [Fact]
    public void LoseDeviceOnceContinuesTheSequenceOnANewCapture()
    {
        var screen = new SimulatedScreen(new ManualClock(), new ScreenFaults(LoseDeviceOnceAt: 10));
        var first = new SimulatedCapture(screen);
        first.Start(Format);
        var returned = new List<long>();
        CaptureStatus status;
        while ((status = first.WaitFrame(Generous, CancellationToken.None, out var frame)) == CaptureStatus.Ok)
        {
            returned.Add(frame.Sequence);
            first.Release(frame);
        }

        Assert.Equal(CaptureStatus.DeviceLost, status);
        Assert.Equal(Enumerable.Range(0, 10).Select(i => (long)i), returned);
        first.Dispose();

        using var second = new SimulatedCapture(screen);
        Assert.Equal(CaptureStatus.Ok, second.Start(Format));
        for (long k = 10; k < 15; k++)
        {
            Assert.Equal(CaptureStatus.Ok, second.WaitFrame(Generous, CancellationToken.None, out var frame));
            Assert.Equal(k, frame.Sequence);
        }
    }

    [Fact]
    public void LoseDeviceAlways()
    {
        var screen = new SimulatedScreen(new ManualClock(), new ScreenFaults(LoseDeviceAlways: true));
        for (int i = 0; i < 3; i++)
        {
            using var capture = new SimulatedCapture(screen);
            Assert.Equal(CaptureStatus.Ok, capture.Start(Format));
            Assert.Equal(CaptureStatus.DeviceLost, capture.WaitFrame(Generous, CancellationToken.None, out _));
            Assert.Equal(CaptureStatus.DeviceLost, capture.WaitFrame(Generous, CancellationToken.None, out _));
        }
    }

    [Fact]
    public void TimeoutOnlyWaitsTheFullTimeout()
    {
        var clock = new ManualClock();
        var screen = new SimulatedScreen(clock, new ScreenFaults(TimeoutOnly: true));
        using var capture = new SimulatedCapture(screen);
        capture.Start(Format);

        for (int i = 1; i <= 3; i++)
        {
            Assert.Equal(CaptureStatus.Timeout, capture.WaitFrame(TimeSpan.FromMilliseconds(200), CancellationToken.None, out _));
            Assert.Equal(i * 200_000, clock.Now);
        }
    }
}
