using System.Diagnostics;
using Doment.Core;
using Doment.Core.Seams;
using Doment.Protocol.Skeleton;
using Doment.Simulation;

namespace Doment.Worker.Tests;

public sealed class MediaWorkerTests
{
    private static readonly CaptureFormat Small = new(64, 64, 60);
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(10);

    [Fact]
    public void StopAfterDisposeIsHarmless()
    {
        using var ring = new MediaRing(8, Small.Width * Small.Height * 4);
        var screen = new SimulatedScreen(new ManualClock());
        var worker = new MediaWorker(() => new SimulatedCapture(screen), ring, Small, 30);
        Assert.Equal(CaptureStatus.Ok, worker.Start());

        worker.Dispose();
        worker.Stop();
        worker.Dispose();

        Assert.NotNull(ring.Ended);
    }

    [Fact]
    public void PublishesRequestedFrames()
    {
        using var ring = new MediaRing(8, Small.Width * Small.Height * 4);
        var screen = new SimulatedScreen(new ManualClock());
        using var worker = new MediaWorker(() => new SimulatedCapture(screen), ring, Small, 30);

        Assert.Equal(CaptureStatus.Ok, worker.Start());
        List<uint> taken = Drain(ring, Small);

        Assert.All(taken, n => Assert.InRange(n, 0u, 29u));
        AssertIncreasing(taken);
        Assert.Equal(30, taken.Count + ring.Drops);
        Assert.Equal(EndReason.Done, ring.Ended);
        Assert.Equal(0, worker.Recreations);
    }

    [Fact]
    public void RecreatesAfterDeviceLost()
    {
        // A ring that holds the whole stream: no frame is dropped, so every number on both sides of the loss arrives.
        using var ring = new MediaRing(32, Small.Width * Small.Height * 4);
        var screen = new SimulatedScreen(new ManualClock(), new ScreenFaults(LoseDeviceOnceAt: 10));
        using var worker = new MediaWorker(() => new SimulatedCapture(screen), ring, Small, 30);

        Assert.Equal(CaptureStatus.Ok, worker.Start());
        List<uint> taken = Drain(ring, Small);

        Assert.Equal(Enumerable.Range(0, 30).Select(n => (uint)n), taken);
        Assert.Equal(0, ring.Drops);
        Assert.Equal(EndReason.Done, ring.Ended);
        Assert.Equal(1, worker.Recreations);
    }

    [Theory]
    [InlineData("LoseDeviceAlways")]
    [InlineData("TimeoutOnly")]
    [InlineData("StopMidStream")]
    [InlineData("StartUnavailable")]
    [InlineData("NoPixelReadback")]
    public void EndReasons(string fault)
    {
        using var ring = new MediaRing(8, Small.Width * Small.Height * 4);
        switch (fault)
        {
            case "LoseDeviceAlways":
            {
                var screen = new SimulatedScreen(new ManualClock(), new ScreenFaults(LoseDeviceAlways: true));
                using var worker = new MediaWorker(() => new SimulatedCapture(screen), ring, Small, 30);
                Assert.Equal(CaptureStatus.Ok, worker.Start());
                Assert.Empty(Drain(ring, Small));
                Assert.Equal(EndReason.DeviceLost, ring.Ended);
                Assert.Equal(2, worker.Recreations);
                break;
            }

            case "TimeoutOnly":
            {
                var screen = new SimulatedScreen(SystemClock.Instance, new ScreenFaults(TimeoutOnly: true));
                using var worker = new MediaWorker(() => new SimulatedCapture(screen), ring, Small, 30);
                var watch = Stopwatch.StartNew();
                Assert.Equal(CaptureStatus.Ok, worker.Start());
                Assert.Empty(Drain(ring, Small));
                long elapsed = watch.ElapsedMilliseconds;
                Assert.Equal(EndReason.CaptureStalled, ring.Ended);
                Assert.InRange(elapsed, 1000, 2000);
                break;
            }

            case "StopMidStream":
            {
                var screen = new SimulatedScreen(SystemClock.Instance);
                using var worker = new MediaWorker(() => new SimulatedCapture(screen), ring, Small, 600);
                Assert.Equal(CaptureStatus.Ok, worker.Start());
                var stopper = new Thread(() =>
                {
                    Thread.Sleep(200);
                    worker.Stop();
                });
                stopper.Start();
                List<uint> taken = Drain(ring, Small);
                stopper.Join();
                AssertIncreasing(taken);
                Assert.InRange(taken.Count, 1, 599);
                Assert.Equal(EndReason.Stopped, ring.Ended);
                break;
            }

            case "StartUnavailable":
            {
                var screen = new SimulatedScreen(new ManualClock(), new ScreenFaults(StartUnavailable: true));
                using var worker = new MediaWorker(() => new SimulatedCapture(screen), ring, Small, 30);
                Assert.Equal(CaptureStatus.Unavailable, worker.Start());
                AssertNothingPublished(ring);
                break;
            }

            case "NoPixelReadback":
            {
                var stub = new NoReadbackCapture();
                using var worker = new MediaWorker(() => stub, ring, Small, 30);
                Assert.Equal(CaptureStatus.Unsupported, worker.Start());
                Assert.True(stub.Disposed);
                Assert.False(stub.Started);
                AssertNothingPublished(ring);
                break;
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(fault), fault, null);
        }
    }

    [Fact]
    public void LinkWrapsWorker()
    {
        var unavailable = new SimulatedScreen(new ManualClock(), new ScreenFaults(StartUnavailable: true));
        using (var refused = new InProcessWorkerLink(() => new SimulatedCapture(unavailable)))
        {
            Assert.Equal(MediaStartStatus.Unavailable, refused.Start(Small, 30));
        }

        var screen = new SimulatedScreen(new ManualClock(), new ScreenFaults(LoseDeviceOnceAt: 10));
        using var link = new InProcessWorkerLink(() => new SimulatedCapture(screen));
        Assert.Equal(MediaStartStatus.Ok, link.Start(Small, 30));

        var held = new List<RingLease>();
        for (int i = 0; i < 8; i++)
        {
            Assert.Equal(RingTake.Lease, link.Take(Generous, CancellationToken.None, out var lease));
            Assert.True(SyntheticPattern.Verify(lease.FrameNumber, Small.Width, Small.Height, lease.Bytes));
            held.Add(lease);
        }

        Assert.Null(link.EndReason);
        Assert.Equal(RingTake.End, link.Take(Generous, CancellationToken.None, out _));
        Assert.Equal(EndReason.Done, link.EndReason);
        Assert.True(link.RingDrops >= 1, $"ring drops {link.RingDrops}");
        Assert.Equal(30 - 8, link.RingDrops);
        Assert.Equal(1, link.Recreations);
        foreach (RingLease lease in held)
        {
            link.Release(lease);
        }

        link.Stop();
    }

    [Fact]
    public void WorkerLoopDoesNotAllocate()
    {
        var format = new CaptureFormat(64, 64, 120);
        using var ring = new MediaRing(8, format.Width * format.Height * 4);
        var screen = new SimulatedScreen(SystemClock.Instance);
        using var worker = new MediaWorker(() => new SimulatedCapture(screen), ring, format, 1500);

        Assert.Equal(CaptureStatus.Ok, worker.Start());
        var deadline = Stopwatch.StartNew();
        while (worker.SteadyAllocatedBytes is null && deadline.Elapsed < TimeSpan.FromSeconds(30))
        {
            RingTake take = ring.Take(Generous, CancellationToken.None, out var lease);
            if (take != RingTake.Lease)
            {
                break;
            }

            ring.Release(lease);
        }

        worker.Stop();
        Assert.Equal(0, worker.SteadyAllocatedBytes);
    }

    private static List<uint> Drain(MediaRing ring, CaptureFormat format)
    {
        var taken = new List<uint>();
        RingTake take;
        while ((take = ring.Take(Generous, CancellationToken.None, out var lease)) == RingTake.Lease)
        {
            Assert.True(lease.First);
            Assert.True(lease.Last);
            Assert.True(
                SyntheticPattern.Verify(lease.FrameNumber, format.Width, format.Height, lease.Bytes),
                $"frame {lease.FrameNumber} differs from the pattern"
            );
            taken.Add(lease.FrameNumber);
            ring.Release(lease);
        }

        Assert.Equal(RingTake.End, take);
        return taken;
    }

    private static void AssertIncreasing(List<uint> numbers)
    {
        for (int i = 1; i < numbers.Count; i++)
        {
            Assert.True(numbers[i] > numbers[i - 1], $"frame {numbers[i]} after {numbers[i - 1]}");
        }
    }

    private static void AssertNothingPublished(MediaRing ring)
    {
        Assert.Equal(RingTake.Timeout, ring.Take(TimeSpan.FromMilliseconds(50), CancellationToken.None, out _));
        Assert.Null(ring.Ended);
        Assert.Equal(0, ring.Drops);
    }

    private sealed class NoReadbackCapture : IFrameCapture
    {
        public bool Started { get; private set; }

        public bool Disposed { get; private set; }

        public CaptureCapabilities Capabilities { get; } = new(256, 256, 120);

        public CaptureStatus Start(CaptureFormat format)
        {
            Started = true;
            return CaptureStatus.Ok;
        }

        public CaptureStatus WaitFrame(TimeSpan timeout, CancellationToken stop, out CapturedFrame frame)
        {
            frame = default;
            return CaptureStatus.Stopped;
        }

        public void Release(in CapturedFrame frame) { }

        public void Stop() { }

        public void Dispose() => Disposed = true;
    }
}
