using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Doment.Core;
using Doment.Core.Seams;
using Doment.Core.TestStream;
using Doment.Protocol.Media;
using Doment.Simulation;

namespace Doment.Worker.Tests;

/// <summary>
/// Acceptance tests of the measurement harness spec for the media worker and the in-process link (A8, A9). The
/// worker runs on the system clock at 120 frames per second, 64x64.
/// </summary>
[Collection(WorkerAcceptanceGroup.Name)]
public sealed class MeasurementHarnessAcceptance
{
    private const int Width = 64;
    private const int Height = 64;

    // A key frame at 20,000 kbit/s and 120 fps: four deltas of 20,833 bytes.
    private const int FrameBytes = 4 * 20_833;
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(10);
    private static readonly CaptureFormat Format = new(Width, Height, 120);

    // The window counts published frames, but a worker that wakes late (a CPU-throttled runner) skips every frame the
    // capture has passed, so a fixed run can end before the window closes. The test stops once the window closes; the
    // budget only bounds the run (50 s at 120 fps).
    private const uint SteadyWindowFrameBudget = 6000;

    private sealed class RecordingCapture(IFrameCapture inner, List<long> sequences) : IFrameCapture
    {
        public CaptureCapabilities Capabilities => inner.Capabilities;

        public CaptureStatus Start(CaptureFormat format) => inner.Start(format);

        public CaptureStatus WaitFrame(TimeSpan timeout, CancellationToken stop, out CapturedFrame frame)
        {
            CaptureStatus status = inner.WaitFrame(timeout, stop, out frame);
            if (status == CaptureStatus.Ok)
            {
                lock (sequences)
                {
                    sequences.Add(frame.Sequence);
                }
            }

            return status;
        }

        public void Release(in CapturedFrame frame) => inner.Release(in frame);

        public void Stop() => inner.Stop();

        public void Dispose() => inner.Dispose();
    }

    private static List<RingLease> Drain(MediaRing ring, out RingTake final, out List<(uint Number, bool Match)> frames)
    {
        var leases = new List<RingLease>();
        frames = [];
        RingTake take;
        while ((take = ring.Take(Generous, CancellationToken.None, out RingLease lease)) == RingTake.Lease)
        {
            frames.Add((lease.FrameNumber, ReferenceFrames.Verify(lease.FrameNumber, lease.Bytes)));
            leases.Add(lease);
            ring.Release(lease);
        }

        final = take;
        return leases;
    }

    private static int FreeSlots(MediaRing ring)
    {
        int free = 0;
        while (ring.TryAcquire(out _))
        {
            free++;
        }

        return free;
    }

    // ---------------------------------------------------------------------------------------------------------
    // A8

    [Fact]
    public void a8_the_worker_assembly_references_ipixelreadback_nowhere_in_its_metadata()
    {
        string path = typeof(MediaWorker).Assembly.Location;
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        MetadataReader reader = pe.GetMetadataReader();

        var typeRefs = reader.TypeReferences.Select(h => reader.GetString(reader.GetTypeReference(h).Name)).ToList();
        var memberRefs = reader.MemberReferences.Select(h => reader.GetString(reader.GetMemberReference(h).Name)).ToList();
        var typeDefs = reader.TypeDefinitions.Select(h => reader.GetString(reader.GetTypeDefinition(h).Name)).ToList();

        Assert.Contains("MediaWorker", typeDefs);
        Assert.DoesNotContain("IPixelReadback", typeRefs);
        Assert.DoesNotContain("IPixelReadback", typeDefs);
        Assert.DoesNotContain("ReadPixels", memberRefs);
        Assert.DoesNotContain(typeRefs, n => n.Contains("PixelReadback", StringComparison.Ordinal));
    }

    [Fact]
    public void a8_a_capture_without_ipixelreadback_streams_through_the_encoder()
    {
        var screen = new SimulatedScreen(SystemClock.Instance);
        var sequences = new List<long>();
        using var link = new InProcessWorkerLink(
            () => new RecordingCapture(new SimulatedCapture(screen), sequences),
            () => new SimulatedEncoder(screen.Clock, TimeSpan.Zero),
            screen.Clock
        );

        Assert.Equal(MediaStartStatus.Ok, link.Start(Format, 20, FrameBytes));
        int frames = 0;
        RingTake take;
        while ((take = link.TakeFrame(Generous, CancellationToken.None, out RingLease lease)) == RingTake.Lease)
        {
            Assert.True(ReferenceFrames.Verify(lease.FrameNumber, lease.Bytes));
            frames++;
            link.Release(lease);
        }

        Assert.Equal(RingTake.End, take);
        Assert.Equal(EndReason.Done, link.EndReason);
        Assert.True(frames > 0);
    }

    [Theory]
    [InlineData(CodecStatus.Unsupported, MediaStartStatus.Unsupported)]
    [InlineData(CodecStatus.InvalidData, MediaStartStatus.Unsupported)]
    [InlineData(CodecStatus.Unavailable, MediaStartStatus.Unavailable)]
    [InlineData(CodecStatus.DeviceLost, MediaStartStatus.Unavailable)]
    public void a8_an_encoder_whose_start_returns_a_status_gives_that_link_start_status(
        CodecStatus encoderStart,
        MediaStartStatus expected
    )
    {
        var screen = new SimulatedScreen(SystemClock.Instance);
        var faults = new CodecFaults { StartStatus = encoderStart };
        using var link = new InProcessWorkerLink(
            () => new SimulatedCapture(screen),
            () => new SimulatedEncoder(screen.Clock, TimeSpan.Zero, faults),
            screen.Clock
        );

        Assert.Equal(expected, link.Start(Format, 20, FrameBytes));
    }

    [Fact]
    public void a8_an_encoder_that_loses_the_device_once_at_frame_10_is_recreated_and_the_stream_ends_done_with_every_frame_matching()
    {
        var screen = new SimulatedScreen(SystemClock.Instance);
        var faults = new CodecFaults { LoseDeviceOnceAt = 10 };
        int created = 0;
        using var link = new InProcessWorkerLink(
            () => new SimulatedCapture(screen),
            () =>
            {
                bool recreated = Interlocked.Increment(ref created) > 1;
                return new SimulatedEncoder(screen.Clock, TimeSpan.Zero, faults, recreated);
            },
            screen.Clock
        );
        Assert.Equal(MediaStartStatus.Ok, link.Start(Format, 40, FrameBytes));

        var numbers = new List<uint>();
        RingTake take;
        while ((take = link.TakeFrame(Generous, CancellationToken.None, out RingLease lease)) == RingTake.Lease)
        {
            Assert.True(
                ReferenceFrames.Verify(lease.FrameNumber, lease.Bytes),
                $"frame {lease.FrameNumber} does not match the synthetic pattern"
            );
            numbers.Add(lease.FrameNumber);
            link.Release(lease);
        }

        Assert.Equal(RingTake.End, take);
        Assert.Equal(EndReason.Done, link.EndReason);
        Assert.Equal(1, link.Recreations);
        Assert.Equal(2, created);
        Assert.Contains(numbers, n => n < 10);
        Assert.Contains(numbers, n => n >= 10);
        Assert.Equal(1, link.EncodeFailures);
    }

    [Fact]
    public void a8_an_encoder_that_loses_the_device_on_every_call_ends_the_stream_device_lost_after_three()
    {
        var screen = new SimulatedScreen(SystemClock.Instance);
        var faults = new CodecFaults { LoseDeviceAlways = true };
        int created = 0;
        using var link = new InProcessWorkerLink(
            () => new SimulatedCapture(screen),
            () =>
            {
                bool recreated = Interlocked.Increment(ref created) > 1;
                return new SimulatedEncoder(screen.Clock, TimeSpan.Zero, faults, recreated);
            },
            screen.Clock
        );
        Assert.Equal(MediaStartStatus.Ok, link.Start(Format, 60, FrameBytes));

        RingTake take;
        int leases = 0;
        while ((take = link.TakeFrame(Generous, CancellationToken.None, out RingLease lease)) == RingTake.Lease)
        {
            leases++;
            link.Release(lease);
        }

        Assert.Equal(RingTake.End, take);
        Assert.Equal(0, leases);
        Assert.Equal(EndReason.DeviceLost, link.EndReason);
        Assert.Equal(3, link.EncodeFailures);
    }

    [Fact]
    public void a8_a_recreated_encoder_whose_start_is_not_ok_ends_the_stream_device_lost()
    {
        var screen = new SimulatedScreen(SystemClock.Instance);
        var faults = new CodecFaults { LoseDeviceOnceAt = 10, RestartStatus = CodecStatus.Unavailable };
        int created = 0;
        using var link = new InProcessWorkerLink(
            () => new SimulatedCapture(screen),
            () =>
            {
                bool recreated = Interlocked.Increment(ref created) > 1;
                return new SimulatedEncoder(screen.Clock, TimeSpan.Zero, faults, recreated);
            },
            screen.Clock
        );
        Assert.Equal(MediaStartStatus.Ok, link.Start(Format, 60, FrameBytes));

        RingTake take;
        while ((take = link.TakeFrame(Generous, CancellationToken.None, out RingLease lease)) == RingTake.Lease)
        {
            link.Release(lease);
        }

        Assert.Equal(RingTake.End, take);
        Assert.Equal(EndReason.DeviceLost, link.EndReason);
        Assert.Equal(2, created);
    }

    [Fact]
    public void a8_an_encoder_returning_invaliddata_for_100_frames_leaves_the_rings_free_slot_count_as_it_was()
    {
        var screen = new SimulatedScreen(SystemClock.Instance);
        var sequences = new List<long>();
        var faults = new CodecFaults { InvalidDataFrom = 40, InvalidDataTo = 139 };
        using var workerRing = new MediaRing(8, FrameBytes);
        using var worker = new MediaWorker(
            () => new RecordingCapture(new SimulatedCapture(screen), sequences),
            () => new SimulatedEncoder(screen.Clock, TimeSpan.Zero, faults),
            screen.Clock,
            workerRing,
            Format,
            200
        );
        Assert.Equal(MediaStartStatus.Ok, worker.Start());

        Drain(workerRing, out RingTake final, out List<(uint Number, bool Match)> frames);

        Assert.Equal(RingTake.End, final);
        Assert.Equal(EndReason.Done, workerRing.Ended);
        Assert.All(frames, f => Assert.True(f.Match, $"frame {f.Number} does not match the synthetic pattern"));
        long captured;
        lock (sequences)
        {
            captured = sequences.Count(s => s is >= 40 and <= 139);
        }

        // A frame of 40 to 139 the capture skipped is never encoded, so fewer than 100 can fail (spec section 8);
        // MediaWorkerTests.EncoderFailureOutcomes shows exactly 100 on a manual clock.
        Assert.InRange(captured, 1, 100);
        Assert.Equal(captured, worker.EncodeFailures);
        Assert.DoesNotContain(frames, f => f.Number is >= 40 and <= 139);
        Assert.Equal(8, FreeSlots(workerRing));
    }

    // ---------------------------------------------------------------------------------------------------------
    // A9

    [Fact]
    public void a9_every_lease_carries_the_capture_and_encoded_ticks_with_encoded_at_least_capture_plus_processing()
    {
        var screen = new SimulatedScreen(SystemClock.Instance);
        TimeSpan processing = TimeSpan.FromMilliseconds(4);
        long processingTicks = (long)(processing.TotalSeconds * screen.Clock.Frequency);
        using var link = new InProcessWorkerLink(
            () => new SimulatedCapture(screen),
            () => new SimulatedEncoder(screen.Clock, processing),
            screen.Clock
        );
        long startedAt = screen.Clock.Now;
        Assert.Equal(MediaStartStatus.Ok, link.Start(Format, 40, FrameBytes));

        int leases = 0;
        long lastCapture = long.MinValue;
        RingTake take;
        while ((take = link.TakeFrame(Generous, CancellationToken.None, out RingLease lease)) == RingTake.Lease)
        {
            leases++;
            Assert.True(lease.CaptureTicks >= startedAt, $"capture {lease.CaptureTicks} before the start {startedAt}");
            Assert.True(lease.CaptureTicks > lastCapture, "capture ticks do not increase");
            Assert.True(
                lease.EncodedTicks >= lease.CaptureTicks + processingTicks,
                $"frame {lease.FrameNumber}: encoded {lease.EncodedTicks} < capture {lease.CaptureTicks} + {processingTicks}"
            );
            Assert.True(lease.EncodedTicks <= screen.Clock.Now);
            lastCapture = lease.CaptureTicks;
            link.Release(lease);
        }

        Assert.Equal(RingTake.End, take);
        Assert.True(leases > 0);
    }

    // ---------------------------------------------------------------------------------------------------------
    // A13, worker side

    [Fact]
    public void a13_the_media_workers_thread_allocates_nothing_over_1000_frames_after_100_warm_up_frames()
    {
        var screen = new SimulatedScreen(SystemClock.Instance);
        using var ring = new MediaRing(8, FrameBytes);
        using var worker = new MediaWorker(
            () => new SimulatedCapture(screen),
            () => new SimulatedEncoder(screen.Clock, TimeSpan.Zero),
            screen.Clock,
            ring,
            Format,
            SteadyWindowFrameBudget
        );
        Assert.Equal(MediaStartStatus.Ok, worker.Start());

        while (
            worker.SteadyAllocatedBytes is null
            && ring.Take(Generous, CancellationToken.None, out RingLease lease) == RingTake.Lease
        )
        {
            ring.Release(lease);
        }

        worker.Stop();
        Assert.NotNull(worker.SteadyAllocatedBytes);
        Assert.Equal(0, worker.SteadyAllocatedBytes);
    }
}
