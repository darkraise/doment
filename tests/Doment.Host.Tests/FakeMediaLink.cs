using Doment.Core.Seams;
using Doment.Protocol.Media;
using Doment.Protocol.Skeleton;
using Doment.Simulation;
using Doment.Worker;

namespace Doment.Host.Tests;

// A link that answers Start with a scripted status, publishes `publish` pattern frames at the format's rate, then
// ends the stream with a scripted reason.
internal sealed class FakeMediaLink(
    MediaStartStatus start = MediaStartStatus.Ok,
    uint publish = 5,
    EndReason end = EndReason.Done,
    bool stopThrows = false
) : IMediaLink
{
    private MediaRing? _ring;
    private Thread? _producer;
    private volatile bool _stopped;
    private EndReason? _endReason;

    public bool Disposed { get; private set; }

    public bool StopCalled { get; private set; }

    public EndReason? EndReason => _endReason;

    public long RingDrops => _ring?.Drops ?? 0;

    public int Recreations => 0;

    public long EncodeFailures { get; set; }

    public static long CaptureTicksOf(uint frame) => 1_000_000 + frame * 10_000L;

    public static long EncodedTicksOf(uint frame) => CaptureTicksOf(frame) + 3_000;

    public List<EncoderRequest> Requests { get; } = [];

    public void Request(in EncoderRequest request)
    {
        lock (Requests)
        {
            Requests.Add(request);
        }
    }

    public MediaStartStatus Start(CaptureFormat format, uint frames, int slotBytes)
    {
        if (start != MediaStartStatus.Ok)
        {
            return start;
        }

        var ring = new MediaRing(8, slotBytes);
        _ring = ring;
        _producer = new Thread(() =>
        {
            for (uint i = 0; i < publish && !_stopped; i++)
            {
                Thread.Sleep(1000 / format.FramesPerSecond);
                if (ring.TryAcquire(out RingSlot slot))
                {
                    SyntheticPattern.Fill(i, format.Width, format.Height, slot.Bytes);
                    ring.Publish(slot, i, format.Width * format.Height * 4, true, true, CaptureTicksOf(i), EncodedTicksOf(i));
                }
            }

            ring.Complete(_stopped ? Protocol.Media.EndReason.Stopped : end);
        })
        {
            IsBackground = true,
        };
        _producer.Start();
        return MediaStartStatus.Ok;
    }

    public RingTake Take(TimeSpan timeout, CancellationToken stop, out RingLease lease)
    {
        RingTake take = _ring!.Take(timeout, stop, out lease);
        if (take == RingTake.End)
        {
            _endReason = _ring.Ended;
        }

        return take;
    }

    public void Release(in RingLease lease) => _ring!.Release(lease);

    public void Stop()
    {
        StopCalled = true;
        StopProducer();
        if (stopThrows)
        {
            throw new InvalidOperationException("scripted Stop failure");
        }
    }

    public void Dispose()
    {
        StopProducer();
        Disposed = true;
        _ring?.Dispose();
    }

    private void StopProducer()
    {
        _stopped = true;
        _producer?.Join();
    }
}
