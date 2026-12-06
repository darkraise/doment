namespace Doment.Simulation;

public enum JitterMode
{
    Independent,
    OrderPreserving,
}

public sealed record GilbertElliott(double GoodToBad, double BadToGood, double LossInBad);

// RateKbps 0 is an unlimited link and QueueBytes 0 an unlimited queue (spec section 11).
public sealed record LinkProfile(
    TimeSpan Delay,
    TimeSpan Jitter,
    JitterMode Mode,
    int RateKbps,
    int QueueBytes,
    double Loss,
    GilbertElliott? Burst
)
{
    public static LinkProfile Default { get; } =
        new(TimeSpan.FromMilliseconds(1), TimeSpan.Zero, JitterMode.Independent, 0, 0, 0, null);
}

public static class SplitMix64
{
    public static ulong Next(ref ulong state)
    {
        ulong z = state += 0x9E3779B97F4A7C15;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EB;
        return z ^ (z >> 31);
    }

    internal static double NextUnit(ref ulong state) => (Next(ref state) >> 11) * (1.0 / (1UL << 53));
}

// One direction of a link: a packet and its send time in, a delivery time or a drop out. Offers come in send-time
// order. Every offer makes the same four draws whatever the profile, so a seed reproduces every outcome.
public sealed class LinkModel
{
    private readonly long _frequency;
    private readonly List<(long At, LinkProfile Profile)> _schedule = [];
    private LinkProfile _profile;
    private int _nextChange;
    private ulong _random;
    private bool _bad;
    private long _linkFreeAt = long.MinValue;
    private long _lastDelivery = long.MinValue;

    public LinkModel(LinkProfile profile, ulong seed, long frequency)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentOutOfRangeException.ThrowIfLessThan(frequency, 1);
        _profile = profile;
        _random = seed;
        _frequency = frequency;
    }

    public long Drops { get; private set; }

    public void Schedule(long at, LinkProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        int index = _schedule.Count;
        while (index > _nextChange && _schedule[index - 1].At > at)
        {
            index--;
        }
        _schedule.Insert(index, (at, profile));
    }

    public bool Offer(int bytes, long sentAt, out long deliverAt)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bytes, 1);
        while (_nextChange < _schedule.Count && _schedule[_nextChange].At <= sentAt)
        {
            _profile = _schedule[_nextChange++].Profile;
        }
        LinkProfile p = _profile;

        double loss = SplitMix64.NextUnit(ref _random);
        double step = SplitMix64.NextUnit(ref _random);
        double burstLoss = SplitMix64.NextUnit(ref _random);
        double jitter = SplitMix64.NextUnit(ref _random);

        bool lost = loss < p.Loss;
        if (p.Burst is { } burst)
        {
            _bad = _bad ? step >= burst.BadToGood : step < burst.GoodToBad;
            lost |= _bad && burstLoss < burst.LossInBad;
        }
        else
        {
            _bad = false;
        }

        long departure = sentAt;
        if (p.RateKbps > 0)
        {
            double waitingBytes = Math.Max(0, _linkFreeAt - sentAt) * (p.RateKbps * 1000.0 / 8) / _frequency;
            if (p.QueueBytes > 0 && waitingBytes > p.QueueBytes)
            {
                Drops++;
                deliverAt = 0;
                return false;
            }
            departure = Math.Max(sentAt, _linkFreeAt) + bytes * 8L * _frequency / (p.RateKbps * 1000L);
            _linkFreeAt = departure;
        }

        if (lost)
        {
            Drops++;
            deliverAt = 0;
            return false;
        }

        long jitterTicks = Ticks(p.Jitter);
        deliverAt = Math.Max(departure, departure + Ticks(p.Delay) + (long)((jitter * 2 - 1) * jitterTicks));
        if (p.Mode == JitterMode.OrderPreserving)
        {
            deliverAt = Math.Max(deliverAt, _lastDelivery);
        }
        _lastDelivery = deliverAt;
        return true;
    }

    private long Ticks(TimeSpan span) => (long)((Int128)span.Ticks * _frequency / TimeSpan.TicksPerSecond);
}
