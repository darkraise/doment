using System.Net;
using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Protocol.Secure;

namespace Doment.Host;

internal enum Admission
{
    Start,
    Retry,
    Drop,
}

internal enum HandshakeLine
{
    Refused,
    Failed,
    Expired,
}

// Handshake starts of one transport: at most 64 a second, and 64 at once after a quiet second. UDP and TCP each have
// one, so a flood on one transport leaves the other its starts; the key checks of pairing have one too.
internal sealed class HandshakeStartBucket(long frequency, long now)
{
    private const int StartsPerSecond = 64;

    // In 1/frequency parts of a start, so that the refill is exact at any clock frequency.
    private long _bucket = StartsPerSecond * frequency;
    private long _refilledAt = now;

    // False when less than one whole start is left.
    public bool Take(long now)
    {
        long elapsed = now - _refilledAt;
        long capacity = StartsPerSecond * frequency;
        _bucket = elapsed >= frequency ? capacity : Math.Min(capacity, _bucket + (elapsed * StartsPerSecond));
        _refilledAt = now;
        if (_bucket < frequency)
        {
            return false;
        }

        _bucket -= frequency;
        return true;
    }
}

// The receive thread's limits on new handshakes, and the rate of the handshake log lines. "Source" is the address with
// its port.
internal sealed class HandshakeAdmission : IDisposable
{
    private const int MaxPending = 64;
    private const int MaxPendingPerSource = 4;
    private const int RetryFrom = 16;

    private readonly IMonotonicClock _clock;
    private readonly RetryTokens _tokens;
    private readonly HandshakeStartBucket _starts;
    private readonly LineLimit[] _lines;
    private long _droppedWritten;
    private long _droppedLineAt;

    public HandshakeAdmission(IMonotonicClock clock)
    {
        _clock = clock;
        _tokens = new RetryTokens(clock);
        _starts = new HandshakeStartBucket(clock.Frequency, clock.Now);
        _lines = [new LineLimit(clock.Frequency), new LineLimit(clock.Frequency), new LineLimit(clock.Frequency)];
    }

    // A Retry takes no start from the bucket and no pending slot.
    public Admission Admit(int pending, int pendingFromSource, SocketAddress from, ReadOnlySpan<byte> token)
    {
        if (pending >= MaxPending || pendingFromSource >= MaxPendingPerSource)
        {
            return Admission.Drop;
        }

        if (pending >= RetryFrom && !_tokens.Check(from, token))
        {
            return Admission.Retry;
        }

        return _starts.Take(_clock.Now) ? Admission.Start : Admission.Drop;
    }

    public int WriteRetry(SocketAddress from, Span<byte> datagram)
    {
        Span<byte> token = stackalloc byte[SecureLimits.TokenBytes];
        _tokens.Write(from, token);
        return SecureWriter.WriteRetry(datagram, token);
    }

    public bool TakeLine(HandshakeLine kind, out long heldBack) => _lines[(int)kind].Take(_clock.Now, out heldBack);

    // True at most once per second, and only when the count has risen since the last line.
    public bool TakeDroppedLine(long dropped)
    {
        long now = _clock.Now;
        if (dropped <= _droppedWritten || (_droppedWritten > 0 && now - _droppedLineAt < _clock.Frequency))
        {
            return false;
        }

        _droppedWritten = dropped;
        _droppedLineAt = now;
        return true;
    }

    // Clears the retry key.
    public void Dispose() => _tokens.Dispose();
}
