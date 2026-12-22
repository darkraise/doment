using Doment.Core;
using Doment.Core.Seams;
using Doment.Protocol.Media;

namespace Doment.Worker;

public sealed class InProcessWorkerLink(Func<IFrameCapture> captures, Func<IVideoEncoder> encoders, IMonotonicClock clock)
    : IMediaLink
{
    private const int Slots = 8;

    private readonly EncoderRequests _requests = new();
    private MediaRing? _ring;
    private MediaWorker? _worker;
    private EndReason? _endReason;

    public EndReason? EndReason => _endReason;

    public long RingDrops => _ring?.Drops ?? 0;

    public int Recreations => _worker?.Recreations ?? 0;

    public long EncodeFailures => _worker?.EncodeFailures ?? 0;

    public string? Failure => _worker?.Failure;

    public MediaStartStatus Start(CaptureFormat format, uint frames, int slotBytes)
    {
        if (_ring is not null)
        {
            throw new InvalidOperationException("the link was already started");
        }

        _ring = new MediaRing(Slots, slotBytes);
        _worker = new MediaWorker(captures, encoders, clock, _ring, format, frames, _requests);
        return _worker.Start();
    }

    public void Request(in EncoderRequest request) => _requests.Merge(request);

    public RingTake Take(TimeSpan timeout, CancellationToken stop, out RingLease lease)
    {
        MediaRing ring = _ring ?? throw new InvalidOperationException("the link was not started");
        RingTake take = ring.Take(timeout, stop, out lease);
        if (take == RingTake.End)
        {
            _endReason = ring.Ended;
        }

        return take;
    }

    public void Release(in RingLease lease) =>
        (_ring ?? throw new InvalidOperationException("the link was not started")).Release(lease);

    public void Stop() => _worker?.Stop();

    public void Dispose()
    {
        _worker?.Dispose();
        _ring?.Dispose();
    }
}
