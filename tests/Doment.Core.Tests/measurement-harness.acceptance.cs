using Doment.Core.Timing;
using Doment.Protocol.Media;
using Doment.Protocol.Skeleton;

namespace Doment.Core.Tests;

/// <summary>
/// Acceptance tests of the measurement harness spec for the clock offset estimator, the frame timeline and the
/// percentiles (A4, A5, A6). Every expected value is worked out from the spec's definitions, in nanoseconds.
/// </summary>
public sealed class MeasurementHarnessAcceptance
{
    private const long Ms = 1_000_000;
    private const long Second = 1_000_000_000;

    // ---------------------------------------------------------------------------------------------------------
    // A4: ClockOffsetEstimator. offset = host clock - client clock. A probe sent at client time t1 with a one-way
    // delay `up`, a host turnaround `hold` and a return delay `down` has t2 = t1 + up + offset, t3 = t2 + hold,
    // t4 = t1 + up + hold + down (client clock).

    private static void AddProbe(ClockOffsetEstimator estimator, long t1, long offset, long up, long down, long hold = 100_000)
    {
        long t2 = t1 + up + offset;
        long t3 = t2 + hold;
        long t4 = t1 + up + hold + down;
        estimator.Add(t1, t2, t3, t4);
    }

    [Fact]
    public void a4_with_symmetric_delays_the_estimate_equals_the_true_offset_and_the_bound_is_half_the_round_trip()
    {
        const long offset = 5 * Second;
        var estimator = new ClockOffsetEstimator(64);
        Assert.False(estimator.TryEstimate(Second, out _));

        AddProbe(estimator, Second, offset, up: 1 * Ms, down: 1 * Ms, hold: 100_000);

        Assert.True(estimator.TryEstimate(Second + 10 * Ms, out OffsetEstimate estimate));
        Assert.Equal(offset, estimate.OffsetNs);
        Assert.Equal(2 * Ms, estimate.RoundTripNs);
        Assert.Equal(1 * Ms, estimate.BoundNs);
    }

    [Theory]
    [InlineData(3_000_000L, 1_000_000L)]
    [InlineData(1_000_000L, 4_000_000L)]
    [InlineData(2_500_000L, 2_500_000L)]
    public void a4_with_an_up_delay_u_and_a_down_delay_d_the_error_is_u_minus_d_over_2_and_within_the_bound(long u, long d)
    {
        const long offset = -1000 * Second;
        var estimator = new ClockOffsetEstimator(64);
        AddProbe(estimator, 10 * Second, offset, u, d);

        Assert.True(estimator.TryEstimate(10 * Second + 50 * Ms, out OffsetEstimate estimate));
        Assert.Equal((u - d) / 2, estimate.OffsetNs - offset);
        Assert.InRange(Math.Abs(estimate.OffsetNs - offset), 0, estimate.BoundNs);
    }

    [Fact]
    public void a4_the_lowest_round_trip_sample_in_the_window_wins()
    {
        const long offset = 7 * Second;
        var estimator = new ClockOffsetEstimator(64);
        // Round trips 8 ms, 4 ms (the lowest, asymmetric by 2 ms so its offset differs from the true one), 6 ms.
        AddProbe(estimator, 100 * Second, offset, up: 6 * Ms, down: 2 * Ms, hold: 0);
        AddProbe(estimator, 100 * Second + 200 * Ms, offset, up: 3 * Ms, down: 1 * Ms, hold: 0);
        AddProbe(estimator, 100 * Second + 400 * Ms, offset, up: 3 * Ms, down: 3 * Ms, hold: 0);

        Assert.True(estimator.TryEstimate(100 * Second + 500 * Ms, out OffsetEstimate estimate));
        Assert.Equal(4 * Ms, estimate.RoundTripNs);
        Assert.Equal(2 * Ms, estimate.BoundNs);
        Assert.Equal(offset + 1 * Ms, estimate.OffsetNs);
    }

    [Fact]
    public void a4_a_sample_sent_more_than_two_seconds_ago_leaves_the_window()
    {
        const long offset = 3 * Second;
        var estimator = new ClockOffsetEstimator(64);
        // The old sample has the lowest round trip (2 ms) and an error of +0.5 ms; the newer one has 10 ms and no error.
        AddProbe(estimator, 50 * Second, offset, up: 1_500_000, down: 500_000, hold: 0);
        AddProbe(estimator, 51 * Second + 500 * Ms, offset, up: 5 * Ms, down: 5 * Ms, hold: 0);

        Assert.True(estimator.TryEstimate(51 * Second + 900 * Ms, out OffsetEstimate inside));
        Assert.Equal(2 * Ms, inside.RoundTripNs);
        Assert.Equal(offset + 500_000, inside.OffsetNs);

        Assert.True(estimator.TryEstimate(52 * Second + 500 * Ms, out OffsetEstimate outside));
        Assert.Equal(10 * Ms, outside.RoundTripNs);
        Assert.Equal(5 * Ms, outside.BoundNs);
        Assert.Equal(offset, outside.OffsetNs);
    }

    [Fact]
    public void a4_an_offset_drifting_50_parts_per_million_over_600_seconds_is_tracked_within_its_bound_plus_0_2_ms()
    {
        const long start = 1000 * Second;
        var random = new Random(12345);
        var estimator = new ClockOffsetEstimator(64);
        for (long t1 = Second; t1 <= 601 * Second; t1 += 200 * Ms)
        {
            long up = 500_000 + random.NextInt64(0, 2 * Ms);
            long down = 500_000 + random.NextInt64(0, 2 * Ms);
            long hold = 100_000;
            // The offset at a client instant: 50 ppm of the elapsed client time, growing from `start`.
            long OffsetAt(long clientTime) => start + (clientTime - Second) * 50 / 1_000_000;
            long t2 = t1 + up + OffsetAt(t1 + up);
            long t3 = t2 + hold;
            long t4 = t1 + up + hold + down;
            estimator.Add(t1, t2, t3, t4);

            Assert.True(estimator.TryEstimate(t4, out OffsetEstimate estimate));
            long error = Math.Abs(estimate.OffsetNs - OffsetAt(t4));
            Assert.True(
                error <= estimate.BoundNs + 200_000,
                $"at {t4} ns the estimate {estimate.OffsetNs} is {error} ns from {OffsetAt(t4)}, bound {estimate.BoundNs}"
            );
        }
    }

    [Fact]
    public void a4_with_no_answered_probe_there_is_no_estimate()
    {
        var estimator = new ClockOffsetEstimator(64);

        Assert.False(estimator.TryEstimate(0, out _));
        Assert.False(estimator.TryEstimate(1000 * Second, out _));
    }

    [Fact]
    public void a4_when_the_window_empties_the_last_estimate_and_its_bound_stay_in_force_until_a_new_sample_enters()
    {
        const long offset = 11 * Second;
        var estimator = new ClockOffsetEstimator(64);
        AddProbe(estimator, 10 * Second, offset, up: 2 * Ms, down: 1 * Ms, hold: 0);
        Assert.True(estimator.TryEstimate(10 * Second + 100 * Ms, out OffsetEstimate first));

        Assert.True(estimator.TryEstimate(30 * Second, out OffsetEstimate stale));
        Assert.Equal(first.OffsetNs, stale.OffsetNs);
        Assert.Equal(first.BoundNs, stale.BoundNs);
        Assert.True(estimator.TryEstimate(300 * Second, out OffsetEstimate staler));
        Assert.Equal(first.OffsetNs, staler.OffsetNs);
        Assert.Equal(first.BoundNs, staler.BoundNs);

        AddProbe(estimator, 300 * Second, offset + 4 * Ms, up: 1 * Ms, down: 1 * Ms, hold: 0);
        Assert.True(estimator.TryEstimate(300 * Second + 50 * Ms, out OffsetEstimate renewed));
        Assert.Equal(offset + 4 * Ms, renewed.OffsetNs);
        Assert.Equal(1 * Ms, renewed.BoundNs);
    }

    // ---------------------------------------------------------------------------------------------------------
    // A5: FrameTimeline. Deadline D is 33 ms; refreshes sit at 10, 30, 50, 70, 90 ms.

    private const int D = 33;

    private static OffsetEstimate Estimate(long offset = 0, long bound = 100_000) => new(offset, bound, bound * 2);

    // Frame `f`: captured at c, encoded 2 ms later, sent 1 ms after that, received 6 ms after capture, decoded 2 ms
    // after that (host instants in host nanoseconds, the others in client nanoseconds; offset = host - client).
    private static void Arrive(FrameTimeline timeline, uint f, long captureClientNs, OffsetEstimate? estimate, bool timing = true)
    {
        long offset = estimate?.OffsetNs ?? 0;
        if (timing)
        {
            timeline.HostInstants(
                f,
                captureClientNs + offset,
                captureClientNs + 2 * Ms + offset,
                captureClientNs + 3 * Ms + offset
            );
        }

        timeline.Completed(f, captureClientNs + 6 * Ms, estimate);
        timeline.Decoded(f, captureClientNs + 8 * Ms);
    }

    private static FrameRecord Record(TimelineSummary summary, uint frame) => summary.Frames.Single(r => r.Frame == frame);

    [Theory]
    [InlineData(0L, 50L, "onTime")] // due 33 ms; the first refresh at or after it is 50 ms
    [InlineData(0L, 30L, "onTime")] // shown before it is due
    [InlineData(0L, 70L, "late")] // one refresh after the first at or after due
    [InlineData(2L, 50L, "onTime")] // due 35 ms
    [InlineData(2L, 70L, "late")]
    [InlineData(17L, 50L, "onTime")] // due exactly at a refresh instant, 50 ms
    [InlineData(17L, 70L, "late")]
    [InlineData(40L, 90L, "onTime")] // due 73 ms; first refresh at or after it 90 ms
    [InlineData(40L, 110L, "late")]
    [InlineData(60L, 110L, "onTime")] // due 93 ms; first refresh at or after it 110 ms
    [InlineData(60L, 130L, "late")]
    public void a5_a_frame_shown_at_the_first_refresh_at_or_after_capture_plus_d_is_on_time_and_at_a_later_one_is_late(
        long captureMs,
        long shownAtMs,
        string expected
    )
    {
        var timeline = new FrameTimeline(1, D);
        Arrive(timeline, 0, captureMs * Ms, Estimate());
        for (long refresh = 10; refresh < shownAtMs; refresh += 20)
        {
            timeline.Refreshed(refresh * Ms, 0, isNew: false);
        }

        timeline.Refreshed(shownAtMs * Ms, 0, isNew: true);

        TimelineSummary s = timeline.Summarize(null, 1);

        Assert.Equal(expected, Record(s, 0).Class);
        Assert.Equal(1, s.Shown);
        Assert.Equal(expected == "onTime" ? 1 : 0, s.OnTime);
        Assert.Equal(expected == "late" ? 1 : 0, s.Late);
    }

    [Fact]
    public void a5_the_deadline_comes_from_d_and_the_capture_instant_moved_onto_the_client_clock()
    {
        // The host clock is 1000 s ahead; capture 17 ms on the client clock, so due at 50 ms: shown at 50 on time.
        foreach ((long shownAt, string expected) in new[] { (50L, "onTime"), (70L, "late") })
        {
            var timeline = new FrameTimeline(1, D);
            Arrive(timeline, 0, 17 * Ms, Estimate(offset: 1000 * Second));
            for (long refresh = 10; refresh < shownAt; refresh += 20)
            {
                timeline.Refreshed(refresh * Ms, 0, isNew: false);
            }

            timeline.Refreshed(shownAt * Ms, 0, isNew: true);

            Assert.Equal(expected, Record(timeline.Summarize(null, 1), 0).Class);
        }
    }

    [Fact]
    public void a5_a_frame_with_no_timing_is_untimed_and_counts_as_shown_but_in_no_stage()
    {
        var timeline = new FrameTimeline(2, D);
        Arrive(timeline, 0, 0, Estimate());
        Arrive(timeline, 1, 16 * Ms, Estimate(), timing: false);
        timeline.Refreshed(30 * Ms, 0, isNew: true);
        timeline.Refreshed(50 * Ms, 1, isNew: true);

        TimelineSummary s = timeline.Summarize(null, 2);

        Assert.Equal("untimed", Record(s, 1).Class);
        Assert.Equal(1, s.Untimed);
        Assert.Equal(2, s.Shown);
        Assert.Equal(s.Shown, s.OnTime + s.Late + s.Untimed);
        Assert.Equal(1, s.EndToEnd.Count);
        Assert.Equal(1, s.Encode.Count);
    }

    [Fact]
    public void a5_with_no_offset_estimate_in_the_whole_run_every_shown_frame_is_untimed_and_every_stage_count_is_0()
    {
        var timeline = new FrameTimeline(3, D);
        for (uint f = 0; f < 3; f++)
        {
            Arrive(timeline, f, f * 16 * Ms, estimate: null);
            timeline.Refreshed((30 + 20 * f) * Ms, f, isNew: true);
        }

        TimelineSummary s = timeline.Summarize(null, 3);

        Assert.Equal(3, s.Shown);
        Assert.Equal(3, s.Untimed);
        Assert.Equal(0, s.OnTime);
        Assert.Equal(0, s.Late);
        Assert.Null(s.MaxBoundNs);
        Assert.Null(s.FinalEstimate);
        foreach (StageStats stage in new[] { s.Encode, s.Send, s.Receive, s.Decode, s.Present, s.EndToEnd })
        {
            Assert.Equal(0, stage.Count);
            Assert.Null(stage.P50Ns);
            Assert.Null(stage.P99Ns);
            Assert.Null(stage.MinNs);
            Assert.Null(stage.MaxNs);
        }
    }

    [Fact]
    public void a5_frames_superseded_before_a_refresh_or_submitted_at_or_below_the_shown_one_count_as_replaced()
    {
        var timeline = new FrameTimeline(5, D);
        for (uint f = 0; f < 5; f++)
        {
            Arrive(timeline, f, f * 16 * Ms, Estimate());
        }

        // Frame 1 is superseded by frame 2 before a refresh; frame 3 arrives after frame 4 was shown (at or below it).
        timeline.Refreshed(30 * Ms, 0, isNew: true);
        timeline.Refreshed(50 * Ms, 2, isNew: true);
        timeline.Refreshed(70 * Ms, 4, isNew: true);

        TimelineSummary s = timeline.Summarize(new EndCounts(5, 0, 0, EndReason.Done), 5);

        Assert.Equal(3, s.Shown);
        Assert.Equal(2, s.Replaced);
        Assert.Equal("replaced", Record(s, 1).Class);
        Assert.Equal("replaced", Record(s, 3).Class);
        Assert.Equal(2, s.Dropped);
        Assert.Equal(0, s.LostInNetwork);
    }

    [Fact]
    public void a5_duplicated_counts_only_repeats_between_the_first_and_the_last_shown_frame()
    {
        var timeline = new FrameTimeline(3, D);
        for (uint f = 0; f < 3; f++)
        {
            Arrive(timeline, f, f * 16 * Ms, Estimate());
        }

        timeline.Refreshed(10 * Ms, 0, isNew: false); // before the first shown frame: not counted
        timeline.Refreshed(30 * Ms, 0, isNew: true); // first shown frame
        timeline.Refreshed(50 * Ms, 0, isNew: false); // repeat
        timeline.Refreshed(70 * Ms, 1, isNew: true);
        timeline.Refreshed(90 * Ms, 1, isNew: false); // repeat
        timeline.Refreshed(110 * Ms, 2, isNew: true); // last shown frame
        timeline.Refreshed(130 * Ms, 2, isNew: false); // after the last shown frame: not counted
        timeline.Refreshed(150 * Ms, 2, isNew: false);

        TimelineSummary s = timeline.Summarize(null, 3);

        Assert.Equal(2, s.Duplicated);
        Assert.Equal(5, s.Refreshes);
    }

    [Fact]
    public void a5_the_class_counts_sum_to_shown_and_the_drop_counts_sum_to_dropped_which_is_captured_minus_shown()
    {
        var timeline = new FrameTimeline(10, D);
        // 10 frames captured: 8 sent (ring drops 1 and encode failures 1 never left the host), 7 complete at the
        // client (frames 0 to 6; the 8th sent is lost in the network).
        for (uint f = 0; f < 7; f++)
        {
            Arrive(timeline, f, f * 16 * Ms, Estimate(), timing: f != 2);
        }

        timeline.DecodeFailed(3);
        // Frames 0, 1, 2, 5 and 6 are shown; frame 4 completed and decoded but was never shown; frame 3 failed to decode.
        timeline.Refreshed(20 * Ms, 0, isNew: true);
        timeline.Refreshed(40 * Ms, 1, isNew: true);
        timeline.Refreshed(60 * Ms, 2, isNew: true);
        timeline.Refreshed(80 * Ms, 5, isNew: true);
        timeline.Refreshed(100 * Ms, 6, isNew: true);

        TimelineSummary s = timeline.Summarize(new EndCounts(8, 1, 1, EndReason.Done), 10);

        Assert.Equal(10, s.Captured);
        Assert.Equal(5, s.Shown);
        Assert.Equal(s.Shown, s.OnTime + s.Late + s.Untimed);
        Assert.Equal(1, s.RingDrops);
        Assert.Equal(1, s.EncodeFailed);
        Assert.Equal(1, s.LostInNetwork);
        Assert.Equal(1, s.DecodeFailed);
        Assert.Equal(1, s.Replaced);
        Assert.Equal(5, s.Dropped);
        Assert.Equal(s.Captured - s.Shown, s.Dropped);
        Assert.Equal(s.RingDrops + s.EncodeFailed + s.LostInNetwork + s.DecodeFailed + s.Replaced, s.Dropped);
        Assert.Equal(0, s.Skipped);
    }

    [Fact]
    public void a5_each_frames_five_stages_sum_to_its_end_to_end_with_a_non_zero_offset()
    {
        // Host instants carry the host clock: offset 1000 s ahead of the client's.
        OffsetEstimate estimate = Estimate(offset: 1000 * Second);
        long[][] shapes =
        [
            [2 * Ms, 1 * Ms, 4 * Ms, 2 * Ms, 3 * Ms],
            [5 * Ms, 0, 1 * Ms, 7 * Ms, 11 * Ms],
            [1 * Ms, 9 * Ms, 3 * Ms, 1 * Ms, 0],
        ];
        foreach (long[] stage in shapes)
        {
            var timeline = new FrameTimeline(1, D);
            long capture = 500 * Ms;
            long offset = estimate.OffsetNs;
            long encoded = capture + stage[0];
            long sent = encoded + stage[1];
            long received = sent + stage[2];
            long decoded = received + stage[3];
            long presented = decoded + stage[4];
            timeline.HostInstants(0, capture + offset, encoded + offset, sent + offset);
            timeline.Completed(0, received, estimate);
            timeline.Decoded(0, decoded);
            timeline.Refreshed(presented, 0, isNew: true);

            TimelineSummary s = timeline.Summarize(null, 1);

            Assert.Equal(stage[0], s.Encode.P50Ns);
            Assert.Equal(stage[1], s.Send.P50Ns);
            Assert.Equal(stage[2], s.Receive.P50Ns);
            Assert.Equal(stage[3], s.Decode.P50Ns);
            Assert.Equal(stage[4], s.Present.P50Ns);
            Assert.Equal(stage.Sum(), s.EndToEnd.P50Ns);
            Assert.Equal(presented - capture, s.EndToEnd.P50Ns);
            Assert.Equal(1, s.EndToEnd.Count);
        }
    }

    [Fact]
    public void a5_a_timing_before_its_frame_completes_and_a_second_timing_give_the_same_result_as_one_timing_after_it()
    {
        static TimelineSummary Run(int variant)
        {
            var timeline = new FrameTimeline(2, D);
            OffsetEstimate estimate = Estimate(offset: 2 * Second);
            for (uint f = 0; f < 2; f++)
            {
                long capture = f * 16 * Ms;
                long offset = estimate.OffsetNs;
                void Timing(long skew = 0) =>
                    timeline.HostInstants(
                        f,
                        capture + offset + skew,
                        capture + 2 * Ms + offset + skew,
                        capture + 3 * Ms + offset + skew
                    );
                if (variant == 1)
                {
                    Timing();
                }

                timeline.Completed(f, capture + 6 * Ms, estimate);
                timeline.Decoded(f, capture + 8 * Ms);
                if (variant == 0)
                {
                    Timing();
                }

                if (variant == 2)
                {
                    Timing();
                    Timing(skew: 40 * Ms);
                }
            }

            timeline.Refreshed(30 * Ms, 0, isNew: true);
            timeline.Refreshed(50 * Ms, 1, isNew: true);
            return timeline.Summarize(null, 2);
        }

        TimelineSummary after = Run(0);
        foreach (int variant in new[] { 1, 2 })
        {
            TimelineSummary other = Run(variant);
            Assert.Equal(after.Encode, other.Encode);
            Assert.Equal(after.Send, other.Send);
            Assert.Equal(after.Receive, other.Receive);
            Assert.Equal(after.Decode, other.Decode);
            Assert.Equal(after.Present, other.Present);
            Assert.Equal(after.EndToEnd, other.EndToEnd);
            Assert.Equal(after.OnTime, other.OnTime);
            Assert.Equal(after.Late, other.Late);
            Assert.Equal(after.Untimed, other.Untimed);
            Assert.Equal(after.TimingsReceived, other.TimingsReceived);
            Assert.Equal(after.Frames, other.Frames);
        }

        Assert.Equal(2, after.TimingsReceived);
        Assert.Equal(2, after.EndToEnd.Count);
    }

    // ---------------------------------------------------------------------------------------------------------
    // A6: nearest-rank percentiles.

    [Theory]
    [InlineData(0L)]
    [InlineData(42L)]
    [InlineData(-17L)]
    public void a6_for_one_value_p50_and_p99_are_that_value(long value)
    {
        long[] values = [value];

        StageStats stats = Percentiles.Of(values);

        Assert.Equal(1, stats.Count);
        Assert.Equal(value, stats.P50Ns);
        Assert.Equal(value, stats.P99Ns);
        Assert.Equal(value, stats.MinNs);
        Assert.Equal(value, stats.MaxNs);
    }

    [Fact]
    public void a6_for_the_values_1_to_100_p50_is_50_and_p99_is_99()
    {
        var random = new Random(7);
        long[] values = [.. Enumerable.Range(1, 100).Select(v => (long)v).OrderBy(_ => random.Next())];

        StageStats stats = Percentiles.Of(values);

        Assert.Equal(50, stats.P50Ns);
        Assert.Equal(99, stats.P99Ns);
        Assert.Equal(1, stats.MinNs);
        Assert.Equal(100, stats.MaxNs);
    }

    [Fact]
    public void a6_for_the_values_1_to_1000_p50_is_500_and_p99_is_990()
    {
        long[] values = [.. Enumerable.Range(1, 1000).Select(v => (long)v).Reverse()];

        StageStats stats = Percentiles.Of(values);

        Assert.Equal(500, stats.P50Ns);
        Assert.Equal(990, stats.P99Ns);
    }

    [Fact]
    public void a6_negative_values_sort_below_zero()
    {
        // Sorted: -30, -20, -10, 0, 5, 7, 9, 10, 20, 30; p50 index ceil(0.5 * 10) - 1 = 4 -> 5; p99 index 9 -> 30.
        long[] values = [10, -10, 0, 30, -30, 5, 7, -20, 20, 9];

        StageStats stats = Percentiles.Of(values);

        Assert.Equal(-30, stats.MinNs);
        Assert.Equal(30, stats.MaxNs);
        Assert.Equal(5, stats.P50Ns);
        Assert.Equal(30, stats.P99Ns);

        long[] negatives = [-1, -2, -3, -4, -5];
        StageStats all = Percentiles.Of(negatives);
        Assert.Equal(-3, all.P50Ns);
        Assert.Equal(-5, all.MinNs);
        Assert.Equal(-1, all.MaxNs);
        Assert.Equal(-1, all.P99Ns);
    }
}
