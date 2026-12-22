using System.Diagnostics;
using Doment.Core;
using Doment.Core.Seams;
using Doment.Core.TestStream;
using Doment.Protocol.Media;
using Doment.Simulation;

namespace Doment.Worker.Tests;

public sealed class MediaWorkerTests
{
    // A key frame at 20,000 kbit/s and 60 fps: four deltas of 41,666 bytes.
    private const int SmallBytes = 4 * 41_666;
    private static readonly CaptureFormat Small = new(64, 64, 60);
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(10);

    [Fact]
    public void StopAfterDisposeIsHarmless()
    {
        using var ring = new MediaRing(8, SmallBytes);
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
        using var ring = new MediaRing(8, SmallBytes);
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
        using var ring = new MediaRing(32, SmallBytes);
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
    [InlineData("WaitThrows")]
    [InlineData("EncodeThrows")]
    [InlineData("RestartThrows")]
    [InlineData("CaptureDisposeThrows")]
    [InlineData("EncoderDisposeThrows")]
    public void EndReasons(string fault)
    {
        using var ring = new MediaRing(8, SmallBytes);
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

            case "WaitThrows":
            case "EncodeThrows":
            case "RestartThrows":
            case "CaptureDisposeThrows":
            case "EncoderDisposeThrows":
            {
                (string member, int call, int frames) = fault switch
                {
                    "WaitThrows" => ("capture.WaitFrame", 6, 5),
                    "EncodeThrows" => ("encoder.Encode", 6, 5),
                    "RestartThrows" => ("capture.Start", 2, 3),
                    "CaptureDisposeThrows" => ("capture.Dispose", 1, 8),
                    _ => ("encoder.Dispose", 1, 8),
                };
                var seams = new ThrowingSeams(member, call);
                ScreenFaults? faults = fault == "RestartThrows" ? new ScreenFaults(LoseDeviceOnceAt: 3) : null;
                var screen = new SimulatedScreen(new ManualClock(), faults);
                using var worker = new MediaWorker(
                    () => seams.Capture(new SimulatedCapture(screen)),
                    () => seams.Encoder(new SimulatedEncoder(screen.Clock, TimeSpan.Zero)),
                    screen.Clock,
                    ring,
                    Small,
                    8
                );
                Assert.Equal(MediaStartStatus.Ok, worker.Start());
                Assert.Equal(Enumerable.Range(0, frames).Select(n => (uint)n), Drain(ring, Small));
                Assert.Equal(EndReason.Failed, ring.Ended);
                Assert.Contains("scripted " + member, worker.Failure, StringComparison.Ordinal);
                Assert.Equal(0, seams.Undisposed);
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
        using var ring = new MediaRing(32, SmallBytes);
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
            Assert.True(ReferenceFrames.Verify(lease.FrameNumber, lease.Bytes));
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

        Assert.Equal(expected, link.Start(Small, 30, SmallBytes));
    }

    [Theory]
    [InlineData("capture.Create")]
    [InlineData("capture.Start")]
    [InlineData("encoder.Create")]
    [InlineData("encoder.Start")]
    [InlineData("capture.Dispose")]
    public void ThrowingStartIsUnavailable(string member)
    {
        var seams = new ThrowingSeams(member);
        var screen = new SimulatedScreen(new ManualClock());
        // Only a start that is refused disposes the capture.
        CodecFaults? faults = member == "capture.Dispose" ? new CodecFaults { StartStatus = CodecStatus.Unavailable } : null;
        using var link = new InProcessWorkerLink(
            () => seams.Capture(new SimulatedCapture(screen)),
            () => seams.Encoder(new SimulatedEncoder(screen.Clock, TimeSpan.Zero, faults)),
            screen.Clock
        );

        Assert.Equal(MediaStartStatus.Unavailable, link.Start(Small, 30, SmallBytes));
        Assert.Contains("scripted " + member, link.Failure, StringComparison.Ordinal);
        Assert.Equal(0, seams.Undisposed);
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
        using var ring = new MediaRing(fault == "InvalidData" ? 8 : 32, SmallBytes);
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
        using var ring = new MediaRing(32, SmallBytes);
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
            Assert.Equal(MediaStartStatus.Unavailable, refused.Start(Small, 30, SmallBytes));
        }

        var screen = new SimulatedScreen(new ManualClock(), new ScreenFaults(LoseDeviceOnceAt: 10));
        using var link = new InProcessWorkerLink(
            () => new SimulatedCapture(screen),
            () => new SimulatedEncoder(screen.Clock, TimeSpan.Zero),
            screen.Clock
        );
        Assert.Equal(MediaStartStatus.Ok, link.Start(Small, 30, SmallBytes));

        var held = new List<RingLease>();
        for (int i = 0; i < 8; i++)
        {
            Assert.Equal(RingTake.Lease, link.Take(Generous, CancellationToken.None, out var lease));
            Assert.True(ReferenceFrames.Verify(lease.FrameNumber, lease.Bytes));
            held.Add(lease);
        }

        Assert.Null(link.EndReason);
        // The link's worker always has encoder requests, so each frame the full ring dropped is an outcome.
        int dropped = 0;
        RingTake take;
        while ((take = link.Take(Generous, CancellationToken.None, out RingLease outcome)) == RingTake.Outcome)
        {
            Assert.Equal(TimingOutcome.RingDrop, outcome.Outcome);
            dropped++;
        }

        Assert.Equal(RingTake.End, take);
        Assert.Equal(30 - 8, dropped);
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
        using var ring = new MediaRing(8, 4 * 20_833);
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

    [Fact]
    public void OutcomesInFrameOrder()
    {
        // 20,000 kbit/s at 60 frames per second: deltas of 41,666 bytes, key frames four times that.
        const int Delta = 41_666;
        using var ring = new MediaRing(8, 4 * Delta);
        var screen = new SimulatedScreen(new ManualClock());
        var requests = new EncoderRequests();
        using var capture = new GatedCapture(new SimulatedCapture(screen));
        using var worker = new MediaWorker(
            () => capture,
            () => new FailingEncoder(new ReferenceEncoder(screen.Clock, TimeSpan.Zero), 20),
            screen.Clock,
            ring,
            Small,
            41,
            requests
        );
        Assert.Equal(MediaStartStatus.Ok, worker.Start());

        var taken = new List<Taken>();
        for (uint frame = 0; frame <= 40; frame++)
        {
            if (frame == 10)
            {
                requests.Merge(new EncoderRequest(1, null, 2, null, false));
            }
            else if (frame == 25)
            {
                requests.Merge(new EncoderRequest(2, 8000, null, null, false));
            }

            capture.Step();
            // The consumer stops taking from frame 22: eight leases fill the ring and frames 30 to 32 find it full.
            if (frame is < 22 or >= 32)
            {
                Take(ring, taken, frame is 32 ? 11 : 1);
            }
        }

        Assert.Equal(RingTake.End, ring.Take(Generous, CancellationToken.None, out _));
        Assert.Equal(EndReason.Done, ring.Ended);
        Assert.Equal(3, ring.Drops);
        Assert.Equal(1, worker.EncodeFailures);
        Assert.Equal(Enumerable.Range(0, 41).Select(n => (uint)n), taken.Select(t => t.Frame));
        uint previous = 0;
        foreach (Taken item in taken)
        {
            Assert.Equal(capture.TimestampOf(item.Frame), item.CaptureTicks);
            Assert.Equal(
                item.Frame < 10 ? 0u
                    : item.Frame < 25 ? 1u
                    : 2u,
                item.RequestNumber
            );
            TimingOutcome? outcome = item.Frame switch
            {
                10 or 11 => TimingOutcome.Skipped,
                20 => TimingOutcome.EncodeFailed,
                >= 30 and <= 32 => TimingOutcome.RingDrop,
                _ => null,
            };
            Assert.Equal(outcome, item.Outcome);
            Assert.Equal(outcome is null ? RingTake.Lease : RingTake.Outcome, item.Take);
            if (outcome is not null)
            {
                Assert.Equal(0, item.Length);
                continue;
            }

            // A delta references the previous encoded frame, whatever was skipped, failed or dropped between.
            Assert.Equal(item.Frame == 0 ? FrameKind.Key : FrameKind.Delta, item.Kind);
            Assert.Equal(previous, item.Reference);
            Assert.Equal(
                item.Frame == 0 ? 4 * Delta
                    : item.Frame < 25 ? Delta
                    : 16_666,
                item.Length
            );
            Assert.True(item.Verified);
            previous = item.Frame;
        }
    }

    [Fact]
    public void LeasesCarryKind()
    {
        using (var ring = new MediaRing(8, 4 * 41_666))
        {
            var screen = new SimulatedScreen(new ManualClock());
            var requests = new EncoderRequests();
            using var capture = new GatedCapture(new SimulatedCapture(screen));
            using var worker = new MediaWorker(
                () => capture,
                () => new ReferenceEncoder(screen.Clock, TimeSpan.Zero),
                screen.Clock,
                ring,
                Small,
                8,
                requests
            );
            Assert.Equal(MediaStartStatus.Ok, worker.Start());

            var taken = new List<Taken>();
            for (uint frame = 0; frame <= 7; frame++)
            {
                if (frame == 5)
                {
                    requests.Merge(new EncoderRequest(3, null, null, null, true));
                }

                capture.Step();
                Take(ring, taken, 1);
            }

            Assert.Equal(RingTake.End, ring.Take(Generous, CancellationToken.None, out _));
            Assert.All(taken, t => Assert.Equal(RingTake.Lease, t.Take));
            Assert.Equal(
                new[]
                {
                    (FrameKind.Key, 0u, 0u),
                    (FrameKind.Delta, 0u, 0u),
                    (FrameKind.Delta, 1u, 0u),
                    (FrameKind.Delta, 2u, 0u),
                    (FrameKind.Delta, 3u, 0u),
                    (FrameKind.Key, 5u, 3u),
                    (FrameKind.Delta, 5u, 3u),
                    (FrameKind.Delta, 6u, 3u),
                },
                taken.Select(t => (t.Kind, t.Reference, t.RequestNumber))
            );
            // The key frame used the request.
            Assert.False(requests.Directive(out _).KeyFrame);
        }

        // An encoder that takes no directive reports no kind: every lease is a key frame referencing itself.
        using var plainRing = new MediaRing(8, SmallBytes);
        var plainScreen = new SimulatedScreen(new ManualClock());
        using var plainCapture = new GatedCapture(new SimulatedCapture(plainScreen));
        using var plain = new MediaWorker(
            () => plainCapture,
            () => new LosingEncoder(new SimulatedEncoder(plainScreen.Clock, TimeSpan.Zero), []),
            plainScreen.Clock,
            plainRing,
            Small,
            4,
            new EncoderRequests()
        );
        Assert.Equal(MediaStartStatus.Ok, plain.Start());
        var plainTaken = new List<Taken>();
        for (uint frame = 0; frame <= 3; frame++)
        {
            plainCapture.Step();
            Take(plainRing, plainTaken, 1);
        }

        Assert.Equal(
            Enumerable.Range(0, 4).Select(n => (RingTake.Lease, FrameKind.Key, (uint)n, (uint)n)),
            plainTaken.Select(t => (t.Take, t.Kind, t.Frame, t.Reference))
        );
    }

    [Fact]
    public void LinkPassesRequests()
    {
        // A key frame at 20,000 kbit/s and 120 frames per second is 4 × 20,833 bytes, more than 64 × 64 × 4.
        const int Delta = 20_833;
        var format = new CaptureFormat(64, 64, 120);
        var screen = new SimulatedScreen(new ManualClock());
        using var capture = new GatedCapture(new SimulatedCapture(screen));
        using var link = new InProcessWorkerLink(
            () => capture,
            () => new ReferenceEncoder(screen.Clock, TimeSpan.Zero),
            screen.Clock
        );
        Assert.Equal(MediaStartStatus.Ok, link.Start(format, 6, 4 * Delta));

        var taken = new List<(FrameKind Kind, int Length, uint RequestNumber, bool Verified)>();
        for (uint frame = 0; frame <= 5; frame++)
        {
            if (frame == 2)
            {
                link.Request(new EncoderRequest(1, 8000, null, null, false));
            }
            else if (frame == 4)
            {
                link.Request(new EncoderRequest(2, null, null, null, true));
            }

            capture.Step();
            Assert.Equal(RingTake.Lease, link.Take(Generous, CancellationToken.None, out RingLease lease));
            Assert.Equal(frame, lease.FrameNumber);
            taken.Add(
                (lease.Kind, lease.Bytes.Length, lease.RequestNumber, ReferenceFrames.Verify(lease.FrameNumber, lease.Bytes))
            );
            link.Release(lease);
        }

        Assert.Equal(RingTake.End, link.Take(Generous, CancellationToken.None, out _));
        Assert.Equal(EndReason.Done, link.EndReason);
        Assert.Equal(
            new[]
            {
                (FrameKind.Key, 4 * Delta, 0u, true),
                (FrameKind.Delta, Delta, 0u, true),
                (FrameKind.Delta, 8333, 1u, true),
                (FrameKind.Delta, 8333, 1u, true),
                (FrameKind.Key, 4 * 8333, 2u, true),
                (FrameKind.Delta, 8333, 2u, true),
            },
            taken
        );
    }

    private readonly record struct Taken(
        RingTake Take,
        uint Frame,
        FrameKind Kind,
        uint Reference,
        uint RequestNumber,
        TimingOutcome? Outcome,
        long CaptureTicks,
        int Length,
        bool Verified
    );

    private static void Take(MediaRing ring, List<Taken> taken, int count)
    {
        for (int i = 0; i < count; i++)
        {
            RingTake take = ring.Take(Generous, CancellationToken.None, out RingLease lease);
            Assert.True(take is RingTake.Lease or RingTake.Outcome, $"take {taken.Count} was {take}");
            taken.Add(
                new Taken(
                    take,
                    lease.FrameNumber,
                    lease.Kind,
                    lease.Reference,
                    lease.RequestNumber,
                    lease.Outcome,
                    lease.CaptureTicks,
                    lease.Bytes.Length,
                    ReferenceFrames.Verify(lease.FrameNumber, lease.Bytes)
                )
            );
            ring.Release(lease);
        }
    }

    // Hands the worker one frame per Step and returns from Step once the worker has finished with that frame.
    private sealed class GatedCapture(IFrameCapture inner) : IFrameCapture
    {
        private readonly SemaphoreSlim _allowed = new(0);
        private readonly SemaphoreSlim _finished = new(0);
        private readonly long[] _timestamps = new long[64];

        public CaptureCapabilities Capabilities => inner.Capabilities;

        public long TimestampOf(uint frame) => Volatile.Read(ref _timestamps[frame]);

        public void Step()
        {
            _allowed.Release();
            Assert.True(_finished.Wait(Generous), "the worker did not finish the frame");
        }

        public CaptureStatus Start(CaptureFormat format) => inner.Start(format);

        public CaptureStatus WaitFrame(TimeSpan timeout, CancellationToken stop, out CapturedFrame frame)
        {
            frame = default;
            try
            {
                _allowed.Wait(stop);
            }
            catch (OperationCanceledException)
            {
                return CaptureStatus.Stopped;
            }

            CaptureStatus status = inner.WaitFrame(timeout, stop, out frame);
            if (status == CaptureStatus.Ok)
            {
                Volatile.Write(ref _timestamps[frame.Sequence], frame.Timestamp);
            }

            return status;
        }

        public void Release(in CapturedFrame frame)
        {
            inner.Release(frame);
            _finished.Release();
        }

        public void Stop() => inner.Stop();

        public void Dispose()
        {
            inner.Dispose();
        }
    }

    private sealed class FailingEncoder(ReferenceEncoder inner, long failing) : IRequestEncoder
    {
        public EncoderCapabilities Capabilities => inner.Capabilities;

        public CodecStatus Start(VideoFormat format) => inner.Start(format);

        public CodecStatus Encode(in CapturedFrame frame, Span<byte> destination, out int written)
        {
            written = 0;
            return frame.Sequence == failing ? CodecStatus.InvalidData : inner.Encode(frame, destination, out written);
        }

        public CodecStatus Encode(
            in CapturedFrame frame,
            in FrameDirective directive,
            Span<byte> destination,
            out EncodedFrame encoded
        )
        {
            encoded = default;
            return frame.Sequence == failing ? CodecStatus.InvalidData : inner.Encode(frame, directive, destination, out encoded);
        }

        public void Stop() => inner.Stop();

        public void Dispose() => inner.Dispose();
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

    // Wraps captures and encoders so that one member throws, on its `call`th call over all the instances.
    private sealed class ThrowingSeams(string member, int call = 1)
    {
        private readonly HashSet<object> _undisposed = [];
        private int _calls;

        public int Undisposed => _undisposed.Count;

        public IFrameCapture Capture(IFrameCapture inner)
        {
            Called("capture.Create");
            var capture = new ThrowingCapture(inner, this);
            _undisposed.Add(capture);
            return capture;
        }

        public IVideoEncoder Encoder(IVideoEncoder inner)
        {
            Called("encoder.Create");
            var encoder = new ThrowingEncoder(inner, this);
            _undisposed.Add(encoder);
            return encoder;
        }

        private void Called(string name)
        {
            if (name == member && ++_calls == call)
            {
                throw new InvalidOperationException("scripted " + member);
            }
        }

        private sealed class ThrowingCapture(IFrameCapture inner, ThrowingSeams seams) : IFrameCapture
        {
            public CaptureCapabilities Capabilities => inner.Capabilities;

            public CaptureStatus Start(CaptureFormat format)
            {
                seams.Called("capture.Start");
                return inner.Start(format);
            }

            public CaptureStatus WaitFrame(TimeSpan timeout, CancellationToken stop, out CapturedFrame frame)
            {
                seams.Called("capture.WaitFrame");
                return inner.WaitFrame(timeout, stop, out frame);
            }

            public void Release(in CapturedFrame frame) => inner.Release(frame);

            public void Stop() => inner.Stop();

            public void Dispose()
            {
                seams._undisposed.Remove(this);
                inner.Dispose();
                seams.Called("capture.Dispose");
            }
        }

        private sealed class ThrowingEncoder(IVideoEncoder inner, ThrowingSeams seams) : IVideoEncoder
        {
            public EncoderCapabilities Capabilities => inner.Capabilities;

            public CodecStatus Start(VideoFormat format)
            {
                seams.Called("encoder.Start");
                return inner.Start(format);
            }

            public CodecStatus Encode(in CapturedFrame frame, Span<byte> destination, out int written)
            {
                seams.Called("encoder.Encode");
                return inner.Encode(frame, destination, out written);
            }

            public void Stop() => inner.Stop();

            public void Dispose()
            {
                seams._undisposed.Remove(this);
                inner.Dispose();
                seams.Called("encoder.Dispose");
            }
        }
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
                ReferenceFrames.Verify(lease.FrameNumber, lease.Bytes),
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
