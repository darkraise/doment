using System.Diagnostics;
using Doment.Core;
using Doment.Core.Seams;
using Doment.Protocol.Media;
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
        var worker = new MediaWorker(
            () => new SimulatedCapture(screen),
            () => new SimulatedEncoder(screen.Clock, TimeSpan.Zero),
            screen.Clock,
            ring,
            Small,
            30
        );
        Assert.Equal(MediaStartStatus.Ok, worker.Start());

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
        using var worker = new MediaWorker(
            () => new SimulatedCapture(screen),
            () => new SimulatedEncoder(screen.Clock, TimeSpan.Zero),
            screen.Clock,
            ring,
            Small,
            30
        );

        Assert.Equal(MediaStartStatus.Ok, worker.Start());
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
        using var worker = new MediaWorker(
            () => new SimulatedCapture(screen),
            () => new SimulatedEncoder(screen.Clock, TimeSpan.Zero),
            screen.Clock,
            ring,
            Small,
            30
        );

        Assert.Equal(MediaStartStatus.Ok, worker.Start());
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
    public void EndReasons(string fault)
    {
        using var ring = new MediaRing(8, Small.Width * Small.Height * 4);
        switch (fault)
        {
            case "LoseDeviceAlways":
            {
                var screen = new SimulatedScreen(new ManualClock(), new ScreenFaults(LoseDeviceAlways: true));
                using var worker = new MediaWorker(
                    () => new SimulatedCapture(screen),
                    () => new SimulatedEncoder(screen.Clock, TimeSpan.Zero),
                    screen.Clock,
                    ring,
                    Small,
                    30
                );
                Assert.Equal(MediaStartStatus.Ok, worker.Start());
                Assert.Empty(Drain(ring, Small));
                Assert.Equal(EndReason.DeviceLost, ring.Ended);
                Assert.Equal(2, worker.Recreations);
                break;
            }

            case "TimeoutOnly":
            {
                var screen = new SimulatedScreen(SystemClock.Instance, new ScreenFaults(TimeoutOnly: true));
                using var worker = new MediaWorker(
                    () => new SimulatedCapture(screen),
                    () => new SimulatedEncoder(screen.Clock, TimeSpan.Zero),
                    screen.Clock,
                    ring,
                    Small,
                    30
                );
                var watch = Stopwatch.StartNew();
                Assert.Equal(MediaStartStatus.Ok, worker.Start());
                Assert.Empty(Drain(ring, Small));
                long elapsed = watch.ElapsedMilliseconds;
                Assert.Equal(EndReason.CaptureStalled, ring.Ended);
                Assert.InRange(elapsed, 1000, 2000);
                break;
            }

            case "StopMidStream":
            {
                var screen = new SimulatedScreen(SystemClock.Instance);
                using var worker = new MediaWorker(
                    () => new SimulatedCapture(screen),
                    () => new SimulatedEncoder(screen.Clock, TimeSpan.Zero),
                    screen.Clock,
                    ring,
                    Small,
                    600
                );
                Assert.Equal(MediaStartStatus.Ok, worker.Start());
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
                using var worker = new MediaWorker(
                    () => new SimulatedCapture(screen),
                    () => new SimulatedEncoder(screen.Clock, TimeSpan.Zero),
                    screen.Clock,
                    ring,
                    Small,
                    30
                );
                Assert.Equal(MediaStartStatus.Unavailable, worker.Start());
                AssertNothingPublished(ring);
                break;
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(fault), fault, null);
        }
    }

    [Fact]
    public void EncodesIntoSlots()
    {
        var clock = new ManualClock();
        using var ring = new MediaRing(32, Small.Width * Small.Height * 4);
        var screen = new SimulatedScreen(clock);
        using var worker = new MediaWorker(
            () => new SimulatedCapture(screen),
            () => new SimulatedEncoder(clock, TimeSpan.FromMilliseconds(3)),
            clock,
            ring,
            Small,
            30
        );
        long processing = 3 * clock.Frequency / 1000;
        long Due(long sequence) => ((sequence * clock.Frequency) + Small.FramesPerSecond - 1) / Small.FramesPerSecond;

        Assert.Equal(MediaStartStatus.Ok, worker.Start());
        var taken = new List<uint>();
        while (ring.Take(Generous, CancellationToken.None, out var lease) == RingTake.Lease)
        {
            Assert.True(SyntheticPattern.Verify(lease.FrameNumber, Small.Width, Small.Height, lease.Bytes));
            Assert.Equal(Due(lease.FrameNumber), lease.CaptureTicks);
            Assert.True(
                lease.EncodedTicks >= lease.CaptureTicks + processing,
                $"frame {lease.FrameNumber} encoded at {lease.EncodedTicks}, captured at {lease.CaptureTicks}"
            );
            taken.Add(lease.FrameNumber);
            ring.Release(lease);
        }

        Assert.Equal(Enumerable.Range(0, 30).Select(n => (uint)n), taken);
        Assert.Equal(EndReason.Done, ring.Ended);
    }

    [Theory]
    [InlineData(CodecStatus.Unsupported, MediaStartStatus.Unsupported)]
    [InlineData(CodecStatus.InvalidData, MediaStartStatus.Unsupported)]
    [InlineData(CodecStatus.Unavailable, MediaStartStatus.Unavailable)]
    [InlineData(CodecStatus.DeviceLost, MediaStartStatus.Unavailable)]
    public void EncoderStartOutcomes(CodecStatus start, MediaStartStatus expected)
    {
        var screen = new SimulatedScreen(new ManualClock());
        var faults = new CodecFaults { StartStatus = start };
        using var link = new InProcessWorkerLink(
            () => new SimulatedCapture(screen),
            Encoders(screen.Clock, faults),
            screen.Clock
        );

        Assert.Equal(expected, link.Start(Small, 30));
    }

    [Theory]
    [InlineData("LoseDeviceOnce")]
    [InlineData("LoseDeviceAlways")]
    [InlineData("RestartUnavailable")]
    [InlineData("InvalidData")]
    public void EncoderFailureOutcomes(string fault)
    {
        var clock = new ManualClock();
        var screen = new SimulatedScreen(clock);
        CodecFaults faults = fault switch
        {
            "LoseDeviceOnce" => new CodecFaults { LoseDeviceOnceAt = 10 },
            "LoseDeviceAlways" => new CodecFaults { LoseDeviceAlways = true },
            "RestartUnavailable" => new CodecFaults { LoseDeviceOnceAt = 10, RestartStatus = CodecStatus.Unavailable },
            "InvalidData" => new CodecFaults { InvalidDataFrom = 0, InvalidDataTo = 99 },
            _ => throw new ArgumentOutOfRangeException(nameof(fault), fault, null),
        };
        uint frames = fault == "InvalidData" ? 200u : 30u;
        using var ring = new MediaRing(fault == "InvalidData" ? 8 : 32, Small.Width * Small.Height * 4);
        using var worker = new MediaWorker(
            () => new SimulatedCapture(screen),
            Encoders(clock, faults),
            clock,
            ring,
            Small,
            frames
        );

        Assert.Equal(MediaStartStatus.Ok, worker.Start());
        List<uint> taken = Drain(ring, Small);

        switch (fault)
        {
            case "LoseDeviceOnce":
                Assert.Equal(EndReason.Done, ring.Ended);
                Assert.Equal(1, worker.Recreations);
                Assert.Equal(1, worker.EncodeFailures);
                Assert.Equal(Enumerable.Range(0, 30).Where(n => n != 10).Select(n => (uint)n), taken);
                break;
            case "LoseDeviceAlways":
                Assert.Equal(EndReason.DeviceLost, ring.Ended);
                Assert.Equal(3, worker.EncodeFailures);
                Assert.Equal(2, worker.Recreations);
                Assert.Empty(taken);
                break;
            case "RestartUnavailable":
                Assert.Equal(EndReason.DeviceLost, ring.Ended);
                Assert.Equal(1, worker.Recreations);
                Assert.Equal(Enumerable.Range(0, 10).Select(n => (uint)n), taken);
                break;
            default:
                Assert.Equal(EndReason.Done, ring.Ended);
                Assert.Equal(100, worker.EncodeFailures);
                Assert.All(taken, n => Assert.InRange(n, 100u, 199u));
                for (int i = 0; i < 8; i++)
                {
                    Assert.True(ring.TryAcquire(out _), $"slot {i} of 8 after the stream");
                }
                break;
        }
    }

    // An Ok encode resets the encoder's three-in-a-row DeviceLost count, which is kept apart from the capture's.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EncoderLossCountResets(bool captureLossBetween)
    {
        var clock = new ManualClock();
        var screen = captureLossBetween
            ? new SimulatedScreen(clock, new ScreenFaults(LoseDeviceOnceAt: 10))
            : new SimulatedScreen(clock);
        var losses = new HashSet<long>(captureLossBetween ? [9, 11] : [3, 6, 9]);
        int lossCount = losses.Count;
        using var ring = new MediaRing(32, Small.Width * Small.Height * 4);
        using var worker = new MediaWorker(
            () => new SimulatedCapture(screen),
            () => new LosingEncoder(new SimulatedEncoder(clock, TimeSpan.Zero), losses),
            clock,
            ring,
            Small,
            30
        );

        Assert.Equal(MediaStartStatus.Ok, worker.Start());
        List<uint> taken = Drain(ring, Small);

        Assert.Equal(EndReason.Done, ring.Ended);
        Assert.Equal(lossCount, worker.EncodeFailures);
        Assert.Empty(losses);
        if (!captureLossBetween)
        {
            Assert.Equal(3, worker.Recreations);
            Assert.Equal(Enumerable.Range(0, 30).Where(n => n is not (3 or 6 or 9)).Select(n => (uint)n), taken);
        }
    }

    [Fact]
    public void LinkWrapsWorker()
    {
        var unavailable = new SimulatedScreen(new ManualClock(), new ScreenFaults(StartUnavailable: true));
        using (
            var refused = new InProcessWorkerLink(
                () => new SimulatedCapture(unavailable),
                () => new SimulatedEncoder(unavailable.Clock, TimeSpan.Zero),
                unavailable.Clock
            )
        )
        {
            Assert.Equal(MediaStartStatus.Unavailable, refused.Start(Small, 30));
        }

        var screen = new SimulatedScreen(new ManualClock(), new ScreenFaults(LoseDeviceOnceAt: 10));
        using var link = new InProcessWorkerLink(
            () => new SimulatedCapture(screen),
            () => new SimulatedEncoder(screen.Clock, TimeSpan.Zero),
            screen.Clock
        );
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
        using var worker = new MediaWorker(
            () => new SimulatedCapture(screen),
            () => new SimulatedEncoder(screen.Clock, TimeSpan.Zero),
            screen.Clock,
            ring,
            format,
            1500
        );

        Assert.Equal(MediaStartStatus.Ok, worker.Start());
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

    // Returns DeviceLost once for each listed capture sequence; the set is shared, so it outlives a recreated instance.
    private sealed class LosingEncoder(IVideoEncoder inner, HashSet<long> losses) : IVideoEncoder
    {
        public EncoderCapabilities Capabilities => inner.Capabilities;

        public CodecStatus Start(VideoFormat format) => inner.Start(format);

        public CodecStatus Encode(in CapturedFrame frame, Span<byte> destination, out int written)
        {
            if (losses.Remove(frame.Sequence))
            {
                written = 0;
                return CodecStatus.DeviceLost;
            }

            return inner.Encode(frame, destination, out written);
        }

        public void Stop() => inner.Stop();

        public void Dispose() => inner.Dispose();
    }

    // Every encoder after the first is a recreation, so it starts with the faults' restart status.
    private static Func<IVideoEncoder> Encoders(IMonotonicClock clock, CodecFaults faults)
    {
        int created = 0;
        return () => new SimulatedEncoder(clock, TimeSpan.Zero, faults, recreated: created++ > 0);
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
}
