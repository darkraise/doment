using Doment.Core.Seams;
using Doment.Protocol.Skeleton;

namespace Doment.Worker;

public sealed class InProcessWorkerLink(Func<IFrameCapture> captures) : IMediaLink
{
    private const int Slots = 8;

    private MediaRing? _ring;
    private MediaWorker? _worker;
    private EndReason? _endReason;

    public EndReason? EndReason => _endReason;

    public long RingDrops => _ring?.Drops ?? 0;

    public int Recreations => _worker?.Recreations ?? 0;

    public long EncodeFailures => 0;

    public MediaStartStatus Start(CaptureFormat format, uint frames)
    {
        if (_ring is not null)
        {
            throw new InvalidOperationException("the link was already started");
        }

        _ring = new MediaRing(Slots, checked(format.Width * format.Height * 4));
        _worker = new MediaWorker(captures, _ring, format, frames);
        return _worker.Start() switch
        {
            CaptureStatus.Ok => MediaStartStatus.Ok,
            CaptureStatus.Unsupported => MediaStartStatus.Unsupported,
            _ => MediaStartStatus.Unavailable,
        };
    }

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
