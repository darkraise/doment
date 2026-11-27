using Doment.Core.Seams;

namespace Doment.Core.Tests;

// Every capture's contract; M7's real captures derive from it as the simulated one does.
public abstract class FrameCaptureContract
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(2);

    protected virtual CaptureFormat Format => new(64, 64, 10);

    protected abstract IFrameCapture CreateCapture();

    [Fact]
    public void StartBeyondCapabilitiesIsUnsupported()
    {
        using IFrameCapture capture = CreateCapture();
        CaptureCapabilities caps = capture.Capabilities;

        Assert.Equal(CaptureStatus.Unsupported, capture.Start(new(caps.MaxWidth + 1, 64, 10)));
        Assert.Equal(CaptureStatus.Unsupported, capture.Start(new(64, caps.MaxHeight + 1, 10)));
        Assert.Equal(CaptureStatus.Unsupported, capture.Start(new(64, 64, caps.MaxFramesPerSecond + 1)));
    }

    [Fact]
    public void SequencesStrictlyIncrease()
    {
        using IFrameCapture capture = CreateCapture();
        Assert.Equal(CaptureStatus.Ok, capture.Start(Format));
        long last = -1;

        for (int i = 0; i < 20; i++)
        {
            Assert.Equal(CaptureStatus.Ok, capture.WaitFrame(Generous, CancellationToken.None, out var frame));
            Assert.True(frame.Sequence > last, $"sequence {frame.Sequence} after {last}");
            Assert.Equal(Format.Width, frame.Width);
            Assert.Equal(Format.Height, frame.Height);
            last = frame.Sequence;
            capture.Release(frame);
        }
    }

    [Fact]
    public void ShortTimeoutIsTimeout()
    {
        using IFrameCapture capture = CreateCapture();
        Assert.Equal(CaptureStatus.Ok, capture.Start(Format));
        Assert.Equal(CaptureStatus.Ok, capture.WaitFrame(Generous, CancellationToken.None, out var frame));
        capture.Release(frame);

        CaptureStatus status = capture.WaitFrame(TimeSpan.FromMilliseconds(1), CancellationToken.None, out frame);

        Assert.Equal(CaptureStatus.Timeout, status);
        capture.Release(frame);
    }

    [Fact]
    public void StopAndCancelledTokenAreStopped()
    {
        using IFrameCapture capture = CreateCapture();
        Assert.Equal(CaptureStatus.Ok, capture.Start(Format));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.Equal(CaptureStatus.Stopped, capture.WaitFrame(Generous, cancelled.Token, out var frame));
        capture.Release(frame);

        capture.Stop();
        Assert.Equal(CaptureStatus.Stopped, capture.WaitFrame(Generous, CancellationToken.None, out frame));
        capture.Release(frame);
    }

    [Fact]
    public void ReleaseAndDisposeWorkAfterEachStatus()
    {
        IFrameCapture unsupported = CreateCapture();
        unsupported.Start(new(unsupported.Capabilities.MaxWidth + 1, 1, 10));
        unsupported.WaitFrame(TimeSpan.FromMilliseconds(1), CancellationToken.None, out var frame);
        unsupported.Release(frame);
        unsupported.Dispose();

        IFrameCapture capture = CreateCapture();
        capture.Start(Format);
        capture.WaitFrame(Generous, CancellationToken.None, out frame);
        capture.Release(frame);
        capture.WaitFrame(TimeSpan.FromMilliseconds(1), CancellationToken.None, out frame);
        capture.Release(frame);
        capture.Stop();
        capture.WaitFrame(Generous, CancellationToken.None, out frame);
        capture.Release(frame);
        capture.Dispose();
        capture.Dispose();
    }

    [Fact]
    public void HotPathAllocatesNothing()
    {
        using IFrameCapture capture = CreateCapture();
        var format = new CaptureFormat(Format.Width, Format.Height, capture.Capabilities.MaxFramesPerSecond);
        Assert.Equal(CaptureStatus.Ok, capture.Start(format));
        var pixels = new byte[format.Width * format.Height * 4];
        var readback = capture as IPixelReadback;

        for (int i = 0; i < 100; i++)
        {
            Cycle(capture, readback, pixels);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            Cycle(capture, readback, pixels);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private static void Cycle(IFrameCapture capture, IPixelReadback? readback, byte[] pixels)
    {
        if (capture.WaitFrame(Generous, CancellationToken.None, out var frame) != CaptureStatus.Ok)
        {
            Assert.Fail("WaitFrame did not return Ok");
        }

        readback?.ReadPixels(frame, pixels);
        capture.Release(frame);
    }
}
