namespace Doment.Simulation.Tests;

public sealed class LinkModelTests
{
    private const long Frequency = 1_000_000_000;
    private const long Millisecond = Frequency / 1000;
    private const long Microsecond = Frequency / 1_000_000;

    [Fact]
    public void DefaultDelays()
    {
        var link = new LinkModel(LinkProfile.Default, 1, Frequency);

        for (int i = 0; i < 10_000; i++)
        {
            long sentAt = i * 37 * Microsecond;
            Assert.True(link.Offer(1200, sentAt, out long deliverAt));
            Assert.Equal(sentAt + Millisecond, deliverAt);
        }
        Assert.Equal(0, link.Drops);
    }

    [Theory]
    [InlineData(JitterMode.OrderPreserving)]
    [InlineData(JitterMode.Independent)]
    public void JitterModes(JitterMode mode)
    {
        var profile = LinkProfile.Default with
        {
            Delay = TimeSpan.FromMilliseconds(20),
            Jitter = TimeSpan.FromMilliseconds(10),
            Mode = mode,
        };
        var link = new LinkModel(profile, 3, Frequency);
        long previous = long.MinValue;
        int earlier = 0;

        for (int i = 0; i < 10_000; i++)
        {
            long sentAt = i * 100 * Microsecond;
            Assert.True(link.Offer(1200, sentAt, out long deliverAt));
            long delay = deliverAt - sentAt;
            Assert.InRange(delay, 10 * Millisecond, 30 * Millisecond);
            if (deliverAt < previous)
            {
                earlier++;
            }
            previous = deliverAt;
        }

        if (mode == JitterMode.OrderPreserving)
        {
            Assert.Equal(0, earlier);
        }
        else
        {
            Assert.True(earlier > 0);
        }
    }

    [Fact]
    public void RateAndQueue()
    {
        var profile = LinkProfile.Default with { RateKbps = 10_000, QueueBytes = 12_500 };
        var link = new LinkModel(profile, 1, Frequency);
        var delivered = new List<long>();

        for (int i = 0; i < 20; i++)
        {
            if (link.Offer(1200, 0, out long deliverAt))
            {
                delivered.Add(deliverAt);
            }
        }

        Assert.Equal(11, delivered.Count);
        Assert.Equal(9, link.Drops);
        Assert.Equal(960 * Microsecond + Millisecond, delivered[0]);
        for (int i = 1; i < delivered.Count; i++)
        {
            Assert.Equal(960 * Microsecond, delivered[i] - delivered[i - 1]);
        }

        // Once the queue drains, the link takes packets again.
        Assert.True(link.Offer(1200, delivered[^1], out long later));
        Assert.Equal(delivered[^1] + 960 * Microsecond + Millisecond, later);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LossRates(bool burst)
    {
        var profile = burst
            ? LinkProfile.Default with
            {
                Burst = new GilbertElliott(0.002, 0.25, 1.0),
            }
            : LinkProfile.Default with
            {
                Loss = 0.05,
            };
        var link = new LinkModel(profile, 11, Frequency);
        const int Packets = 200_000;
        int drops = 0;
        int bursts = 0;
        bool lastDropped = false;

        for (int i = 0; i < Packets; i++)
        {
            bool dropped = !link.Offer(1200, i * Millisecond, out _);
            if (dropped)
            {
                drops++;
                if (!lastDropped)
                {
                    bursts++;
                }
            }
            lastDropped = dropped;
        }

        Assert.Equal(drops, link.Drops);
        double rate = (double)drops / Packets;
        if (burst)
        {
            Assert.InRange(rate, 0.006, 0.010);
            Assert.InRange((double)drops / bursts, 3.5, 4.5);
        }
        else
        {
            Assert.InRange(rate, 0.047, 0.053);
        }
    }

    [Fact]
    public void ScheduleAndSeed()
    {
        var link = new LinkModel(LinkProfile.Default with { RateKbps = 50_000 }, 1, Frequency);
        link.Schedule(Frequency, LinkProfile.Default with { RateKbps = 20_000 });

        Assert.True(link.Offer(1200, Frequency / 2, out long before));
        Assert.Equal(Frequency / 2 + 192 * Microsecond + Millisecond, before);
        Assert.True(link.Offer(1200, Frequency * 3 / 2, out long after));
        Assert.Equal(Frequency * 3 / 2 + 480 * Microsecond + Millisecond, after);

        var lossy = LinkProfile.Default with
        {
            Jitter = TimeSpan.FromMilliseconds(5),
            Loss = 0.1,
            Burst = new GilbertElliott(0.01, 0.3, 0.8),
        };
        (bool, long)[] first = Outcomes(new LinkModel(lossy, 7, Frequency));
        (bool, long)[] second = Outcomes(new LinkModel(lossy, 7, Frequency));
        (bool, long)[] other = Outcomes(new LinkModel(lossy, 8, Frequency));

        Assert.Equal(first, second);
        Assert.NotEqual(first, other);
    }

    private static (bool, long)[] Outcomes(LinkModel link)
    {
        var outcomes = new (bool, long)[1000];
        for (int i = 0; i < outcomes.Length; i++)
        {
            bool delivered = link.Offer(1200, i * 250 * Microsecond, out long deliverAt);
            outcomes[i] = (delivered, delivered ? deliverAt : 0);
        }
        return outcomes;
    }
}
