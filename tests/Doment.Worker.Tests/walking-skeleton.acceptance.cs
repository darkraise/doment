using System.Diagnostics;
using Doment.Core;
using Doment.Core.Seams;
using Doment.Core.TestStream;
using Doment.Protocol.Media;
using Doment.Simulation;

namespace Doment.Worker.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class WorkerAcceptanceGroup
{
    public const string Name = "WorkerAcceptance";
}

/// <summary>Acceptance tests of the walking skeleton spec for the media ring and the media worker (A13, A14).</summary>
[Collection(WorkerAcceptanceGroup.Name)]
public sealed class WalkingSkeletonAcceptance
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(10);

    private static void Publish(MediaRing ring, uint number, byte fill)
    {
        Assert.True(ring.TryAcquire(out RingSlot slot), $"no free slot for frame {number}");
        slot.Bytes.Fill(fill);
        ring.Publish(in slot, number, 16, first: true, last: true, captureTicks: 0, encodedTicks: 0);
    }

    [Fact]
    public void a14_with_all_eight_slots_unreleased_the_next_frame_is_dropped_and_counted_without_blocking()
    {
        using var ring = new MediaRing(8, 16);
        for (uint i = 0; i < 8; i++)
        {
            Publish(ring, i, (byte)(0xA0 + i));
        }

        var watch = Stopwatch.StartNew();
        bool ninth = ring.TryAcquire(out _);
        bool tenth = ring.TryAcquire(out _);
        watch.Stop();

        Assert.False(ninth);
        Assert.False(tenth);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"the producer blocked for {watch.Elapsed}");
        Assert.Equal(2, ring.Drops);
    }

    [Fact]
    public void a14_leased_but_unreleased_slots_are_not_reused_and_release_frees_exactly_that_slot()
    {
        using var ring = new MediaRing(8, 16);
        for (uint i = 0; i < 8; i++)
        {
            Publish(ring, i, (byte)(0xA0 + i));
        }

        var leases = new List<RingLease>();
        for (int i = 0; i < 8; i++)
        {
            Assert.Equal(RingTake.Lease, ring.Take(Generous, CancellationToken.None, out RingLease lease));
            leases.Add(lease);
        }

        Assert.False(ring.TryAcquire(out _));
        Assert.Equal(1, ring.Drops);

        ring.Release(leases[0]);

        Assert.True(ring.TryAcquire(out RingSlot reused));
        reused.Bytes.Fill(0x11);
        Assert.False(ring.TryAcquire(out _));
        for (int i = 1; i < 8; i++)
        {
            Assert.Equal((uint)i, leases[i].FrameNumber);
            Assert.True(leases[i].Bytes.ToArray().All(b => b == 0xA0 + i), $"slot of frame {i} was overwritten");
        }
    }

    [Fact]
    public void a14_the_consumer_receives_slots_in_publish_order_and_sees_the_end_with_its_reason_after_the_last_slot()
    {
        using var ring = new MediaRing(8, 16);
        uint[] numbers = [4, 9, 10, 31];
        foreach (uint number in numbers)
        {
            Publish(ring, number, (byte)number);
        }

        ring.Complete(EndReason.CaptureStalled);

        foreach (uint number in numbers)
        {
            Assert.Equal(RingTake.Lease, ring.Take(Generous, CancellationToken.None, out RingLease lease));
            Assert.Equal(number, lease.FrameNumber);
            Assert.True(lease.First);
            Assert.True(lease.Last);
            Assert.Equal(16, lease.Bytes.Length);
            Assert.True(lease.Bytes.ToArray().All(b => b == (byte)number));
            ring.Release(lease);
        }

        Assert.Equal(RingTake.End, ring.Take(Generous, CancellationToken.None, out _));
        Assert.Equal(EndReason.CaptureStalled, ring.Ended);
    }

    [Fact]
    public void a14_the_consumer_waits_on_its_own_thread_and_wakes_on_a_publish_and_on_the_end()
    {
        using var ring = new MediaRing(8, 16);
        Assert.Equal(RingTake.Timeout, ring.Take(TimeSpan.FromMilliseconds(50), CancellationToken.None, out _));

        RingTake? first = null;
        uint number = 0;
        RingTake? second = null;
        var consumer = new Thread(() =>
        {
            first = ring.Take(Generous, CancellationToken.None, out RingLease lease);
            number = lease.FrameNumber;
            ring.Release(lease);
            second = ring.Take(Generous, CancellationToken.None, out _);
        })
        {
            IsBackground = true,
        };
        consumer.Start();
        Thread.Sleep(100);

        Publish(ring, 77, 1);
        Thread.Sleep(100);
        ring.Complete(EndReason.Done);

        Assert.True(consumer.Join(TimeSpan.FromSeconds(5)));
        Assert.Equal(RingTake.Lease, first);
        Assert.Equal(77u, number);
        Assert.Equal(RingTake.End, second);
        Assert.Equal(EndReason.Done, ring.Ended);
    }

    [Fact]
    public void a13_a_30_frame_stream_that_loses_the_device_at_frame_10_recreates_the_capture_and_goes_on()
    {
        const int Width = 64;
        const int Height = 64;
        var screen = new SimulatedScreen(SystemClock.Instance, new ScreenFaults(LoseDeviceOnceAt: 10));
        int created = 0;
        using var ring = new MediaRing(8, 4 * 41_666);
        using var worker = new MediaWorker(
            () =>
            {
                Interlocked.Increment(ref created);
                return new SimulatedCapture(screen);
            },
            () => new SimulatedEncoder(screen.Clock, TimeSpan.Zero),
            screen.Clock,
            ring,
            new CaptureFormat(Width, Height, 60),
            30
        );
        Assert.Equal(MediaStartStatus.Ok, worker.Start());

        var numbers = new List<uint>();
        RingTake take;
        while ((take = ring.Take(Generous, CancellationToken.None, out RingLease lease)) == RingTake.Lease)
        {
            Assert.True(lease.First && lease.Last);
            // A key frame at 20,000 kbit/s and 60 fps, or one of the deltas that follow it.
            Assert.Contains(lease.Bytes.Length, new[] { 4 * 41_666, 41_666 });
            Assert.True(
                ReferenceFrames.Verify(lease.FrameNumber, lease.Bytes),
                $"frame {lease.FrameNumber} is not its reference frame"
            );
            numbers.Add(lease.FrameNumber);
            ring.Release(lease);
        }

        Assert.Equal(RingTake.End, take);
        Assert.Equal(EndReason.Done, ring.Ended);
        Assert.Equal(1, worker.Recreations);
        Assert.Equal(2, created);
        Assert.NotEmpty(numbers);
        for (int i = 1; i < numbers.Count; i++)
        {
            Assert.True(numbers[i] > numbers[i - 1], $"frame numbers {string.Join(',', numbers)}");
        }

        Assert.All(numbers, n => Assert.InRange(n, 0u, 29u));
        Assert.Contains(numbers, n => n < 10);
        Assert.Contains(numbers, n => n >= 10);
    }

    [Fact]
    public void a13_over_the_in_process_link_the_same_stream_ends_done_and_counts_one_recreation()
    {
        var screen = new SimulatedScreen(SystemClock.Instance, new ScreenFaults(LoseDeviceOnceAt: 10));
        using var link = new InProcessWorkerLink(
            () => new SimulatedCapture(screen),
            () => new SimulatedEncoder(screen.Clock, TimeSpan.Zero),
            screen.Clock
        );
        Assert.Equal(MediaStartStatus.Ok, link.Start(new CaptureFormat(64, 64, 60), 30, 4 * 41_666));

        var numbers = new List<uint>();
        RingTake take;
        while ((take = link.TakeFrame(Generous, CancellationToken.None, out RingLease lease)) == RingTake.Lease)
        {
            Assert.True(ReferenceFrames.Verify(lease.FrameNumber, lease.Bytes));
            numbers.Add(lease.FrameNumber);
            link.Release(lease);
        }

        Assert.Equal(RingTake.End, take);
        Assert.Equal(EndReason.Done, link.EndReason);
        Assert.Equal(1, link.Recreations);
        Assert.Contains(numbers, n => n >= 10);
    }
}
