using Doment.Protocol.Media;
using Doment.Simulation;

namespace Doment.Core.Tests;

/// <summary>
/// Acceptance tests of the media transport spec that step the transport cores over the link model in virtual time
/// (spec section 11). A run that names no link uses the default link: 1 ms one way, no jitter, no rate limit and no
/// loss. A run that names one bitrate has its bitrate and its maximum bitrate at that value.
/// </summary>
[Collection(TimedGroup.Name)]
public sealed class MediaTransportAcceptance
{
    private const long Ms = 1_000_000;
    private const long Second = 1_000_000_000;

    // Default link, seed 1, 20,000 kbit/s, 120 fps, 600 frames.
    [Fact]
    public void a5_a_clean_600_frame_run_at_120_fps_and_20000_kbps_delivers_every_frame_byte_for_byte_in_order()
    {
        ScenarioResult result = new TransportScenario(new ScenarioSettings()).Run();

        Assert.Equal(0, result.Unverified);
        Assert.Equal(Enumerable.Range(0, 600).Select(frame => (uint)frame), result.Presented);
        Assert.Equal(600, result.Host.FramesSent);
        Assert.Equal(0, result.Host.CongestionSkips);
        Assert.Equal(new ClientCounters(0, 0, 0, 0, 0, 0, 0), result.Client);
        Assert.DoesNotContain(result.PacketTrace, packet => packet.Dropped);
    }

    // Default link, seed 1, 20,000 kbit/s, 120 fps, 600 frames. A 1 ms window is one of the clock milliseconds the
    // pacer refills its budget on (spec section 5).
    [Fact]
    public void a6_pacing_keeps_every_1_ms_window_under_the_budget_and_spreads_each_delta_frame_over_half_its_interval()
    {
        ScenarioResult result = new TransportScenario(new ScenarioSettings()).Run();

        const long TotalBytesPerSecond = 20_000 * 1000 / 8;
        int budget = (int)Math.Ceiling(1.5 * TotalBytesPerSecond * 0.001 / 1200) + 1;
        Assert.Equal(5, budget);
        long interval = Second / 120;

        int deltas = 0;
        foreach (
            IGrouping<uint, TracePacket> frame in result
                .PacketTrace.Where(packet => packet is { Down: true, Type: MediaType.Media })
                .GroupBy(packet => packet.Frame)
        )
        {
            if (frame.Key != 0)
            {
                int most = frame.GroupBy(packet => packet.SentAt / Ms).Max(window => window.Count());
                Assert.True(most <= budget, $"frame {frame.Key} sent {most} packets in one millisecond");
            }
            if (!frame.First().Key)
            {
                deltas++;
                long span = frame.Max(packet => packet.SentAt) - frame.Min(packet => packet.SentAt);
                Assert.True(span >= interval / 2, $"frame {frame.Key} left within {span} ns");
            }
        }
        Assert.Equal(599, deltas);
    }

    // Default link, seed 1, 20,000 kbit/s, 120 fps, 1,200 frames.
    [Fact]
    public void a23_the_transport_cores_allocate_nothing_per_frame_after_frame_120_of_1200()
    {
        ScenarioResult result = new TransportScenario(new ScenarioSettings { Frames = 1200 }).Run();

        Assert.Equal(1200, result.Presented.Count);
        Assert.Equal(1200, result.HostAllocatedBytes.Count);
        Assert.Equal(1200, result.ClientAllocatedBytes.Count);
        for (int frame = 120; frame < 1200; frame++)
        {
            Assert.True(result.HostAllocatedBytes[frame] == 0, $"host frame {frame}: {result.HostAllocatedBytes[frame]} B");
            Assert.True(result.ClientAllocatedBytes[frame] == 0, $"client frame {frame}: {result.ClientAllocatedBytes[frame]} B");
        }
    }

    // The default link with 5% random loss in both directions, seeds 11 and 12, 20,000 kbit/s, 120 fps, 600 frames.
    [Fact]
    public void a24_two_runs_with_the_same_seed_give_identical_traces_and_presented_frames()
    {
        LinkProfile lossy = LinkProfile.Default with { Loss = 0.05 };
        ScenarioResult Run(ulong seed) =>
            new TransportScenario(
                new ScenarioSettings
                {
                    Down = lossy,
                    Up = lossy,
                    Seed = seed,
                }
            ).Run();

        ScenarioResult first = Run(11);
        ScenarioResult second = Run(11);
        ScenarioResult other = Run(12);

        Assert.Contains(first.PacketTrace, packet => packet.Dropped);
        Assert.Equal(first.PacketTrace, second.PacketTrace);
        Assert.Equal(first.Presented, second.Presented);
        Assert.NotEqual(first.PacketTrace, other.PacketTrace);
    }
}
