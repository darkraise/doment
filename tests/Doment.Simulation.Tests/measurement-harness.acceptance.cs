using Doment.Core.Seams;
using Doment.Core.Tests;
using Doment.Core.TestStream;

namespace Doment.Simulation.Tests;

/// <summary>The abstract encoder contract against the simulated encoder (A7).</summary>
public sealed class A7EncoderContract : VideoEncoderContract, IDisposable
{
    private readonly ManualClock _clock = new();
    private readonly SimulatedCapture _capture;

    public A7EncoderContract()
    {
        _capture = new SimulatedCapture(new SimulatedScreen(_clock));
        _capture.Start(new CaptureFormat(64, 64, 60));
    }

    public void Dispose() => _capture.Dispose();

    // A new encoder's first frame is a key frame: four deltas of 20,000 kbit/s at 60 fps, 41,666 bytes each.
    protected override int FrameBytes => 4 * 41_666;

    protected override IVideoEncoder CreateEncoder() => new SimulatedEncoder(_clock, TimeSpan.Zero);

    protected override CapturedFrame NextFrame()
    {
        _capture.WaitFrame(TimeSpan.FromSeconds(2), CancellationToken.None, out CapturedFrame frame);
        return frame;
    }
}

/// <summary>The abstract decoder contract against the simulated decoder (A7).</summary>
public sealed class A7DecoderContract : VideoDecoderContract
{
    private readonly byte[] _bitstream = new byte[1024];

    protected override IVideoDecoder CreateDecoder() =>
        new SimulatedDecoder(new ManualClock(), TimeSpan.Zero, new SimulatedVideoFamily());

    protected override ReadOnlySpan<byte> Bitstream(uint frameNumber)
    {
        ReferenceFrames.Write(frameNumber, frameNumber, FrameKind.Key, _bitstream);
        return _bitstream;
    }
}

/// <summary>The abstract presenter contract, with its two-thread case, against the simulated family (A7).</summary>
public sealed class A7PresenterContract : FramePresenterContract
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

/// <summary>
/// Acceptance tests of the measurement harness spec for the simulated seam implementations (A7, A8's surface case).
/// The clock is a <see cref="ManualClock"/> of 1,000,000 ticks per second; the presenter runs at 50 Hz, so one
/// refresh interval T is exactly 20,000 ticks and every expected instant is an integer.
/// </summary>
public sealed class MeasurementHarnessAcceptance
{
    private const int Hz = 50;
    private const long T = 20_000;
    private static readonly VideoFormat Format = new(64, 64, 60);
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(2);

    private static byte[] Reference(uint frameNumber)
    {
        var bitstream = new byte[1024];
        ReferenceFrames.Write(frameNumber, frameNumber, FrameKind.Key, bitstream);
        return bitstream;
    }

    private sealed class Rig : IDisposable
    {
        public Rig(uint anchor)
        {
            Family = new SimulatedVideoFamily();
            Decoder = new SimulatedDecoder(Clock, TimeSpan.Zero, Family);
            Presenter = new SimulatedPresenter(Clock, Family, anchor);
            Assert.Equal(CodecStatus.Ok, Decoder.Start(Format));
            Assert.Equal(CodecStatus.Ok, Presenter.Start(Format, Hz));
        }

        public ManualClock Clock { get; } = new();

        public SimulatedVideoFamily Family { get; }

        public SimulatedDecoder Decoder { get; }

        public SimulatedPresenter Presenter { get; }

        public void SubmitAt(long tick, uint frame)
        {
            Clock.WaitUntil(tick, CancellationToken.None);
            Assert.Equal(CodecStatus.Ok, Decoder.Decode(frame, Reference(frame), out DecodedFrame decoded));
            Presenter.Submit(in decoded);
        }

        public RefreshEvent Refresh()
        {
            Assert.Equal(PresentStatus.Ok, Presenter.WaitRefresh(Generous, CancellationToken.None, out RefreshEvent refresh));
            return refresh;
        }

        public void Dispose()
        {
            Presenter.Dispose();
            Decoder.Dispose();
        }
    }

    [Fact]
    public void a7_the_presenter_returns_timeout_before_the_first_submit()
    {
        using var rig = new Rig(anchor: 0);

        Assert.Equal(
            PresentStatus.Timeout,
            rig.Presenter.WaitRefresh(TimeSpan.FromMilliseconds(30), CancellationToken.None, out _)
        );
        rig.SubmitAt(1_000_000, 0);
        Assert.Equal(PresentStatus.Ok, rig.Presenter.WaitRefresh(Generous, CancellationToken.None, out _));
    }

    [Fact]
    public void a7_with_anchor_0_refresh_i_is_at_first_plus_i_plus_a_half_times_frequency_over_refresh_hz()
    {
        const long first = 1_000_000;
        using var rig = new Rig(anchor: 0);
        rig.SubmitAt(first, 0);

        var events = new List<RefreshEvent>();
        for (int i = 0; i < 6; i++)
        {
            events.Add(rig.Refresh());
        }

        for (int i = 0; i < events.Count; i++)
        {
            Assert.Equal(i, events[i].Index);
            Assert.Equal(first + (2 * i + 1) * T / 2, events[i].Ticks);
            Assert.Equal(0u, events[i].FrameNumber);
            Assert.Equal(i == 0, events[i].IsNew);
        }
    }

    [Fact]
    public void a7_a_frame_submitted_after_a_refreshs_instant_is_not_shown_at_that_refresh()
    {
        const long first = 2_000_000;
        using var rig = new Rig(anchor: 0);
        rig.SubmitAt(first, 0);
        // Refresh 0 is at first + 10,000. Frame 1 is stamped after it, before the present thread reads the refresh.
        rig.SubmitAt(first + T / 2 + 1, 1);

        RefreshEvent zero = rig.Refresh();
        RefreshEvent one = rig.Refresh();

        Assert.Equal(0, zero.Index);
        Assert.Equal(first + T / 2, zero.Ticks);
        Assert.Equal(0u, zero.FrameNumber);
        Assert.True(zero.IsNew);
        Assert.Equal(1, one.Index);
        Assert.Equal(first + T + T / 2, one.Ticks);
        Assert.Equal(1u, one.FrameNumber);
        Assert.True(one.IsNew);
    }

    [Fact]
    public void a7_with_a_non_zero_anchor_the_grid_keeps_the_refreshes_at_or_before_s_and_restarts_after_it()
    {
        const long first = 3_000_000;
        // Frames 0 and 1 are submitted on the first grid; frame 2 is the first numbered at or above the anchor 2,
        // stamped S = first + 65,000. First-grid refreshes: 0 at +10,000, 1 at +30,000, 2 at +50,000 (kept, k = 2); the
        // one at +70,000 is after S and never occurs. Refresh 3 + j is at S + (j + 0.5) * T.
        const long s = first + 65_000;
        using var rig = new Rig(anchor: 2);
        rig.SubmitAt(first, 0);
        rig.SubmitAt(first + 20_000, 1);
        rig.SubmitAt(s, 2);

        var events = new List<RefreshEvent>();
        for (int i = 0; i < 6; i++)
        {
            events.Add(rig.Refresh());
        }

        long[] expected = [first + 10_000, first + 30_000, first + 50_000, s + 10_000, s + 10_000 + T, s + 10_000 + 2 * T];
        for (int i = 0; i < events.Count; i++)
        {
            Assert.Equal(i, events[i].Index);
            Assert.Equal(expected[i], events[i].Ticks);
        }

        Assert.Equal([0u, 1u, 1u, 2u, 2u, 2u], [.. events.Select(e => e.FrameNumber)]);
        Assert.Equal([true, true, false, true, false, false], [.. events.Select(e => e.IsNew)]);
        long gap = events[3].Ticks - events[2].Ticks;
        Assert.InRange(gap, T / 2, 3 * T / 2);
    }

    [Fact]
    public void a7_a_refresh_exactly_at_s_shows_the_anchor_frame()
    {
        const long first = 4_000_000;
        // First grid: +10,000, +30,000, +50,000. S = first + 50,000 coincides with the third: it is kept and shows
        // the anchor frame; refresh 3 is then at S + T / 2.
        const long s = first + 50_000;
        using var rig = new Rig(anchor: 1);
        rig.SubmitAt(first, 0);
        rig.SubmitAt(s, 1);

        var events = new List<RefreshEvent>();
        for (int i = 0; i < 4; i++)
        {
            events.Add(rig.Refresh());
        }

        Assert.Equal(first + 50_000, events[2].Ticks);
        Assert.Equal(1u, events[2].FrameNumber);
        Assert.True(events[2].IsNew);
        Assert.Equal(3, events[3].Index);
        Assert.Equal(s + T / 2, events[3].Ticks);
    }

    [Fact]
    public void a7_with_the_anchor_frame_submitted_first_the_grid_behaves_as_anchor_0()
    {
        const long first = 5_000_000;
        using var rig = new Rig(anchor: 5);
        rig.SubmitAt(first, 5);

        var events = new List<RefreshEvent>();
        for (int i = 0; i < 4; i++)
        {
            events.Add(rig.Refresh());
        }

        for (int i = 0; i < events.Count; i++)
        {
            Assert.Equal(i, events[i].Index);
            Assert.Equal(first + (2 * i + 1) * T / 2, events[i].Ticks);
            Assert.Equal(5u, events[i].FrameNumber);
        }
    }

    [Fact]
    public void a7_the_encoder_returns_exactly_its_processing_time_after_the_call_began()
    {
        var clock = new ManualClock();
        var screen = new SimulatedScreen(clock);
        using var capture = new SimulatedCapture(screen);
        Assert.Equal(CaptureStatus.Ok, capture.Start(new CaptureFormat(64, 64, 60)));
        using var encoder = new SimulatedEncoder(clock, TimeSpan.FromMilliseconds(4));
        Assert.Equal(CodecStatus.Ok, encoder.Start(Format));
        // The first frame is a key frame: four deltas of 20,000 kbit/s at 60 fps, 41,666 bytes each.
        var destination = new byte[4 * 41_666];

        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(CaptureStatus.Ok, capture.WaitFrame(Generous, CancellationToken.None, out CapturedFrame frame));
            long began = clock.Now;

            Assert.Equal(CodecStatus.Ok, encoder.Encode(in frame, destination, out int written));

            Assert.Equal(began + 4_000, clock.Now);
            Assert.Equal(i == 0 ? 4 * 41_666 : 41_666, written);
        }
    }

    [Fact]
    public void a7_the_decoder_returns_exactly_its_processing_time_after_the_call_began()
    {
        var clock = new ManualClock();
        using var decoder = new SimulatedDecoder(clock, TimeSpan.FromMilliseconds(2), new SimulatedVideoFamily());
        Assert.Equal(CodecStatus.Ok, decoder.Start(Format));

        for (uint n = 0; n < 3; n++)
        {
            long began = clock.Now;

            Assert.Equal(CodecStatus.Ok, decoder.Decode(n, Reference(n), out DecodedFrame frame));

            Assert.Equal(began + 2_000, clock.Now);
            Assert.Equal(n, frame.FrameNumber);
            decoder.Release(in frame);
        }
    }

    [Fact]
    public void a7_the_captures_timestamp_equals_the_screens_due_tick_for_the_returned_sequence_after_a_skip_as_well()
    {
        var clock = new ManualClock();
        clock.WaitUntil(5_000_000, CancellationToken.None);
        var screen = new SimulatedScreen(clock);
        using var capture = new SimulatedCapture(screen);
        // 50 frames per second on a 1 MHz clock: sequence n is due n * 20,000 ticks after the screen started.
        Assert.Equal(CaptureStatus.Ok, capture.Start(new CaptureFormat(64, 64, 50)));
        long start = clock.Now;

        Assert.Equal(CaptureStatus.Ok, capture.WaitFrame(Generous, CancellationToken.None, out CapturedFrame a));
        Assert.Equal(start + a.Sequence * T, a.Timestamp);

        Assert.Equal(CaptureStatus.Ok, capture.WaitFrame(Generous, CancellationToken.None, out CapturedFrame b));
        Assert.True(b.Sequence > a.Sequence);
        Assert.Equal(start + b.Sequence * T, b.Timestamp);

        // Let 7.5 frame intervals pass: the capture returns only the newest due frame, a skip.
        clock.WaitUntil(clock.Now + 7 * T + T / 2, CancellationToken.None);
        long now = clock.Now;
        Assert.Equal(CaptureStatus.Ok, capture.WaitFrame(Generous, CancellationToken.None, out CapturedFrame c));
        Assert.True(c.Sequence >= b.Sequence + 7, $"sequence {c.Sequence} after {b.Sequence}: no skip");
        Assert.Equal(start + c.Sequence * T, c.Timestamp);
        Assert.True(c.Timestamp <= now && now - c.Timestamp < T, $"timestamp {c.Timestamp} for a capture at {now}");
    }

    private sealed class OtherSurface : IFrameSurface;

    [Fact]
    public void a8_the_simulated_encoder_given_a_frame_of_another_surface_returns_unsupported()
    {
        var clock = new ManualClock();
        using var encoder = new SimulatedEncoder(clock, TimeSpan.Zero);
        Assert.Equal(CodecStatus.Ok, encoder.Start(Format));
        var foreign = new CapturedFrame(0, 0, 64, 64, new OtherSurface());
        var destination = new byte[64 * 64 * 4];

        Assert.Equal(CodecStatus.Unsupported, encoder.Encode(in foreign, destination, out int written));
        Assert.Equal(0, written);
    }
}
