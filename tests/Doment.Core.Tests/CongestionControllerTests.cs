using Doment.Core.Transport;
using Doment.Core.Transport.Congestion;

namespace Doment.Core.Tests;

public sealed class CongestionControllerTests
{
    private const long Frequency = 1_000_000_000;
    private const long Ms = Frequency / 1000;

    [Fact]
    public void GrowsWhenIdle()
    {
        var controller = new CongestionController(new CongestionSettings(20_000, 100_000, false, 0), Frequency);
        Assert.Equal(20_000, controller.SendTargetKbps);
        Assert.Equal(20_000 * 125L, controller.SendTargetBytesPerSecond);
        var feed = new Feed(controller);

        feed.Run(1000 * Ms, 18_000);

        // 8% per second from the first Feedback.
        Assert.InRange(controller.SendTargetKbps, 21_400, 21_800);
        Assert.Equal(controller.SendTargetKbps, (int)Math.Round(controller.SendTargetBytesPerSecond / 125.0));
        Assert.False(controller.TryTakeRateChange(out _));

        var capped = new CongestionController(new CongestionSettings(20_000, 21_000, false, 0), Frequency);
        var cappedFeed = new Feed(capped);
        cappedFeed.Run(2000 * Ms, 18_000, each: () => Assert.InRange(capped.SendTargetKbps, 20_000, 21_000));
        Assert.Equal(21_000, capped.SendTargetKbps);
    }

    [Fact]
    public void OveruseCuts()
    {
        var controller = new CongestionController(new CongestionSettings(20_000, 100_000, false, 0), Frequency);
        var feed = new Feed(controller);
        feed.Run(600 * Ms, 18_000);
        int before = controller.SendTargetKbps;
        Assert.False(controller.TryTakeRateChange(out _));

        // Arrival spacing 6 ms for each 5 ms of sending: 21,600 kbit/s sent is 18,000 kbit/s received.
        feed.Run(100 * Ms, 21_600, slope: 0.2);

        Assert.InRange(controller.SendTargetKbps, 15_300 * 0.98, 15_300 * 1.02);
        Assert.True(controller.TryTakeRateChange(out RateChange change));
        Assert.Equal(RateReason.Overuse, change.Reason);
        Assert.Equal(controller.SendTargetKbps, change.Kbps);
        Assert.True(change.Kbps < before * 0.9);
        Assert.False(controller.TryTakeRateChange(out _));

        // The delay falls again: arrival spacing 4 ms for each 5 ms of sending, still 18,000 kbit/s received.
        feed.Run(40 * Ms, 14_400, slope: -0.2);
        int held = controller.SendTargetKbps;
        feed.Run(60 * Ms, 14_400, slope: -0.2, each: () => Assert.Equal(held, controller.SendTargetKbps));

        Assert.InRange(held, 15_300 * 0.98, 15_300 * 1.02);
        Assert.False(controller.TryTakeRateChange(out _));
    }

    [Theory]
    // No cap applies until a loss fraction above 0.10 sets one: the growth is the delay target's.
    [InlineData(0.05, false, 21_600)]
    [InlineData(0.10, false, 21_600)]
    // 20,000 × (1 − 0.5 × 0.2), once for the second the fraction covers.
    [InlineData(0.20, false, 18_000)]
    // From a cap of 18,000: held, grown 5% per second, and cut again a second after the first cut.
    [InlineData(0.05, true, 18_000)]
    [InlineData(0.01, true, 18_880)]
    [InlineData(0.20, true, 16_200)]
    public void LossCap(double loss, bool capFirst, int kbps)
    {
        var controller = new CongestionController(new CongestionSettings(20_000, 100_000, false, 0), Frequency);
        var feed = new Feed(controller);
        if (capFirst)
        {
            feed.Run(20 * Ms, 18_000, loss: 0.2);
            Assert.Equal(18_000, controller.SendTargetKbps);
        }

        feed.Run(1000 * Ms, 18_000, loss: loss);

        Assert.InRange(controller.SendTargetKbps, kbps - 100, kbps + 100);
    }

    [Fact]
    public void LowerOfDelayAndLoss()
    {
        var controller = new CongestionController(new CongestionSettings(20_000, 100_000, false, 0), Frequency);
        var feed = new Feed(controller);
        feed.Run(20 * Ms, 18_000, loss: 0.2);
        feed.Run(600 * Ms, 18_000, loss: 0.05);
        // The delay target grew past the cap, so the cap is the send target.
        Assert.Equal(18_000, controller.SendTargetKbps);
        // A move of exactly 10% is not more than 10%.
        Assert.False(controller.TryTakeRateChange(out _));

        feed.Run(100 * Ms, 21_600, slope: 0.2, loss: 0.05);

        // Overuse puts the delay target under the cap.
        Assert.InRange(controller.SendTargetKbps, 15_300 * 0.98, 15_300 * 1.02);
    }

    [Fact]
    public void SilenceAndBounds()
    {
        var controller = new CongestionController(new CongestionSettings(20_000, 100_000, false, 0), Frequency);
        var targets = new List<int>();
        for (long t = 0; t <= 4000 * Ms; t += Ms)
        {
            controller.OnTick(true, t);
            if (t % (500 * Ms) == 0)
            {
                targets.Add(controller.SendTargetKbps);
            }
        }
        // Halved at each 500 ms of silence after the first tick, down to 500 kbit/s.
        Assert.Equal(new[] { 20_000, 10_000, 5000, 2500, 1250, 625, 500, 500, 500 }, targets);
        Assert.True(controller.TryTakeRateChange(out RateChange change));
        Assert.Equal(RateReason.Loss, change.Reason);

        var idle = new CongestionController(new CongestionSettings(20_000, 100_000, false, 0), Frequency);
        for (long t = 0; t <= 5000 * Ms; t += Ms)
        {
            idle.OnTick(false, t);
        }
        Assert.Equal(20_000, idle.SendTargetKbps);
        // Silence is counted from when packets were last known unsent, not from the start.
        idle.OnTick(true, 5400 * Ms);
        Assert.Equal(20_000, idle.SendTargetKbps);
        idle.OnTick(true, 5500 * Ms);
        Assert.Equal(10_000, idle.SendTargetKbps);
        Assert.False(
            new CongestionController(new CongestionSettings(20_000, 100_000, false, 0), Frequency).TryTakeRateChange(out _)
        );

        // Feedback that names no packet that arrived ends no silence and earns no growth.
        var unheard = new CongestionController(new CongestionSettings(20_000, 100_000, false, 0), Frequency);
        var lost = new PacketFate[1];
        for (long t = 20 * Ms; t <= 600 * Ms; t += 20 * Ms)
        {
            lost[0] = new PacketFate((ulong)(t / Ms), t - 15 * Ms, 1200, true, 0);
            unheard.OnFates(t % (40 * Ms) == 0 ? lost : [], 0, t);
            unheard.OnTick(true, t);
            Assert.InRange(unheard.SendTargetKbps, 10_000, 20_000);
        }
        Assert.Equal(10_000, unheard.SendTargetKbps);
    }

    [Fact]
    public void FalseArrivalDoesNotStick()
    {
        var controller = new CongestionController(new CongestionSettings(20_000, 100_000, false, 0), Frequency);
        var feed = new Feed(controller);
        feed.Run(100 * Ms, 18_000);
        // One packet reported as arriving far in the future: the trend line is thrown off until it decays.
        controller.OnFates([new PacketFate(1_000_000, 100 * Ms, 1200, false, long.MaxValue / 4)], 0, 110 * Ms);
        feed.Run(3000 * Ms, 18_000);
        Assert.InRange(controller.SendTargetKbps, 20_000, 26_000);

        feed.Run(100 * Ms, 21_600, slope: 0.2);

        // The cut still uses the rate of the packets that really arrived.
        Assert.InRange(controller.SendTargetKbps, 15_300 * 0.98, 15_300 * 1.02);
    }

    [Fact]
    public void FixedMode()
    {
        var controller = new CongestionController(new CongestionSettings(20_000, 100_000, true, 24_000), Frequency);
        Assert.Equal(24_000, controller.SendTargetKbps);
        var feed = new Feed(controller);
        feed.Run(1000 * Ms, 18_000, each: () => Assert.Equal(24_000, controller.SendTargetKbps));
        Assert.False(controller.TryTakeRateChange(out _));

        controller.SetFixedTotalKbps(30_000);
        feed.Run(4000 * Ms, 18_000, each: () => Assert.InRange(controller.SendTargetKbps, 24_000, 30_000));
        Assert.Equal(30_000, controller.SendTargetKbps);
        Assert.True(controller.TryTakeRateChange(out RateChange grown));
        Assert.Equal(RateReason.Increase, grown.Reason);

        controller.SetFixedTotalKbps(20_000);
        Assert.Equal(20_000, controller.SendTargetKbps);
        feed.Run(1500 * Ms, 18_000, each: () => Assert.Equal(20_000, controller.SendTargetKbps));
        // The cap moving is not a rate change of the controller's.
        Assert.False(controller.TryTakeRateChange(out _));

        feed.Run(100 * Ms, 21_600, slope: 0.2);

        Assert.InRange(controller.SendTargetKbps, 15_300 * 0.98, 15_300 * 1.02);
        Assert.True(controller.TryTakeRateChange(out RateChange change));
        Assert.Equal(new RateChange(controller.SendTargetKbps, RateReason.Overuse), change);
    }

    [Fact]
    public void SendBufferSkipCuts()
    {
        var controller = new CongestionController(new CongestionSettings(20_000, 100_000, false, 0), Frequency);
        var feed = new Feed(controller);
        feed.Run(600 * Ms, 18_000);
        Assert.False(controller.TryTakeRateChange(out _));

        controller.OnSendBufferSkip(10_000 * 125.0, 600 * Ms);

        Assert.Equal(8_500, controller.SendTargetKbps);
        Assert.True(controller.TryTakeRateChange(out RateChange change));
        Assert.Equal(new RateChange(8_500, RateReason.Overuse), change);

        // Back toward the rate the cut came from the growth is additive, not 8% per second.
        feed.Run(1000 * Ms, 8_000);
        int grown = controller.SendTargetKbps;
        Assert.InRange(grown, 8_501, 8_839);

        // A buffer that drains faster than the target sends, or no measured rate, changes nothing.
        controller.OnSendBufferSkip(20_000 * 125.0, 1600 * Ms);
        controller.OnSendBufferSkip(0, 1600 * Ms);
        Assert.Equal(grown, controller.SendTargetKbps);
        Assert.False(controller.TryTakeRateChange(out _));

        controller.OnSendBufferSkip(400 * 125.0, 1600 * Ms);
        Assert.Equal(500, controller.SendTargetKbps);

        var fixedRate = new CongestionController(new CongestionSettings(20_000, 100_000, true, 24_000), Frequency);
        fixedRate.OnSendBufferSkip(10_000 * 125.0, 0);
        Assert.Equal(8_500, fixedRate.SendTargetKbps);
    }

    // Sends 1,200-byte packets at a given rate; each arrives 10 ms plus a queueing delay after it was sent, and the
    // controller gets a Feedback every 20 ms with the packets that arrived at least 1 ms before it.
    private sealed class Feed(CongestionController controller)
    {
        private const long PacketBits = 1200 * 8;
        private const long BaseDelay = 10 * Ms;
        private const long ReturnDelay = Ms;

        private readonly Queue<PacketFate> _inFlight = new();
        private readonly PacketFate[] _fates = new PacketFate[1024];
        private long _now;
        private long _nextSend;
        private long _nextFeedback = 20 * Ms;
        private double _queueDelay;
        private ulong _number;

        // The queueing delay changes by `slope` for each unit of send time.
        public void Run(long duration, int sendKbps, double slope = 0, double loss = 0, Action? each = null)
        {
            long until = _now + duration;
            long interval = PacketBits * 1_000_000 / sendKbps;
            while (true)
            {
                long next = Math.Min(_nextSend, _nextFeedback);
                if (next > until)
                {
                    break;
                }
                if (next == _nextSend)
                {
                    _queueDelay = Math.Max(0, _queueDelay + slope * interval);
                    _inFlight.Enqueue(
                        new PacketFate(_number++, _nextSend, 1200, false, _nextSend + BaseDelay + (long)_queueDelay)
                    );
                    _nextSend += interval;
                    continue;
                }
                int count = 0;
                while (_inFlight.TryPeek(out PacketFate fate) && fate.ArrivalNs <= _nextFeedback - ReturnDelay)
                {
                    _fates[count++] = _inFlight.Dequeue();
                }
                controller.OnFates(_fates.AsSpan(0, count), loss, _nextFeedback);
                each?.Invoke();
                _nextFeedback += 20 * Ms;
            }
            _now = until;
        }
    }
}
