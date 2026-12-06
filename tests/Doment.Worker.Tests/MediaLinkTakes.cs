namespace Doment.Worker.Tests;

internal static class MediaLinkTakes
{
    // The next take that is not an outcome, for tests that follow the leases and how the stream ends.
    public static RingTake TakeFrame(this IMediaLink link, TimeSpan timeout, CancellationToken stop, out RingLease lease)
    {
        RingTake take;
        do
        {
            take = link.Take(timeout, stop, out lease);
        } while (take == RingTake.Outcome);

        return take;
    }
}
