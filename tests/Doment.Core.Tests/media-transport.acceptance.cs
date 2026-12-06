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

    // The default link with 1% random loss in both directions, seed 7, 20,000 kbit/s, 120 fps, 60 s.
    [Fact]
    public void a7_at_1_percent_loss_99_percent_of_frames_are_presented_and_no_key_frame_follows_the_first()
    {
        ScenarioResult result = Minute(LinkProfile.Default with { Loss = 0.01 }, 7);

        Assert.True(result.Presented.Count >= 7128, Describe(result));
        Assert.True(result.Host.KeyFrames == 0 && result.Client.KeyFrames == 0, Describe(result));
        Assert.Equal(0, result.Unverified);
    }

    // The default link with 5% random loss in both directions, seed 8, 20,000 kbit/s, 120 fps, 60 s.
    [Fact]
    public void a8_at_5_percent_loss_95_percent_of_frames_are_presented_and_at_most_one_key_frame_follows_the_first()
    {
        ScenarioResult result = Minute(LinkProfile.Default with { Loss = 0.05 }, 8);

        Assert.True(result.Presented.Count >= 6840, Describe(result));
        Assert.True(result.Host.KeyFrames <= 1 && result.Client.KeyFrames <= 1, Describe(result));
        Assert.Equal(0, result.Unverified);
    }

    // The default link with Gilbert-Elliott loss (good to bad 0.002, bad to good 0.25, loss in bad 1.0) in both
    // directions, seed 9, 20,000 kbit/s, 120 fps, 60 s. A loss episode is a run of frames not presented between two
    // presented frames. An answer that itself loses packets on the link is a new loss, which the host answers again
    // (spec section 4, A31), so a run holds a second answer only after one that lost packets.
    [Fact]
    public void a9_under_burst_loss_93_percent_are_presented_with_one_answer_per_episode_and_no_key_frame()
    {
        ScenarioResult result = Minute(LinkProfile.Default with { Burst = new GilbertElliott(0.002, 0.25, 1.0) }, 9);

        Assert.True(result.Presented.Count >= 6696, Describe(result));
        Assert.True(result.Host.KeyFrames == 0 && result.Client.KeyFrames == 0, Describe(result));

        // Every frame sent as a recovery or key frame after the first, with the packets it lost on the link.
        (uint Frame, int Dropped)[] answers =
        [
            .. result
                .PacketTrace.Where(packet => packet.Down && packet.Frame != 0 && (packet.Key || packet.Recovery))
                .GroupBy(packet => packet.Frame)
                .Select(frame => (frame.Key, frame.Count(packet => packet.Dropped))),
        ];
        int episodes = 0;
        for (int i = 1; i < result.Presented.Count; i++)
        {
            uint before = result.Presented[i - 1];
            uint after = result.Presented[i];
            (uint Frame, int Dropped)[] inside = [.. answers.Where(answer => answer.Frame > before && answer.Frame <= after)];
            if (after == before + 1)
            {
                Assert.True(inside.Length == 0, $"frame {after} is an answer to no loss");
                continue;
            }
            episodes++;
            for (int j = 1; j < inside.Length; j++)
            {
                Assert.True(
                    inside[j - 1].Dropped > 0,
                    $"frames {inside[j - 1].Frame} and {inside[j].Frame} both answer the loss after frame {before}"
                );
            }
        }
        Assert.True(episodes > 0, Describe(result));
    }

    // 20 ms one way with 10 ms of uniform jitter in both directions and no loss, seed 33, 20,000 kbit/s, 120 fps, 60 s.
    [Theory]
    [InlineData(JitterMode.OrderPreserving)]
    [InlineData(JitterMode.Independent)]
    public void a33_jitter_without_loss_declares_nothing_lost_in_either_jitter_mode(JitterMode mode)
    {
        LinkProfile link = LinkProfile.Default with
        {
            Delay = TimeSpan.FromMilliseconds(20),
            Jitter = TimeSpan.FromMilliseconds(10),
            Mode = mode,
        };
        ScenarioResult result = Minute(link, 33);

        int recovers = result.PacketTrace.Count(packet => packet.Type == MediaType.Recover);
        Assert.True(result.Client is { LostInNetwork: 0, ReferenceLost: 0 }, Describe(result));
        Assert.True(recovers == 0, $"{recovers} Recovers; {Describe(result)}");
        Assert.True(result.Presented.Count == 7200, Describe(result));
    }

    // The default link, seed 1, 20,000 kbit/s, 120 fps, 15 s, with every packet both ways dropped for 50 ms and, in a
    // second run, for 200 ms (more than 16 frames) from 10 s.
    [Fact]
    public void a10_a_50_ms_outage_ends_with_a_recovery_frame_and_a_200_ms_outage_with_one_key_frame()
    {
        ScenarioResult brief = Outage(50);
        (uint before, uint after) = Assert.Single(Gaps(brief));
        TracePacket answer = Media(brief, after);
        Assert.True(answer is { Recovery: true, Key: false }, $"frame {after} after {before}: {answer}");
        Assert.True(answer.Reference <= before && brief.Presented.Contains(answer.Reference), answer.ToString());
        Assert.Equal(0, brief.Host.KeyFrames);

        ScenarioResult longer = Outage(200);
        (before, after) = Assert.Single(Gaps(longer));
        Assert.True(Media(longer, after).Key, $"frame {after} after {before}: {Media(longer, after)}");
        Assert.Equal(1, longer.Host.KeyFrames);
        Assert.Equal(1, longer.Client.KeyFrames);
    }

    // 20,000 kbit/s, 120 fps, 10 s, seed 1. First and second run: 50 ms one way, so Recovers repeat for a round trip
    // before an answer can arrive; frame 600 is dropped whole, then a 200 ms outage at 5 s draws a key frame that is
    // still arriving while Recovers reach the host. Third run: the default link with two 200 ms outages 300 ms apart.
    [Fact]
    public void a11_repeated_recovers_draw_one_answer_and_key_frames_stay_500_ms_apart()
    {
        LinkProfile far = LinkProfile.Default with { Delay = TimeSpan.FromMilliseconds(50) };
        ScenarioResult one = new TransportScenario(
            new ScenarioSettings
            {
                Frames = 1200,
                Down = far,
                Up = far,
                Drop = packet => packet is { Down: true, Type: MediaType.Media, Frame: 600 },
            }
        ).Run();
        int recovers = one.PacketTrace.Count(packet => packet.Type == MediaType.Recover);
        Assert.True(recovers >= 3, $"{recovers} Recovers");
        Assert.True(Assert.Single(Answers(one)).Recovery);
        Assert.Single(Gaps(one));

        ScenarioResult key = new TransportScenario(
            new ScenarioSettings
            {
                Frames = 1200,
                Down = far,
                Up = far,
                Outages = [(TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(5200))],
            }
        ).Run();
        TracePacket answer = Assert.Single(Answers(key));
        Assert.True(answer.Key);
        long arriving = key
            .PacketTrace.Where(packet => packet is { Down: true, Type: MediaType.Media } && packet.Frame == answer.Frame)
            .Max(packet => packet.DeliveredAt);
        Assert.Contains(
            key.PacketTrace,
            packet => packet.Type == MediaType.Recover && packet.DeliveredAt > answer.SentAt && packet.SentAt < arriving
        );

        ScenarioResult two = new TransportScenario(
            new ScenarioSettings
            {
                Frames = 1200,
                Outages =
                [
                    (TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(5200)),
                    (TimeSpan.FromMilliseconds(5500), TimeSpan.FromMilliseconds(5700)),
                ],
            }
        ).Run();
        long[] keys = [.. Answers(two).Where(packet => packet.Key).Select(packet => packet.SentAt)];
        Assert.NotEmpty(keys);
        Assert.All(keys.Zip(keys.Skip(1)), pair => Assert.True(pair.Second - pair.First >= 500 * Ms, $"{pair}"));
        Assert.Equal(1200u - 1, two.Presented[^1]);
    }

    // 20 ms one way with 10 ms of independent jitter and 20% random loss in both directions, seed 16, 20,000 kbit/s,
    // 120 fps, 10 s, 1,000 control records each way and the client's Bye.
    [Fact]
    public void a16_control_records_cross_20_percent_loss_and_jitter_exactly_once_in_order()
    {
        LinkProfile rough = LinkProfile.Default with
        {
            Delay = TimeSpan.FromMilliseconds(20),
            Jitter = TimeSpan.FromMilliseconds(10),
            Mode = JitterMode.Independent,
            Loss = 0.20,
        };
        ScenarioResult result = new TransportScenario(
            new ScenarioSettings
            {
                Frames = 1200,
                Down = rough,
                Up = rough,
                Seed = 16,
                ControlRecords = 1000,
            }
        ).Run();

        IEnumerable<uint> all = Enumerable.Range(0, 1000).Select(record => (uint)record);
        Assert.Equal(all, result.HostRecords);
        Assert.Equal(all, result.ClientRecords);
        Assert.True(result.ByeDelivered);
        Assert.Contains(result.PacketTrace, packet => packet is { Type: MediaType.Control, Dropped: true });
    }

    // The default link with 5% random loss in both directions, seed 23, 20,000 kbit/s, 120 fps, 1,200 frames, 1,000
    // control records each way.
    [Fact]
    public void a23_with_control_traffic_and_5_percent_loss_the_cores_still_allocate_nothing_after_frame_120()
    {
        LinkProfile lossy = LinkProfile.Default with { Loss = 0.05 };
        ScenarioResult result = new TransportScenario(
            new ScenarioSettings
            {
                Frames = 1200,
                Down = lossy,
                Up = lossy,
                Seed = 23,
                ControlRecords = 1000,
            }
        ).Run();

        Assert.Equal(1000, result.HostRecords.Count);
        Assert.Equal(1000, result.ClientRecords.Count);
        Assert.True(result.Client.LostInNetwork > 0, Describe(result));
        for (int frame = 120; frame < 1200; frame++)
        {
            Assert.True(result.HostAllocatedBytes[frame] == 0, $"host frame {frame}: {result.HostAllocatedBytes[frame]} B");
            Assert.True(result.ClientAllocatedBytes[frame] == 0, $"client frame {frame}: {result.ClientAllocatedBytes[frame]} B");
        }
    }

    // The default link (2 ms round trip), seed 1, 20,000 kbit/s, 120 fps, 10 s: frame 600 is dropped whole, and so is
    // the first recovery frame the host sends.
    [Fact]
    public void a31_a_dropped_recovery_frame_is_answered_again_within_100_ms_and_a_round_trip()
    {
        uint? answer = null;
        long droppedAt = 0;
        bool Drop(ScenarioPacket packet)
        {
            if (!packet.Down || packet.Type != MediaType.Media)
            {
                return false;
            }
            if (packet.Recovery && answer is null)
            {
                answer = packet.Frame;
                droppedAt = packet.SentAt;
            }
            return packet.Frame == 600 || packet.Frame == answer;
        }

        ScenarioResult result = new TransportScenario(new ScenarioSettings { Frames = 1200, Drop = Drop }).Run();

        Assert.NotNull(answer);
        (_, uint after) = Assert.Single(Gaps(result));
        Assert.Equal(2, Answers(result).Count);
        Assert.True(Media(result, after).Recovery || Media(result, after).Key);
        int index = result.Presented.Select((frame, i) => (frame, i)).First(entry => entry.frame == after).i;
        long presentedAt = after * Second / 120 + result.CaptureToReceive[index];
        Assert.True(presentedAt - droppedAt <= 102 * Ms, $"presented {presentedAt - droppedAt} ns after the drop");
    }

    private static ScenarioResult Outage(int milliseconds) =>
        new TransportScenario(
            new ScenarioSettings
            {
                Frames = 1800,
                Outages = [(TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(10_000 + milliseconds))],
            }
        ).Run();

    // Runs of frames sent and not presented between two presented frames. A frame the encoder skipped was not sent:
    // a later key frame costs up to three skipped frames (spec section 5).
    private static List<(uint Before, uint After)> Gaps(ScenarioResult result)
    {
        HashSet<uint> sent =
        [
            .. result.PacketTrace.Where(packet => packet is { Down: true, Type: MediaType.Media }).Select(packet => packet.Frame),
        ];
        var gaps = new List<(uint Before, uint After)>();
        for (int i = 1; i < result.Presented.Count; i++)
        {
            uint before = result.Presented[i - 1];
            uint after = result.Presented[i];
            for (uint frame = before + 1; frame < after; frame++)
            {
                if (sent.Contains(frame))
                {
                    gaps.Add((before, after));
                    break;
                }
            }
        }
        return gaps;
    }

    private static TracePacket Media(ScenarioResult result, uint frame) =>
        result.PacketTrace.First(packet => packet is { Down: true, Type: MediaType.Media } && packet.Frame == frame);

    // The first packet of every frame sent as a recovery or key frame after the first frame.
    private static List<TracePacket> Answers(ScenarioResult result) =>
        [
            .. result
                .PacketTrace.Where(packet => packet.Down && packet.Frame != 0 && (packet.Key || packet.Recovery))
                .GroupBy(packet => packet.Frame)
                .Select(frame => frame.First()),
        ];

    private static ScenarioResult Minute(LinkProfile link, ulong seed) =>
        new TransportScenario(
            new ScenarioSettings
            {
                Frames = 7200,
                Down = link,
                Up = link,
                Seed = seed,
            }
        ).Run();

    private static string Describe(ScenarioResult result) =>
        $"presented {result.Presented.Count}, unverified {result.Unverified}, {result.Host}, {result.Client}";
}
