using Doment.Protocol.Media;

namespace Doment.Core.Transport.Congestion;

// FixedTotalKbps is the fixed bitrate with its parity and envelopes; it starts and caps the send target in fixed mode.
public readonly record struct CongestionSettings(int StartKbps, int MaxKbps, bool Fixed, int FixedTotalKbps);

public enum RateReason
{
    Overuse,
    Underuse,
    Loss,
    Increase,
}

public readonly record struct RateChange(int Kbps, RateReason Reason);

// Delay-based congestion control stepped by Feedback and the clock (spec section 6), after WebRTC's GCC: a trend line
// over the delay variation of 5 ms packet groups drives the delay target, the loss fraction a cap on it, and the send
// target is the lower of the two.
public sealed class CongestionController
{
    private const double BytesPerKbps = 125;
    private const double DecreaseFactor = 0.85;
    private const double GrowthPerSecond = 1.08;
    private const double CapGrowthPerSecond = 1.05;
    private const double AdditivePacketBytes = 1200;
    private const double AdditiveResponseSeconds = 0.1;
    private const double LossCapAbove = 0.10;
    private const double LossGrowBelow = 0.02;
    private const int RateBins = 64;
    private const int RateWindowBins = 50;
    private const long RateBinNs = 10_000_000;

    private readonly long _frequency;
    private readonly long _silence;
    private readonly bool _fixed;
    private readonly double _floor;
    private readonly Trendline _trend = new();
    private readonly long[] _binIndex = new long[RateBins];
    private readonly long[] _binBytes = new long[RateBins];
    private double _ceiling;
    private double _delayTarget;
    private double _lossCap = double.PositiveInfinity;
    private double _decreaseRate;
    private double _roundTripSeconds;
    private bool _increasing;
    private bool _started;
    private long _lastFeedback;
    private long _silentFrom;
    private bool _capped;
    private long _cappedAt;

    // The open packet group: its first and last send time and its last arrival.
    private bool _hasGroup;
    private long _groupFirstSent;
    private long _groupSent;
    private long _groupArrival;
    private bool _hasPrevious;
    private long _previousSent;
    private long _previousArrival;

    private bool _hasArrival;
    private long _firstArrival;
    private long _lastArrival;

    private RateReason _reason;
    private int _reportedKbps;
    private bool _reported;
    private long _reportedAt;
    private RateChange _pending;
    private bool _hasPending;

    public CongestionController(CongestionSettings settings, long frequency)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(frequency, 1000);
        _frequency = frequency;
        _silence = frequency / 2;
        _fixed = settings.Fixed;
        _floor = MediaLimits.MinBitrateKbps * BytesPerKbps;
        _ceiling = Math.Max(_floor, (settings.Fixed ? settings.FixedTotalKbps : settings.MaxKbps) * BytesPerKbps);
        _delayTarget = Math.Clamp(
            (settings.Fixed ? settings.FixedTotalKbps : settings.StartKbps) * BytesPerKbps,
            _floor,
            _ceiling
        );
        _reportedKbps = SendTargetKbps;
        Array.Fill(_binIndex, long.MinValue);
    }

    public long SendTargetBytesPerSecond => (long)Math.Round(SendTarget);

    public int SendTargetKbps => (int)Math.Round(SendTarget / BytesPerKbps);

    private double SendTarget => Math.Clamp(Math.Min(_delayTarget, _lossCap), _floor, _ceiling);

    // In fixed mode the cap follows the current parity share; a send target above a lower cap comes down at once.
    public void SetFixedTotalKbps(int kbps)
    {
        if (_fixed)
        {
            double before = SendTarget;
            _ceiling = Math.Max(_floor, kbps * BytesPerKbps);
            _delayTarget = Math.Min(_delayTarget, _ceiling);
            if (SendTarget < before)
            {
                // The cap's own move is not reported as a rate change.
                _reportedKbps = SendTargetKbps;
            }
        }
    }

    public void OnFates(ReadOnlySpan<PacketFate> fates, double lossFraction, long now)
    {
        Start(now);
        double seconds = Math.Min((double)(now - _lastFeedback) / _frequency, 1);
        _lastFeedback = now;

        long newestSent = long.MinValue;
        long newestArrival = long.MinValue;
        foreach (ref readonly PacketFate fate in fates)
        {
            if (fate.Lost)
            {
                continue;
            }
            newestSent = Math.Max(newestSent, fate.SentAt);
            newestArrival = Math.Max(newestArrival, fate.ArrivalNs);
            Received(fate);
        }
        // Only a Feedback naming a packet that arrived shows the path carries anything: one that names none ends no
        // silence and earns no growth.
        bool delivered = newestSent != long.MinValue;
        if (delivered)
        {
            _silentFrom = now;
            // The rate window ends at this Feedback's newest arrival, so one false arrival time does not outlive it.
            _lastArrival = newestArrival;
            // Send to Feedback: the round trip plus the wait for the Feedback, smoothed.
            double sample = Math.Max(0, (double)(now - newestSent) / _frequency);
            _roundTripSeconds = _roundTripSeconds == 0 ? sample : 0.875 * _roundTripSeconds + 0.125 * sample;
        }

        double before = SendTarget;
        switch (_trend.State)
        {
            case TrendState.Overuse:
                double rate = ReceiveRate();
                if (rate > 0)
                {
                    _delayTarget = Math.Max(_floor, Math.Min(_delayTarget, DecreaseFactor * rate));
                    _decreaseRate = rate;
                }
                else
                {
                    _delayTarget = Math.Max(_floor, DecreaseFactor * _delayTarget);
                }
                _increasing = false;
                break;
            case TrendState.Underuse:
                _increasing = false;
                break;
            default:
                // Growth starts with the Feedback after the one that ends a hold.
                if (_increasing && delivered)
                {
                    _delayTarget =
                        _decreaseRate > 0 && _delayTarget <= _decreaseRate
                            ? _delayTarget + AdditivePacketBytes / (_roundTripSeconds + AdditiveResponseSeconds) * seconds
                            : _delayTarget * Math.Pow(GrowthPerSecond, seconds);
                    _delayTarget = Math.Min(_delayTarget, _ceiling);
                }
                _increasing |= delivered;
                break;
        }
        Moved(before, RateReason.Overuse);

        before = SendTarget;
        if (lossFraction > LossCapAbove)
        {
            // The fraction covers a second, so one cut per second answers it.
            if (!_capped || now - _cappedAt >= _frequency)
            {
                _lossCap = Math.Max(_floor, before * (1 - 0.5 * lossFraction));
                _capped = true;
                _cappedAt = now;
            }
        }
        else if (lossFraction < LossGrowBelow && _capped && delivered)
        {
            _lossCap *= Math.Pow(CapGrowthPerSecond, seconds);
            if (_lossCap >= _ceiling)
            {
                _lossCap = double.PositiveInfinity;
                _capped = false;
            }
        }
        Moved(before, RateReason.Loss);
        Report(now);
    }

    // Holds the target while no Feedback arrives, and halves it for each 500 ms in which packets were sent and none
    // arrived.
    public void OnTick(bool sentSinceLastFeedback, long now)
    {
        Start(now);
        if (!sentSinceLastFeedback)
        {
            _silentFrom = now;
            return;
        }
        double before = SendTarget;
        while (now - _silentFrom >= _silence)
        {
            _silentFrom += _silence;
            _delayTarget = Math.Max(_floor, SendTarget / 2);
        }
        Moved(before, RateReason.Loss);
        Report(now);
    }

    // Over TCP the skip rule holds the send buffer level, so arrival times stop growing and the trend line reads a
    // path the stream overruns as normal (spec section 8).
    public void OnSendBufferSkip(double drainBytesPerSecond, long now)
    {
        Start(now);
        double before = SendTarget;
        double cut = Math.Max(_floor, DecreaseFactor * drainBytesPerSecond);
        if (drainBytesPerSecond > 0 && cut < _delayTarget)
        {
            _delayTarget = cut;
            _decreaseRate = drainBytesPerSecond;
            _increasing = false;
        }
        Moved(before, RateReason.Overuse);
        Report(now);
    }

    public bool TryTakeRateChange(out RateChange change)
    {
        change = _pending;
        bool had = _hasPending;
        _hasPending = false;
        return had;
    }

    private void Start(long now)
    {
        if (!_started)
        {
            _started = true;
            _lastFeedback = now;
            _silentFrom = now;
        }
    }

    private void Moved(double before, RateReason decrease)
    {
        double after = SendTarget;
        if (after < before)
        {
            _reason = decrease;
        }
        else if (after > before)
        {
            _reason = RateReason.Increase;
        }
    }

    // A move of more than 10% from the last reported target is queued, at most once per second.
    private void Report(long now)
    {
        int kbps = SendTargetKbps;
        if (Math.Abs(kbps - _reportedKbps) * 10L > _reportedKbps && (!_reported || now - _reportedAt >= _frequency))
        {
            _pending = new RateChange(kbps, _reason);
            _hasPending = true;
            _reportedKbps = kbps;
            _reported = true;
            _reportedAt = now;
        }
    }

    private void Received(in PacketFate fate)
    {
        if (!_hasArrival)
        {
            _hasArrival = true;
            _firstArrival = fate.ArrivalNs;
        }
        long index = fate.ArrivalNs / RateBinNs;
        int slot = (int)(index & (RateBins - 1));
        if (_binIndex[slot] != index)
        {
            _binIndex[slot] = index;
            _binBytes[slot] = 0;
        }
        _binBytes[slot] += fate.SealedBytes;

        // Packets sent within 5 ms form a group; a group is measured against the one before it when the next starts.
        if (_hasGroup && fate.SentAt - _groupFirstSent <= _frequency * 5 / 1000)
        {
            _groupSent = Math.Max(_groupSent, fate.SentAt);
            _groupArrival = Math.Max(_groupArrival, fate.ArrivalNs);
            return;
        }
        if (_hasGroup)
        {
            if (_hasPrevious)
            {
                double sendMs = (_groupSent - _previousSent) * 1000.0 / _frequency;
                double arrivalMs = (_groupArrival - _previousArrival) / 1_000_000.0;
                _trend.Update(arrivalMs, sendMs, (_groupArrival - _firstArrival) / 1_000_000.0);
            }
            _hasPrevious = true;
            _previousSent = _groupSent;
            _previousArrival = _groupArrival;
        }
        _hasGroup = true;
        _groupFirstSent = fate.SentAt;
        _groupSent = fate.SentAt;
        _groupArrival = fate.ArrivalNs;
    }

    // Bytes that arrived in the last 500 ms the Feedback covers, per second.
    private double ReceiveRate()
    {
        if (!_hasArrival)
        {
            return 0;
        }
        long current = _lastArrival / RateBinNs;
        long oldest = current;
        long bytes = 0;
        for (int i = 0; i < RateBins; i++)
        {
            if (_binIndex[i] > current - RateWindowBins && _binIndex[i] <= current)
            {
                bytes += _binBytes[i];
                oldest = Math.Min(oldest, _binIndex[i]);
            }
        }
        // Before 500 ms of arrivals exist the span starts at the oldest bin that holds any.
        return bytes * 1e9 / Math.Max(_lastArrival - oldest * RateBinNs, RateBinNs);
    }

    private enum TrendState
    {
        Normal,
        Overuse,
        Underuse,
    }

    // The trend-line estimator of WebRTC's GCC, in milliseconds: the least-squares slope of the smoothed accumulated
    // delay variation over the last 20 groups (fewer until 20 exist), scaled and compared with an adaptive threshold.
    private sealed class Trendline
    {
        private const int Window = 20;
        private const double Smoothing = 0.9;
        private const double Gain = 4;
        private const int MaxDeltas = 60;
        private const double OveruseMs = 10;
        private const double GainBelow = 0.039;
        private const double GainAbove = 0.0087;
        private const double MaxAdaptOffset = 15;
        private const double MaxAdaptStepMs = 100;

        private readonly double[] _times = new double[Window];
        private readonly double[] _delays = new double[Window];
        private int _head;
        private int _count;
        private int _deltas;
        private double _accumulated;
        private double _smoothed;
        private double _slope;
        private double _threshold = 12.5;
        private double _overFor = -1;
        private int _overCount;
        private bool _adapted;
        private double _adaptedAt;

        public TrendState State { get; private set; }

        public void Update(double arrivalDeltaMs, double sendDeltaMs, double arrivalMs)
        {
            _deltas = Math.Min(_deltas + 1, 1000);
            _accumulated += arrivalDeltaMs - sendDeltaMs;
            _smoothed = Smoothing * _smoothed + (1 - Smoothing) * _accumulated;
            int slot = (_head + _count) % Window;
            if (_count == Window)
            {
                _head = (_head + 1) % Window;
            }
            else
            {
                _count++;
            }
            _times[slot] = arrivalMs;
            _delays[slot] = _smoothed;

            double previous = _slope;
            // A line fits from two groups on. Waiting for all 20 leaves a stream that starts above what the path
            // carries queueing for the whole wait.
            if (_count >= 2)
            {
                _slope = Slope(previous);
            }
            Detect(previous, sendDeltaMs, arrivalMs);
        }

        private double Slope(double fallback)
        {
            double meanTime = 0;
            double meanDelay = 0;
            for (int i = 0; i < _count; i++)
            {
                meanTime += _times[i];
                meanDelay += _delays[i];
            }
            meanTime /= _count;
            meanDelay /= _count;
            double numerator = 0;
            double denominator = 0;
            for (int i = 0; i < _count; i++)
            {
                numerator += (_times[i] - meanTime) * (_delays[i] - meanDelay);
                denominator += (_times[i] - meanTime) * (_times[i] - meanTime);
            }
            return denominator == 0 ? fallback : numerator / denominator;
        }

        private void Detect(double previousSlope, double sendDeltaMs, double arrivalMs)
        {
            if (_deltas < 2)
            {
                State = TrendState.Normal;
                return;
            }
            double modified = Math.Min(_deltas, MaxDeltas) * _slope * Gain;
            if (modified > _threshold)
            {
                _overFor = _overFor < 0 ? sendDeltaMs / 2 : _overFor + sendDeltaMs;
                _overCount++;
                if (_overFor > OveruseMs && _overCount > 1 && _slope >= previousSlope)
                {
                    _overFor = 0;
                    _overCount = 0;
                    State = TrendState.Overuse;
                }
            }
            else
            {
                _overFor = -1;
                _overCount = 0;
                State = modified < -_threshold ? TrendState.Underuse : TrendState.Normal;
            }

            // The threshold moves toward |trend|, faster down than up, and ignores a spike far above it.
            if (!_adapted)
            {
                _adapted = true;
                _adaptedAt = arrivalMs;
            }
            double magnitude = Math.Abs(modified);
            if (magnitude <= _threshold + MaxAdaptOffset)
            {
                double gain = magnitude < _threshold ? GainBelow : GainAbove;
                double elapsed = Math.Min(arrivalMs - _adaptedAt, MaxAdaptStepMs);
                _threshold = Math.Clamp(_threshold + gain * (magnitude - _threshold) * elapsed, 6, 600);
            }
            _adaptedAt = arrivalMs;
        }
    }
}
