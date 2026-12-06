using Doment.Core.Transport;
using Doment.Protocol.Media;

namespace Doment.Core.Tests;

public sealed class FeedbackTests
{
    private const long Frequency = 1_000_000_000;
    private const long Ms = Frequency / 1000;
    private const long Us = Ms / 1000;

    // A Feedback's arrival delta is in 64 µs units (spec section 2).
    private const long Unit = 64 * Us;

    [Fact]
    public void Cadence()
    {
        var builder = new FeedbackBuilder(Frequency);
        Assert.Null(Write(builder, 0));

        var written = new List<long>();
        int reported = 0;
        for (long t = 0; t <= 400 * Ms; t += Ms)
        {
            if (t <= 95 * Ms)
            {
                builder.Arrived(100 + (ulong)(t / Ms), t);
            }
            while (Write(builder, t) is { } report)
            {
                Assert.InRange(report.Count, 1, MediaLimits.MaxFeedbackCount);
                Assert.Empty(report.Lost);
                written.Add(t);
                reported += report.Count;
            }
        }

        // Every 20 ms while packets arrive; the packets after the Feedback at 80 ms go in one more, then none.
        Assert.Equal(new[] { 0, 20 * Ms, 40 * Ms, 60 * Ms, 80 * Ms, 100 * Ms }, written);
        Assert.InRange(written[^1], 95 * Ms, 195 * Ms);
        Assert.Equal(96, reported);
        Assert.Equal(0, builder.LateArrivals);
    }

    [Fact]
    public void RangeAndLoss()
    {
        // Packet 5 is known missing from 1.5 ms, when packet 6 arrives; with a 10 ms loss timer it is lost at 11.5 ms.
        Report early = Assert.IsType<Report>(Write(Arrivals(), 5 * Ms));
        Assert.Equal((1ul, 4), (early.First, early.Count));
        Assert.Empty(early.Lost);
        Report before = Assert.IsType<Report>(Write(Arrivals(), 11 * Ms + 500 * Us - 1));
        Assert.Equal((1ul, 4), (before.First, before.Count));

        var history = new SendHistory(64, Frequency);
        for (ulong n = 1; n <= 8; n++)
        {
            history.Sent(n, 1000 + (int)n, SentAt(n));
        }
        FeedbackBuilder builder = Arrivals();
        builder.SetNewestDecoded(7);
        Report report = Assert.IsType<Report>(Write(builder, 12 * Ms, history));
        Assert.Equal((1ul, 8), (report.First, report.Count));
        Assert.Equal(new[] { 5ul }, report.Lost);
        Assert.Equal(7u, report.NewestDecoded);
        Assert.Equal(8, report.Fates.Length);
        for (int i = 0; i < 8; i++)
        {
            ulong n = (ulong)i + 1;
            PacketFate fate = report.Fates[i];
            Assert.Equal(n, fate.PacketNumber);
            Assert.Equal(SentAt(n), fate.SentAt);
            Assert.Equal(1000 + (int)n, fate.SealedBytes);
            Assert.Equal(n == 5, fate.Lost);
            if (n != 5)
            {
                Assert.InRange(fate.ArrivalNs, ArrivedAt(n) - Unit + 1, ArrivedAt(n) + Unit - 1);
            }
        }

        // Arriving after it was reported lost, packet 5 is counted and never reported again.
        builder.Arrived(5, 15 * Ms);
        Assert.Equal(1, builder.LateArrivals);
        builder.Arrived(9, 16 * Ms);
        builder.Arrived(10, 17 * Ms);
        builder.SetNewestDecoded(null);
        Assert.Null(Write(builder, 31 * Ms));
        Report next = Assert.IsType<Report>(Write(builder, 32 * Ms));
        Assert.Equal((9ul, 2), (next.First, next.Count));
        Assert.Empty(next.Lost);
        Assert.Equal(0xFFFF_FFFFu, next.NewestDecoded);
        Assert.Null(Write(builder, 500 * Ms));
        Assert.Equal(1, builder.LateArrivals);

        // Arriving before it was reported, packet 5 is an ordinary reordered packet with a negative delta after it.
        FeedbackBuilder reordered = Arrivals();
        var again = new SendHistory(64, Frequency);
        for (ulong n = 1; n <= 8; n++)
        {
            again.Sent(n, 1000 + (int)n, SentAt(n));
        }
        Assert.NotNull(Write(reordered, 5 * Ms));
        reordered.Arrived(5, 8 * Ms);
        Report rest = Assert.IsType<Report>(Write(reordered, 25 * Ms, again));
        Assert.Equal((5ul, 4), (rest.First, rest.Count));
        Assert.Empty(rest.Lost);
        Assert.Equal(0, reordered.LateArrivals);
        Assert.InRange(rest.Fates[0].ArrivalNs, 8 * Ms - Unit + 1, 8 * Ms + Unit - 1);
        Assert.InRange(rest.Fates[1].ArrivalNs, ArrivedAt(6) - Unit + 1, ArrivedAt(6) + Unit - 1);
        Assert.Equal(4, rest.Fates.Length);
    }

    [Fact]
    public void SplitsLongRanges()
    {
        var builder = new FeedbackBuilder(Frequency);
        for (ulong n = 1; n <= 1300; n++)
        {
            builder.Arrived(n, (long)n * 10 * Us);
        }
        var ranges = new List<(ulong First, int Count)>();
        while (Write(builder, 20 * Ms) is { } report)
        {
            Assert.Empty(report.Lost);
            ranges.Add((report.First, report.Count));
        }
        Assert.Equal(new[] { (1ul, 512), (513ul, 512), (1025ul, 276) }, ranges);

        // 3 s is beyond what an i16 of 64 µs units holds (2.097 s): the Feedback ends and the next starts there.
        var gap = new FeedbackBuilder(Frequency);
        var history = new SendHistory(64, Frequency);
        for (ulong n = 1; n <= 15; n++)
        {
            history.Sent(n, 1200, (long)n * Ms);
            gap.Arrived(n, n <= 10 ? (long)n * Ms : 3000 * Ms + (long)n * Ms);
        }
        Report first = Assert.IsType<Report>(Write(gap, 3020 * Ms, history));
        Assert.Equal((1ul, 10), (first.First, first.Count));
        Report second = Assert.IsType<Report>(Write(gap, 3020 * Ms, history));
        Assert.Equal((11ul, 5), (second.First, second.Count));
        Assert.InRange(second.Fates[0].ArrivalNs, 3011 * Ms - Unit + 1, 3011 * Ms + Unit - 1);
        Assert.InRange(second.Fates[4].ArrivalNs, 3015 * Ms - Unit + 1, 3015 * Ms + Unit - 1);
        Assert.Null(Write(gap, 3020 * Ms, history));
    }

    [Fact]
    public void LossFraction()
    {
        // 1,000 packets per second, every 20th lost, each arriving 5 ms after it was sent.
        var history = new SendHistory(4096, Frequency);
        var builder = new FeedbackBuilder(Frequency);
        Assert.Equal(0, history.LossFraction(0));
        for (long t = 0; t <= 2000 * Ms; t += Ms)
        {
            ulong sent = (ulong)(t / Ms);
            history.Sent(sent, 1200, t);
            if (t >= 5 * Ms && (sent - 5) % 20 != 10)
            {
                builder.Arrived(sent - 5, t);
            }
            while (Write(builder, t, history) is not null) { }
        }
        Assert.InRange(history.LossFraction(2000 * Ms), 0.049, 0.051);
        // Nothing sent in the last second was reported lost once that second has gone by.
        Assert.Equal(0, history.LossFraction(3100 * Ms));

        // Until a second has passed, the fraction covers the Feedback received so far.
        var young = new SendHistory(4096, Frequency);
        var reports = new FeedbackBuilder(Frequency);
        for (long t = 0; t <= 330 * Ms; t += Ms)
        {
            ulong sent = (ulong)(t / Ms);
            if (sent < 300)
            {
                young.Sent(sent, 1200, t);
                if (sent is not (50 or 150 or 250))
                {
                    reports.Arrived(sent, t);
                }
            }
            while (Write(reports, t, young) is not null) { }
        }
        Assert.Equal(0.01, young.LossFraction(330 * Ms), 9);
    }

    private static long SentAt(ulong n) => (long)n * 100 * Us;

    private static long ArrivedAt(ulong n) =>
        n <= 4 ? (long)n * 300 * Us + 17 * Us : 1500 * Us + (long)(n - 6) * 250 * Us + 5 * Us;

    private static FeedbackBuilder Arrivals()
    {
        var builder = new FeedbackBuilder(Frequency);
        builder.SetLossTimer(10 * Ms);
        foreach (ulong n in new ulong[] { 1, 2, 3, 4, 6, 7, 8 })
        {
            builder.Arrived(n, ArrivedAt(n));
        }
        return builder;
    }

    private static Report? Write(FeedbackBuilder builder, long now, SendHistory? history = null)
    {
        var plaintext = new byte[MediaLimits.MaxPlaintext];
        if (!builder.TryWrite(now, plaintext, out int length))
        {
            Assert.Equal(0, length);
            return null;
        }
        Assert.Equal(MediaRejection.None, MediaParser.Parse(plaintext.AsSpan(0, length), out MediaMessage feedback));
        Assert.Equal(MediaType.Feedback, feedback.Type);
        var lost = new List<ulong>();
        for (int i = 0; i < feedback.Count; i++)
        {
            if ((feedback.Received[i >> 3] & (1 << (i & 7))) == 0)
            {
                lost.Add(feedback.FirstPacket + (ulong)i);
            }
        }
        var fates = new PacketFate[feedback.Count];
        int filled = history?.Apply(feedback, fates) ?? 0;
        if (history is not null)
        {
            // A packet is matched once: the same Feedback applied again names nothing the history still holds.
            Assert.Equal(0, history.Apply(feedback, new PacketFate[feedback.Count]));
        }
        return new Report(feedback.FirstPacket, feedback.Count, [.. lost], feedback.NewestDecoded, fates[..filled]);
    }

    private sealed record Report(ulong First, int Count, ulong[] Lost, uint NewestDecoded, PacketFate[] Fates);
}
