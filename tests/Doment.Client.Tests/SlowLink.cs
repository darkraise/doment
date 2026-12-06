using Doment.Core.Seams;
using Doment.Protocol.Media;
using Doment.Protocol.Skeleton;
using Doment.Worker;

namespace Doment.Client.Tests;

// Sleeps before every Take, so the host's sender falls behind the worker and the ring drops frames.
internal sealed class SlowLink(InProcessWorkerLink inner) : IMediaLink
{
    private static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(50);

    private bool _afterOutcome;

    public EndReason? EndReason => inner.EndReason;

    public long RingDrops => inner.RingDrops;

    public int Recreations => inner.Recreations;

    public long EncodeFailures => inner.EncodeFailures;

    public MediaStartStatus Start(CaptureFormat format, uint frames, int slotBytes) => inner.Start(format, frames, slotBytes);

    public void Request(in EncoderRequest request) => inner.Request(request);

    public RingTake Take(TimeSpan timeout, CancellationToken stop, out RingLease lease)
    {
        // An outcome is no frame to send, so the take after one is not delayed.
        if (!_afterOutcome)
        {
            Thread.Sleep(Delay);
        }

        RingTake take = inner.Take(timeout, stop, out lease);
        _afterOutcome = take == RingTake.Outcome;
        return take;
    }

    public void Release(in RingLease lease) => inner.Release(lease);

    public void Stop() => inner.Stop();

    public void Dispose() => inner.Dispose();
}
