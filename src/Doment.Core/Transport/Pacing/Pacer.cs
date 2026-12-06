using Doment.Protocol.Media;

namespace Doment.Core.Transport.Pacing;

// Paces sealed packets at 1.5 × the send target (spec section 5): a byte budget refilled on each 1 ms boundary and
// capped at one refill plus one packet, so at most ⌈rate × 1 ms / 1,200 B⌉ + 1 packets leave in any 1 ms.
public sealed class Pacer
{
    private const double PacingFactor = 1.5;

    private readonly long _millisecond;
    private double _refill;
    private double _budget;
    private long _lastRefill;
    private bool _started;
    private long _openingRemaining;
    private double _openingRefill;

    public Pacer(long frequency)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(frequency, 1000);
        _millisecond = frequency / 1000;
    }

    public void SetRate(long sendTargetBytesPerSecond)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sendTargetBytesPerSecond);
        _refill = PacingFactor * sendTargetBytesPerSecond / 1000;
    }

    // The session's first frame leaves across its own frame interval, at the rate that empties it in that interval.
    public void OpeningFrame(int sealedBytes, long frameIntervalTicks, long now)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sealedBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(frameIntervalTicks, 1);
        _openingRemaining = sealedBytes;
        _openingRefill = (double)sealedBytes * _millisecond / frameIntervalTicks;
        _lastRefill = now / _millisecond;
        _started = true;
        _budget = _openingRefill;
    }

    public bool CanSend(int sealedBytes, long now, out long notBefore)
    {
        Refill(now);
        if (_budget >= sealedBytes)
        {
            notBefore = now;
            return true;
        }
        notBefore = (now / _millisecond + 1) * _millisecond;
        return false;
    }

    public void Sent(int sealedBytes, long now)
    {
        Refill(now);
        _budget -= sealedBytes;
        if (_openingRemaining > 0)
        {
            _openingRemaining -= sealedBytes;
            if (_openingRemaining <= 0)
            {
                _budget = Math.Min(_budget, Cap);
            }
        }
    }

    private double RefillBytes => _openingRemaining > 0 ? _openingRefill : _refill;

    private double Cap => RefillBytes + MediaLimits.MaxDatagram;

    private void Refill(long now)
    {
        long boundary = now / _millisecond;
        if (!_started)
        {
            _started = true;
            _lastRefill = boundary;
            _budget = Cap;
            return;
        }
        if (boundary > _lastRefill)
        {
            _budget = Math.Min(Cap, _budget + (boundary - _lastRefill) * RefillBytes);
            _lastRefill = boundary;
        }
    }
}

// The skip test of spec section 5: backlog = bytes admitted − send target × elapsed time, never below zero.
public sealed class SkipTest
{
    private readonly long _frequency;
    private double _target;
    private double _backlog;
    private long _at;
    private bool _excludeNext;

    public SkipTest(long frequency)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(frequency, 1);
        _frequency = frequency;
    }

    public void Admit(int sealedBytes, long now)
    {
        Drain(now);
        if (_excludeNext)
        {
            _excludeNext = false;
            return;
        }
        _backlog += sealedBytes;
    }

    public void SetTarget(long sendTargetBytesPerSecond, long now)
    {
        Drain(now);
        _target = sendTargetBytesPerSecond;
    }

    // Whole frame intervals of backlog less one, once the backlog exceeds one interval at the send target.
    public int SkipFor(long frameIntervalTicks, long now)
    {
        Drain(now);
        double interval = _target * frameIntervalTicks / _frequency;
        if (interval <= 0 || _backlog <= interval)
        {
            return 0;
        }
        return (int)Math.Min(int.MaxValue, Math.Floor(_backlog / interval) - 1);
    }

    // The session's opening frame: its bytes are left out of the backlog.
    public void Exclude() => _excludeNext = true;

    private void Drain(long now)
    {
        if (now > _at)
        {
            _backlog = Math.Max(0, _backlog - _target * (now - _at) / _frequency);
            _at = now;
        }
    }
}
