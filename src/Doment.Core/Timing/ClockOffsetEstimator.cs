namespace Doment.Core.Timing;

/// <summary>An estimate of host clock minus client clock; the true offset lies within <see cref="BoundNs"/> of it.</summary>
public readonly record struct OffsetEstimate(long OffsetNs, long BoundNs, long RoundTripNs);

/// <summary>
/// Clock offset from probe exchanges (spec section 7): the estimate in force is the sample with the lowest round trip
/// among the probes sent in the last 2 seconds. Written and read by one thread.
/// </summary>
public sealed class ClockOffsetEstimator(int capacity)
{
    private const long WindowNs = 2_000_000_000;

    private readonly long[] _sent = new long[capacity > 0 ? capacity : throw new ArgumentOutOfRangeException(nameof(capacity))];
    private readonly long[] _offsets = new long[capacity];
    private readonly long[] _roundTrips = new long[capacity];
    private int _next;
    private int _count;
    private OffsetEstimate _last;
    private bool _hasLast;

    /// <summary>Adds one answered probe: t1 and t4 on the client clock, t2 and t3 on the host's, all nanoseconds.</summary>
    public void Add(long t1, long t2, long t3, long t4)
    {
        _sent[_next] = t1;
        _offsets[_next] = ((t2 - t1) + (t3 - t4)) / 2;
        _roundTrips[_next] = (t4 - t1) - (t3 - t2);
        _next = (_next + 1) % _sent.Length;
        _count = Math.Min(_count + 1, _sent.Length);
    }

    // With no sample in the window the last estimate returned stays in force; false while none was ever returned.
    public bool TryEstimate(long nowClientNs, out OffsetEstimate estimate)
    {
        int best = -1;
        for (int i = 0; i < _count; i++)
        {
            if (_sent[i] >= nowClientNs - WindowNs && (best < 0 || _roundTrips[i] < _roundTrips[best]))
            {
                best = i;
            }
        }

        if (best >= 0)
        {
            _last = new OffsetEstimate(_offsets[best], _roundTrips[best] / 2, _roundTrips[best]);
            _hasLast = true;
        }

        estimate = _last;
        return _hasLast;
    }
}
