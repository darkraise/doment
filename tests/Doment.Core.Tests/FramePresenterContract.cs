using Doment.Core.Seams;

namespace Doment.Core.Tests;

// Every presenter's contract; M7's real presenters derive from it as the simulated one does.
public abstract class FramePresenterContract
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(2);

    protected virtual VideoFormat Format => new(64, 64, 60);

    /// <summary>A decoder and a presenter of one family on <paramref name="clock"/>, and the family's released count.</summary>
    protected abstract PresenterFamily CreateFamily(IMonotonicClock clock);

    /// <summary>A bitstream of one whole frame at <see cref="Format"/>; called on the hot path, so it must not allocate.</summary>
    protected abstract ReadOnlySpan<byte> Bitstream(uint frameNumber);

    [Fact]
    public void StartOutsideCapabilitiesIsUnsupported()
    {
        var family = CreateFamily(SystemClock.Instance);
        using IFramePresenter presenter = family.Presenter;
        using IVideoDecoder decoder = family.Decoder;
        PresenterCapabilities caps = presenter.Capabilities;

        Assert.Equal(CodecStatus.Unsupported, presenter.Start(Format, caps.MinRefreshHz - 1));
        Assert.Equal(CodecStatus.Unsupported, presenter.Start(Format, caps.MaxRefreshHz + 1));
    }

    [Fact]
    public void NoCallThrowsAndDisposeWorksAfterEachStatus()
    {
        var unsupportedFamily = CreateFamily(SystemClock.Instance);
        IFramePresenter unsupported = unsupportedFamily.Presenter;
        using (IVideoDecoder decoder = unsupportedFamily.Decoder)
        {
            Assert.Equal(CodecStatus.Unsupported, unsupported.Start(Format, unsupported.Capabilities.MaxRefreshHz + 1));
            Assert.Equal(CodecStatus.Ok, decoder.Start(Format));
            unsupported.Submit(Decode(decoder, 0));
            unsupported.WaitRefresh(TimeSpan.FromMilliseconds(1), CancellationToken.None, out _);
            unsupported.Stop();
            unsupported.Dispose();
        }

        var timeoutFamily = CreateFamily(SystemClock.Instance);
        IFramePresenter timedOut = timeoutFamily.Presenter;
        Assert.Equal(CodecStatus.Ok, timedOut.Start(Format, timedOut.Capabilities.MinRefreshHz));
        Assert.Equal(PresentStatus.Timeout, timedOut.WaitRefresh(TimeSpan.FromMilliseconds(5), CancellationToken.None, out _));
        timedOut.Dispose();
        timeoutFamily.Decoder.Dispose();

        var stoppedFamily = CreateFamily(SystemClock.Instance);
        IFramePresenter stopped = stoppedFamily.Presenter;
        Assert.Equal(CodecStatus.Ok, stopped.Start(Format, stopped.Capabilities.MinRefreshHz));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Equal(PresentStatus.Stopped, stopped.WaitRefresh(Generous, cancelled.Token, out _));
        stopped.Stop();
        stopped.WaitRefresh(TimeSpan.FromMilliseconds(1), CancellationToken.None, out _);
        stopped.Dispose();
        stopped.Dispose();
        stoppedFamily.Decoder.Dispose();
    }

    [Fact]
    public void OneEventPerRefreshInIndexOrder()
    {
        using var run = Started(refreshHz: 120);
        long lastTicks = long.MinValue;

        for (uint i = 0; i < 20; i++)
        {
            run.Presenter.Submit(Decode(run.Decoder, i));
            Assert.Equal(PresentStatus.Ok, run.Presenter.WaitRefresh(Generous, CancellationToken.None, out var refresh));
            Assert.Equal(i, refresh.Index);
            Assert.True(refresh.Ticks > lastTicks, $"refresh {i} at {refresh.Ticks} after {lastTicks}");
            lastTicks = refresh.Ticks;
        }
    }

    [Fact]
    public void NewestSubmittedFrameIsShown()
    {
        using var run = Started(refreshHz: 10);
        run.Presenter.Submit(Decode(run.Decoder, 1));
        run.Presenter.Submit(Decode(run.Decoder, 2));
        run.Presenter.Submit(Decode(run.Decoder, 3));

        Assert.Equal(PresentStatus.Ok, run.Presenter.WaitRefresh(Generous, CancellationToken.None, out var refresh));

        Assert.Equal(3u, refresh.FrameNumber);
        Assert.True(refresh.IsNew);
        Assert.Equal(2, run.Released());
    }

    [Fact]
    public void RefreshWithNoNewFrameIsNotNew()
    {
        using var run = Started(refreshHz: 10);
        run.Presenter.Submit(Decode(run.Decoder, 1));
        Assert.Equal(PresentStatus.Ok, run.Presenter.WaitRefresh(Generous, CancellationToken.None, out var first));

        Assert.Equal(PresentStatus.Ok, run.Presenter.WaitRefresh(Generous, CancellationToken.None, out var second));

        Assert.True(first.IsNew);
        Assert.Equal(1u, second.FrameNumber);
        Assert.False(second.IsNew);
    }

    [Fact]
    public void FrameAtOrBelowTheShownOneIsReleasedUnshown()
    {
        using var run = Started(refreshHz: 10);
        run.Presenter.Submit(Decode(run.Decoder, 5));
        Assert.Equal(PresentStatus.Ok, run.Presenter.WaitRefresh(Generous, CancellationToken.None, out var shown));
        Assert.Equal(5u, shown.FrameNumber);
        Assert.Equal(0, run.Released());

        run.Presenter.Submit(Decode(run.Decoder, 4));
        run.Presenter.Submit(Decode(run.Decoder, 5));
        Assert.Equal(PresentStatus.Ok, run.Presenter.WaitRefresh(Generous, CancellationToken.None, out var next));

        Assert.Equal(5u, next.FrameNumber);
        Assert.False(next.IsNew);
        Assert.Equal(2, run.Released());
    }

    [Fact]
    public void SubmitAndWaitRefreshOnTwoThreads()
    {
        using var run = Started(refreshHz: 360);
        using var stop = new CancellationTokenSource();
        long submitted = 0;
        var submitter = new Thread(() =>
        {
            uint frameNumber = 0;
            while (!stop.IsCancellationRequested)
            {
                run.Presenter.Submit(Decode(run.Decoder, frameNumber++));
                Interlocked.Increment(ref submitted);
                Thread.Sleep(1);
            }
        });
        submitter.Start();
        var events = new RefreshEvent[1000];

        try
        {
            for (int i = 0; i < events.Length; i++)
            {
                Assert.Equal(PresentStatus.Ok, run.Presenter.WaitRefresh(Generous, CancellationToken.None, out events[i]));
            }
        }
        finally
        {
            stop.Cancel();
            submitter.Join();
        }

        for (int i = 0; i < events.Length; i++)
        {
            Assert.Equal(i, events[i].Index);
            if (i > 0)
            {
                Assert.True(events[i].Ticks > events[i - 1].Ticks, $"refresh {i} is not after refresh {i - 1}");
                Assert.True(events[i].FrameNumber >= events[i - 1].FrameNumber, $"refresh {i} shows an older frame");
            }
        }
        run.Presenter.Dispose();
        Assert.Equal(Interlocked.Read(ref submitted), run.Released());
    }

    [Fact]
    public void SubmitAndWaitRefreshAllocateNothing()
    {
        using var run = Started(refreshHz: 360);
        uint frameNumber = 0;

        for (int i = 0; i < 100; i++)
        {
            Cycle(run, frameNumber++);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            Cycle(run, frameNumber++);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private void Cycle(Run run, uint frameNumber)
    {
        run.Presenter.Submit(Decode(run.Decoder, frameNumber));
        if (run.Presenter.WaitRefresh(Generous, CancellationToken.None, out _) != PresentStatus.Ok)
        {
            Assert.Fail("WaitRefresh did not return Ok");
        }
    }

    private DecodedFrame Decode(IVideoDecoder decoder, uint frameNumber)
    {
        if (decoder.Decode(frameNumber, Bitstream(frameNumber), out var frame) != CodecStatus.Ok)
        {
            Assert.Fail("Decode did not return Ok");
        }
        return frame;
    }

    private Run Started(int refreshHz)
    {
        var family = CreateFamily(SystemClock.Instance);
        Assert.Equal(CodecStatus.Ok, family.Decoder.Start(Format));
        Assert.Equal(CodecStatus.Ok, family.Presenter.Start(Format, refreshHz));
        return new Run(family);
    }

    protected readonly record struct PresenterFamily(IVideoDecoder Decoder, IFramePresenter Presenter, Func<long> Released);

    private sealed class Run(PresenterFamily family) : IDisposable
    {
        public IVideoDecoder Decoder => family.Decoder;

        public IFramePresenter Presenter => family.Presenter;

        public long Released() => family.Released();

        public void Dispose()
        {
            family.Presenter.Dispose();
            family.Decoder.Dispose();
        }
    }
}
