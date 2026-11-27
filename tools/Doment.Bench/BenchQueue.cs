namespace Doment.Bench;

internal abstract record QueueOutcome
{
    public sealed record Lost : QueueOutcome;

    public sealed record Overflowed : QueueOutcome;

    public sealed record Scheduled(long ReleaseUs, long DelayUs) : QueueOutcome;
}

internal sealed class BenchQueue(string name, QueueProfile profile, ulong seed)
{
    private const int LossDraw = 0;
    private const int JitterDraw = 1;

    private static readonly QueueOutcome.Lost LostOutcome = new();
    private static readonly QueueOutcome.Overflowed OverflowedOutcome = new();

    private readonly Queue<(long EndNs, int Bytes)> _serialising = new();
    private readonly long _delayUs = (long)Math.Round(profile.DelayMs * 1000);
    private readonly long _jitterUs = (long)Math.Round(profile.JitterMs * 1000);
    private long _backlogBytes;
    private long _lastEndNs;

    public string Name { get; } = name;

    public QueueOutcome Offer(PacketIdentity id, int bytes, long nowUs)
    {
        if (profile.LossPercent > 0 && Fate.Unit(Fate.Draw(seed, Name, id, LossDraw)) < profile.LossPercent / 100)
        {
            return LostOutcome;
        }

        long endUs = nowUs;
        if (profile.RateKbps is { } rate)
        {
            long nowNs = nowUs * 1000;
            while (_serialising.TryPeek(out var head) && head.EndNs <= nowNs)
            {
                _serialising.Dequeue();
                _backlogBytes -= head.Bytes;
            }
            if (_backlogBytes + bytes > profile.QueueBytes)
            {
                return OverflowedOutcome;
            }
            long endNs = Math.Max(nowNs, _lastEndNs) + bytes * 8_000_000L / rate;
            _serialising.Enqueue((endNs, bytes));
            _backlogBytes += bytes;
            _lastEndNs = endNs;
            endUs = (endNs + 999) / 1000;
        }

        long delayUs = _delayUs;
        if (_jitterUs > 0)
        {
            ulong span = (ulong)(2 * _jitterUs + 1);
            delayUs += (long)(Fate.Draw(seed, Name, id, JitterDraw) % span) - _jitterUs;
        }
        return new QueueOutcome.Scheduled(endUs + delayUs, delayUs);
    }
}
