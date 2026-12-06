using System.Diagnostics;
using Doment.Core.Seams;
using Doment.Protocol.Media;
using Doment.Protocol.Skeleton;

namespace Doment.Worker.Tests;

public sealed class MediaRingTests
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(5);

    [Fact]
    public void FullRingDropsWithoutBlocking()
    {
        using var ring = new MediaRing(8, 64);
        for (uint i = 0; i < 8; i++)
        {
            Assert.True(ring.TryAcquire(out var slot));
            ring.Publish(slot, i, 64, true, true, 0, 0);
        }

        var watch = Stopwatch.StartNew();
        bool acquired = ring.TryAcquire(out _);
        long elapsed = watch.ElapsedMilliseconds;

        Assert.False(acquired);
        Assert.True(elapsed < 10, $"TryAcquire took {elapsed} ms");
        Assert.Equal(1, ring.Drops);
    }

    [Fact]
    public void LeasesComeInPublishOrder()
    {
        using var ring = new MediaRing(8, 32);
        // A background producer with a bounded wait, so that a failed assertion below cannot leave it spinning.
        var producer = new Thread(() =>
        {
            var waiting = Stopwatch.StartNew();
            for (uint i = 0; i < 20; i++)
            {
                RingSlot slot;
                while (!ring.TryAcquire(out slot))
                {
                    if (waiting.Elapsed > Generous)
                    {
                        return;
                    }

                    Thread.Sleep(1);
                }

                slot.Bytes.Fill((byte)i);
                ring.Publish(slot, i, (int)i + 1, i % 2 == 0, i % 3 == 0, 0, 0);
            }
        })
        {
            IsBackground = true,
        };
        producer.Start();

        for (uint i = 0; i < 20; i++)
        {
            Assert.Equal(RingTake.Lease, ring.Take(Generous, CancellationToken.None, out var lease));
            Assert.Equal(i, lease.FrameNumber);
            Assert.Equal((int)i + 1, lease.Bytes.Length);
            Assert.True(lease.Bytes.IndexOfAnyExcept((byte)i) < 0, $"frame {i} bytes differ");
            Assert.Equal(i % 2 == 0, lease.First);
            Assert.Equal(i % 3 == 0, lease.Last);
            ring.Release(lease);
        }

        Assert.True(producer.Join(Generous), "the producer did not end");
    }

    [Fact]
    public void RejectsNegativeLengthAndUnboundedTimeout()
    {
        using var ring = new MediaRing(8, 16);
        Assert.True(ring.TryAcquire(out var slot));
        Assert.Throws<ArgumentOutOfRangeException>(() => ring.Publish(slot, 0, -1, true, true, 0, 0));
        foreach (TimeSpan timeout in new[] { Timeout.InfiniteTimeSpan, TimeSpan.FromDays(2), TimeSpan.MaxValue })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => ring.Take(timeout, CancellationToken.None, out _));
        }
    }

    [Fact]
    public void HeldLeaseIsNotHandedOutAgain()
    {
        using var ring = new MediaRing(8, 16);
        Assert.True(ring.TryAcquire(out var first));
        first.Bytes.Fill(0xAB);
        ring.Publish(first, 0, 16, true, true, 0, 0);
        Assert.Equal(RingTake.Lease, ring.Take(Generous, CancellationToken.None, out var held));

        int acquired = 0;
        while (ring.TryAcquire(out var slot))
        {
            slot.Bytes.Clear();
            ring.Publish(slot, (uint)(acquired + 1), 16, true, true, 0, 0);
            acquired++;
        }

        Assert.Equal(7, acquired);
        Assert.True(held.Bytes.IndexOfAnyExcept((byte)0xAB) < 0, "the held lease was overwritten");
        ring.Release(held);
        Assert.True(ring.TryAcquire(out _));
    }

    [Fact]
    public void EndAfterLastSlot()
    {
        using var ring = new MediaRing(8, 8);
        for (uint i = 0; i < 3; i++)
        {
            Assert.True(ring.TryAcquire(out var slot));
            ring.Publish(slot, i, 8, true, true, 0, 0);
        }

        ring.Complete(EndReason.DeviceLost);

        for (uint i = 0; i < 3; i++)
        {
            Assert.Equal(RingTake.Lease, ring.Take(Generous, CancellationToken.None, out var lease));
            Assert.Equal(i, lease.FrameNumber);
            ring.Release(lease);
        }

        Assert.Equal(RingTake.End, ring.Take(Generous, CancellationToken.None, out _));
        Assert.Equal(EndReason.DeviceLost, ring.Ended);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Equal(RingTake.Stopped, ring.Take(Generous, cancelled.Token, out _));
    }

    [Fact]
    public void EmptyRingTimesOut()
    {
        using var ring = new MediaRing(8, 8);
        var watch = Stopwatch.StartNew();

        RingTake take = ring.Take(TimeSpan.FromMilliseconds(50), CancellationToken.None, out _);

        Assert.Equal(RingTake.Timeout, take);
        Assert.True(watch.ElapsedMilliseconds >= 45, $"returned after {watch.ElapsedMilliseconds} ms");
        Assert.Null(ring.Ended);
    }

    [Fact]
    public void FirstWaitingTakeAllocatesNothing()
    {
        using var ring = new MediaRing(8, 8);
        using var stop = new CancellationTokenSource();
        Assert.True(ring.TryAcquire(out var slot));
        ring.Publish(slot, 0, 8, true, true, 0, 0);
        Assert.Equal(RingTake.Lease, ring.Take(Generous, stop.Token, out RingLease lease));
        ring.Release(lease);

        long before = GC.GetAllocatedBytesForCurrentThread();
        RingTake take = ring.Take(TimeSpan.FromMilliseconds(20), stop.Token, out _);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(RingTake.Timeout, take);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void CancelWakesAWaitingTake()
    {
        using var ring = new MediaRing(8, 8);
        using var stop = new CancellationTokenSource();
        var canceller = new Thread(() =>
        {
            Thread.Sleep(50);
            stop.Cancel();
        });
        canceller.Start();
        var watch = Stopwatch.StartNew();

        RingTake take = ring.Take(Generous, stop.Token, out _);

        canceller.Join();
        Assert.Equal(RingTake.Stopped, take);
        Assert.True(watch.ElapsedMilliseconds < 1000, $"returned after {watch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void StressKeepsOrderAndCounts()
    {
        const int Frames = 100_000;
        using var ring = new MediaRing(8, 256);
        Exception? failure = null;
        var producer = new Thread(() =>
        {
            try
            {
                for (uint i = 0; i < Frames; i++)
                {
                    if (ring.TryAcquire(out var slot))
                    {
                        slot.Bytes[0] = (byte)i;
                        ring.Publish(slot, i, 256, true, true, 0, 0);
                    }
                }

                ring.Complete(EndReason.Done);
            }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException)
            {
                failure = e;
                ring.Complete(EndReason.Stopped);
            }
        });
        producer.Start();

        long taken = 0;
        long last = -1;
        RingTake take;
        while ((take = ring.Take(Generous, CancellationToken.None, out var lease)) == RingTake.Lease)
        {
            Assert.True(lease.FrameNumber > last, $"frame {lease.FrameNumber} after {last}");
            Assert.Equal((byte)lease.FrameNumber, lease.Bytes[0]);
            last = lease.FrameNumber;
            taken++;
            ring.Release(lease);
        }

        producer.Join();
        Assert.Null(failure);
        Assert.Equal(RingTake.End, take);
        Assert.Equal(EndReason.Done, ring.Ended);
        Assert.Equal(Frames, taken + ring.Drops);
    }

    [Fact]
    public void LeaseCarriesTicks()
    {
        using var ring = new MediaRing(8, 16);
        Assert.True(ring.TryAcquire(out var slot));
        ring.Publish(slot, 4, 16, true, true, captureTicks: 100, encodedTicks: 250);

        Assert.Equal(RingTake.Lease, ring.Take(Generous, CancellationToken.None, out var lease));

        Assert.Equal(4u, lease.FrameNumber);
        Assert.Equal(100, lease.CaptureTicks);
        Assert.Equal(250, lease.EncodedTicks);
    }

    [Fact]
    public void AbandonReturnsSlot()
    {
        using var ring = new MediaRing(8, 16);
        var slots = new RingSlot[8];
        for (int i = 0; i < 8; i++)
        {
            Assert.True(ring.TryAcquire(out slots[i]));
        }

        ring.Abandon(slots[3]);

        Assert.True(ring.TryAcquire(out var again));
        Assert.Equal(0, ring.Drops);
        for (int i = 0; i < 8; i++)
        {
            if (i != 3)
            {
                ring.Publish(slots[i], (uint)i, 16, true, true, 0, 0);
            }
        }
        ring.Abandon(again);
        var taken = new List<uint>();
        while (ring.Take(TimeSpan.Zero, CancellationToken.None, out var lease) == RingTake.Lease)
        {
            taken.Add(lease.FrameNumber);
            ring.Release(lease);
        }
        Assert.Equal([0u, 1u, 2u, 4u, 5u, 6u, 7u], taken);

        for (int cycle = 0; cycle < 100; cycle++)
        {
            Assert.True(ring.TryAcquire(out var slot));
            ring.Abandon(slot);
        }
        for (int i = 0; i < 8; i++)
        {
            Assert.True(ring.TryAcquire(out _), $"slot {i} of 8 after 100 cycles");
        }
        Assert.Equal(0, ring.Drops);
    }

    [Fact]
    public void OutcomesMergeInFrameOrder()
    {
        using var ring = new MediaRing(8, 64);
        Assert.Throws<ArgumentOutOfRangeException>(() => ring.PublishOutcome(0, TimingOutcome.Sent, 0, 0));

        Assert.True(ring.TryAcquire(out RingSlot first));
        ring.Publish(first, 0, 16, true, true, captureTicks: 100, encodedTicks: 150);
        ring.PublishOutcome(1, TimingOutcome.Skipped, captureTicks: 200, requestNumber: 4);
        ring.PublishOutcome(2, TimingOutcome.EncodeFailed, captureTicks: 300, requestNumber: 4);
        Assert.True(ring.TryAcquire(out RingSlot second));
        ring.Publish(second, 3, 24, true, true, 400, 450, FrameKind.Recovery, reference: 0, requestNumber: 5);
        ring.PublishOutcome(4, TimingOutcome.RingDrop, captureTicks: 500, requestNumber: 5);
        ring.Complete(EndReason.Done);

        Assert.Equal(RingTake.Lease, ring.Take(Generous, CancellationToken.None, out RingLease lease));
        Assert.Equal(
            (0u, FrameKind.Key, 0u, 0u, 16),
            (lease.FrameNumber, lease.Kind, lease.Reference, lease.RequestNumber, lease.Bytes.Length)
        );
        Assert.Null(lease.Outcome);
        ring.Release(lease);

        Assert.Equal(RingTake.Outcome, ring.Take(Generous, CancellationToken.None, out lease));
        Assert.Equal(
            (1u, TimingOutcome.Skipped, 200L, 4u),
            (lease.FrameNumber, lease.Outcome, lease.CaptureTicks, lease.RequestNumber)
        );
        Assert.True(lease.Bytes.IsEmpty);
        // An outcome holds no slot: releasing it, even twice, changes nothing.
        ring.Release(lease);
        ring.Release(lease);

        Assert.Equal(RingTake.Outcome, ring.Take(Generous, CancellationToken.None, out lease));
        Assert.Equal(
            (2u, TimingOutcome.EncodeFailed, 300L, 4u),
            (lease.FrameNumber, lease.Outcome, lease.CaptureTicks, lease.RequestNumber)
        );

        Assert.Equal(RingTake.Lease, ring.Take(Generous, CancellationToken.None, out lease));
        Assert.Equal(
            (3u, FrameKind.Recovery, 0u, 5u, 24),
            (lease.FrameNumber, lease.Kind, lease.Reference, lease.RequestNumber, lease.Bytes.Length)
        );
        ring.Release(lease);

        Assert.Equal(RingTake.Outcome, ring.Take(Generous, CancellationToken.None, out lease));
        Assert.Equal(
            (4u, TimingOutcome.RingDrop, 500L, 5u),
            (lease.FrameNumber, lease.Outcome, lease.CaptureTicks, lease.RequestNumber)
        );
        Assert.Equal(RingTake.End, ring.Take(Generous, CancellationToken.None, out _));
        Assert.Equal(0, ring.Drops);

        // A waiting Take wakes for an outcome, and taking outcomes allocates nothing.
        using var waiting = new MediaRing(8, 64);
        var producer = new Thread(() =>
        {
            Thread.Sleep(50);
            waiting.PublishOutcome(7, TimingOutcome.Skipped, 0, 0);
        });
        producer.Start();
        Assert.Equal(RingTake.Outcome, waiting.Take(Generous, CancellationToken.None, out lease));
        Assert.Equal(7u, lease.FrameNumber);
        producer.Join();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (uint i = 0; i < 1000; i++)
        {
            waiting.PublishOutcome(i, TimingOutcome.RingDrop, i, i);
            waiting.Take(Generous, CancellationToken.None, out lease);
            waiting.Release(lease);
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        // The queue is bounded: a consumer that takes nothing for more than 512 lease-less frames loses the oldest
        // outcomes, and each one lost is counted.
        Assert.Equal(0, waiting.OutcomesLost);
        for (uint i = 0; i < 520; i++)
        {
            waiting.PublishOutcome(i, TimingOutcome.RingDrop, 0, 0);
            Assert.Equal(Math.Max(0, (long)i - 511), waiting.OutcomesLost);
        }
        var kept = new List<uint>();
        while (waiting.Take(TimeSpan.Zero, CancellationToken.None, out lease) == RingTake.Outcome)
        {
            kept.Add(lease.FrameNumber);
        }
        Assert.Equal(Enumerable.Range(8, 512).Select(n => (uint)n), kept);
        Assert.Equal(8, waiting.OutcomesLost);
    }
}
