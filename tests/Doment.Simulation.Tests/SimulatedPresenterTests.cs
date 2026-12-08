using Doment.Core.Seams;
using Doment.Core.Tests;
using Doment.Core.TestStream;

namespace Doment.Simulation.Tests;

public sealed class SimulatedPresenterContract : FramePresenterContract
{
    private readonly byte[] _bitstream = new byte[1024];

    protected override PresenterFamily CreateFamily(IMonotonicClock clock)
    {
        var family = new SimulatedVideoFamily();
        return new PresenterFamily(
            new SimulatedDecoder(clock, TimeSpan.Zero, family),
            new SimulatedPresenter(clock, family, anchor: 0),
            () => family.Released
        );
    }

    protected override ReadOnlySpan<byte> Bitstream(uint frameNumber)
    {
        ReferenceFrames.Write(frameNumber, frameNumber, FrameKind.Key, _bitstream);
        return _bitstream;
    }
}

public sealed class TestPresenterContract : FramePresenterContract
{
    private readonly byte[] _bitstream = new byte[1024];

    protected override PresenterFamily CreateFamily(IMonotonicClock clock)
    {
        var family = new TestVideoFamily();
        return new PresenterFamily(
            new TestDecoder(clock, TimeSpan.Zero, family),
            new TestPresenter(clock, family, anchor: 0),
            () => family.Released
        );
    }

    protected override ReadOnlySpan<byte> Bitstream(uint frameNumber)
    {
        ReferenceFrames.Write(frameNumber, frameNumber, FrameKind.Key, _bitstream);
        return _bitstream;
    }
}

public sealed class SimulatedPresenterCases : IDisposable
{
    private const int Hz = 60;
    private static readonly VideoFormat Format = new(64, 64, 60);
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(2);
    private readonly ManualClock _clock = new();
    private readonly SimulatedVideoFamily _family = new();
    private readonly SimulatedDecoder _decoder;

    public SimulatedPresenterCases()
    {
        _decoder = new SimulatedDecoder(_clock, TimeSpan.Zero, _family);
        _decoder.Start(Format);
    }

    public void Dispose() => _decoder.Dispose();

    // Refresh j of a grid that starts at origin: origin + (j + 0.5) * Frequency / Hz.
    private long At(long origin, long j) => origin + ((2 * j + 1) * _clock.Frequency) / (2 * Hz);

    [Fact]
    public void GridAnchoredOnFirstSubmit()
    {
        using var presenter = Started(anchor: 0);
        Assert.Equal(PresentStatus.Timeout, presenter.WaitRefresh(TimeSpan.FromMilliseconds(50), CancellationToken.None, out _));

        _clock.WaitUntil(1_000_000, CancellationToken.None);
        long t = _clock.Now;
        Submit(presenter, 0);

        var zero = Next(presenter);
        Assert.Equal(new RefreshEvent(0, At(t, 0), 0, true), zero);

        _clock.WaitUntil(At(t, 1) + 1, CancellationToken.None);
        Submit(presenter, 1);
        Assert.Equal(new RefreshEvent(1, At(t, 1), 0, false), Next(presenter));
        Assert.Equal(new RefreshEvent(2, At(t, 2), 1, true), Next(presenter));
        for (long i = 3; i < 10; i++)
        {
            Assert.Equal(new RefreshEvent(i, At(t, i), 1, false), Next(presenter));
        }
    }

    [Fact]
    public void GridRestartsAtAnchor()
    {
        const long period = 16_667;
        using var presenter = Started(anchor: 30);
        _clock.WaitUntil(1_000_000, CancellationToken.None);
        long origin = _clock.Now;
        for (uint f = 0; f < 30; f++)
        {
            _clock.WaitUntil(origin + f * period, CancellationToken.None);
            Submit(presenter, f);
        }
        long restart = origin + 30 * period + 5_000;
        _clock.WaitUntil(restart, CancellationToken.None);
        Submit(presenter, 30);
        long k = -1;
        while (At(origin, k + 1) <= restart)
        {
            k++;
        }

        for (long i = 0; i <= k; i++)
        {
            var refresh = Next(presenter);
            Assert.Equal(i, refresh.Index);
            Assert.Equal(At(origin, i), refresh.Ticks);
        }
        var first = Next(presenter);
        Assert.Equal(new RefreshEvent(k + 1, At(restart, 0), 30, true), first);
        Assert.InRange(first.Ticks - At(origin, k), _clock.Frequency / Hz / 2, 3 * _clock.Frequency / Hz / 2);
        for (long j = 1; j < 5; j++)
        {
            Assert.Equal(new RefreshEvent(k + 1 + j, At(restart, j), 30, false), Next(presenter));
        }
    }

    [Fact]
    public void FirstFrameAtTheAnchorBehavesAsAnchorZero()
    {
        var anchored = Events(anchor: 30);
        var plain = Events(anchor: 0);

        Assert.Equal(plain, anchored);
        Assert.Equal(0, anchored[0].Index);

        List<RefreshEvent> Events(uint anchor)
        {
            var clock = new ManualClock();
            var family = new SimulatedVideoFamily();
            using var decoder = new SimulatedDecoder(clock, TimeSpan.Zero, family);
            decoder.Start(Format);
            using var presenter = new SimulatedPresenter(clock, family, anchor);
            presenter.Start(Format, Hz);
            clock.WaitUntil(1_000_000, CancellationToken.None);
            var events = new List<RefreshEvent>();
            for (uint f = 30; f < 40; f++)
            {
                clock.WaitUntil(1_000_000 + (f - 30) * 16_667, CancellationToken.None);
                decoder.Decode(f, Reference(f), out var frame);
                presenter.Submit(frame);
                Assert.Equal(PresentStatus.Ok, presenter.WaitRefresh(Generous, CancellationToken.None, out var refresh));
                events.Add(refresh);
            }
            return events;
        }
    }

    [Fact]
    public void LoseDeviceOnceAtRefreshFive()
    {
        var faults = new CodecFaults { LoseDeviceOnceAt = 5 };
        using (var first = Started(anchor: 0, faults))
        {
            Submit(first, 0);
            for (long i = 0; i < 5; i++)
            {
                Assert.Equal(i, Next(first).Index);
            }

            Assert.Equal(PresentStatus.DeviceLost, first.WaitRefresh(Generous, CancellationToken.None, out _));
            Assert.Equal(PresentStatus.DeviceLost, first.WaitRefresh(Generous, CancellationToken.None, out _));
        }
        Assert.Equal(1, _family.Released);

        using var second = Started(anchor: 0, faults, recreated: true);
        Submit(second, 1);
        for (long i = 0; i < 8; i++)
        {
            Assert.Equal(i, Next(second).Index);
        }
    }

    [Fact]
    public void LoseDeviceAlways()
    {
        using var presenter = Started(anchor: 0, new CodecFaults { LoseDeviceAlways = true });
        Submit(presenter, 0);

        Assert.Equal(PresentStatus.DeviceLost, presenter.WaitRefresh(Generous, CancellationToken.None, out _));
        Assert.Equal(PresentStatus.DeviceLost, presenter.WaitRefresh(Generous, CancellationToken.None, out _));
    }

    [Fact]
    public void StartAndRestartStatuses()
    {
        var faults = new CodecFaults { StartStatus = CodecStatus.Unavailable, RestartStatus = CodecStatus.Unsupported };
        var restartOnly = new CodecFaults { RestartStatus = CodecStatus.Unavailable };
        using var first = new SimulatedPresenter(_clock, _family, 0, faults);
        using var recreated = new SimulatedPresenter(_clock, _family, 0, faults, recreated: true);
        using var fresh = new SimulatedPresenter(_clock, _family, 0, restartOnly);
        using var again = new SimulatedPresenter(_clock, _family, 0, restartOnly, recreated: true);

        Assert.Equal(CodecStatus.Unavailable, first.Start(Format, Hz));
        Assert.Equal(CodecStatus.Unsupported, recreated.Start(Format, Hz));
        Assert.Equal(CodecStatus.Ok, fresh.Start(Format, Hz));
        Assert.Equal(CodecStatus.Unavailable, again.Start(Format, Hz));
    }

    private SimulatedPresenter Started(uint anchor, CodecFaults? faults = null, bool recreated = false)
    {
        var presenter = new SimulatedPresenter(_clock, _family, anchor, faults, recreated);
        Assert.Equal(CodecStatus.Ok, presenter.Start(Format, Hz));
        return presenter;
    }

    private void Submit(SimulatedPresenter presenter, uint frameNumber)
    {
        Assert.Equal(CodecStatus.Ok, _decoder.Decode(frameNumber, Reference(frameNumber), out var frame));
        presenter.Submit(frame);
    }

    private static RefreshEvent Next(SimulatedPresenter presenter)
    {
        Assert.Equal(PresentStatus.Ok, presenter.WaitRefresh(Generous, CancellationToken.None, out var refresh));
        return refresh;
    }

    private static byte[] Reference(uint frameNumber)
    {
        var bitstream = new byte[1024];
        ReferenceFrames.Write(frameNumber, frameNumber, FrameKind.Key, bitstream);
        return bitstream;
    }
}
