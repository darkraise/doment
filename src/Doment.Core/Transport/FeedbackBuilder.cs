using Doment.Protocol.Media;

namespace Doment.Core.Transport;

// Reports the sealed packets that arrived (spec section 2): a Feedback at most every 20 ms while something can be
// reported, several at once past 512 packets or an arrival gap an i16 of 64 µs units cannot hold. A range stops before
// the first missing packet that has not been missing for the loss timer; a packet counts as missing from the arrival
// of the first packet with a higher number.
public sealed class FeedbackBuilder
{
    private const int Capacity = 4096;
    private const int Mask = Capacity - 1;
    private const long DeltaNs = 64_000;
    private const long NsPerSecond = 1_000_000_000;
    private const uint NoFrame = 0xFFFF_FFFF;

    private readonly long _frequency;
    private readonly long _interval;

    // A received packet's arrival time, or the time a missing packet was first known missing.
    private readonly long[] _times = new long[Capacity];
    private readonly bool[] _received = new bool[Capacity];
    private readonly byte[] _bitmap = new byte[MediaLimits.MaxFeedbackCount / 8];
    private readonly short[] _deltas = new short[MediaLimits.MaxFeedbackCount];
    private bool _started;
    private ulong _next;
    private ulong _highest;
    private long _lossTimer;
    private uint _newestDecoded = NoFrame;
    private bool _written;
    private long _lastWrite;
    private bool _more;

    public FeedbackBuilder(long frequency)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(frequency, 1000);
        _frequency = frequency;
        _interval = frequency * 20 / 1000;
        _lossTimer = frequency * 5 / 1000;
    }

    // Packets that arrived below the reported range: after they were reported lost, before the first packet seen, or
    // after more than 4,096 packets went unreported.
    public long LateArrivals { get; private set; }

    // The earliest time TryWrite has a Feedback: long.MinValue for one that waits for nothing, long.MaxValue while
    // every packet seen was reported.
    public long NextDue
    {
        get
        {
            if (!_started || _next > _highest)
            {
                return long.MaxValue;
            }
            long cadence = _more || !_written ? long.MinValue : _lastWrite + _interval;
            int slot = (int)(_next & Mask);
            return _received[slot] ? cadence : Math.Max(cadence, _times[slot] + _lossTimer);
        }
    }

    public void SetLossTimer(long ticks)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(ticks);
        _lossTimer = ticks;
    }

    public void SetNewestDecoded(uint? frame) => _newestDecoded = frame ?? NoFrame;

    public void Arrived(ulong packetNumber, long arrivedAt)
    {
        if (!_started)
        {
            _started = true;
            _next = packetNumber;
            _highest = packetNumber;
            Set(packetNumber, true, arrivedAt);
            return;
        }
        if (packetNumber < _next)
        {
            LateArrivals++;
            return;
        }
        if (packetNumber <= _highest)
        {
            if (!_received[(int)(packetNumber & Mask)])
            {
                Set(packetNumber, true, arrivedAt);
            }
            return;
        }

        if (packetNumber - _next >= Capacity)
        {
            _next = packetNumber - Mask;
        }
        for (ulong missing = Math.Max(_highest + 1, _next); missing < packetNumber; missing++)
        {
            Set(missing, false, arrivedAt);
        }
        Set(packetNumber, true, arrivedAt);
        _highest = packetNumber;
    }

    public bool TryWrite(long now, Span<byte> plaintext, out int length)
    {
        length = 0;
        if (!_started || _next > _highest || (!_more && _written && now - _lastWrite < _interval))
        {
            return false;
        }

        _bitmap.AsSpan().Clear();
        int count = 0;
        int received = 0;
        long baseArrival = 0;
        long previous = 0;
        bool more = false;
        while (_next + (ulong)count <= _highest)
        {
            if (count == MediaLimits.MaxFeedbackCount)
            {
                more = true;
                break;
            }
            int slot = (int)((_next + (ulong)count) & Mask);
            if (_received[slot])
            {
                long arrival = Nanoseconds(_times[slot]);
                long delta = 0;
                if (received == 0)
                {
                    baseArrival = arrival;
                    previous = arrival;
                }
                else
                {
                    // Against the value the reader rebuilds, so rounding does not add up along the range.
                    long difference = arrival - previous;
                    delta = (difference + (difference < 0 ? -DeltaNs / 2 : DeltaNs / 2)) / DeltaNs;
                    if (delta is < short.MinValue or > short.MaxValue)
                    {
                        more = true;
                        break;
                    }
                    previous += delta * DeltaNs;
                }
                _bitmap[count >> 3] |= (byte)(1 << (count & 7));
                _deltas[received++] = (short)delta;
            }
            else if (now - _times[slot] < _lossTimer)
            {
                break;
            }
            count++;
        }
        if (count == 0)
        {
            _more = false;
            return false;
        }

        length = MediaWriter.WriteFeedback(
            plaintext,
            _next,
            (ushort)count,
            _bitmap.AsSpan(0, (count + 7) / 8),
            baseArrival,
            _deltas.AsSpan(0, received),
            _newestDecoded
        );
        _next += (ulong)count;
        _written = true;
        _lastWrite = now;
        _more = more;
        return true;
    }

    private void Set(ulong packetNumber, bool received, long time)
    {
        int slot = (int)(packetNumber & Mask);
        _received[slot] = received;
        _times[slot] = time;
    }

    private long Nanoseconds(long ticks) =>
        _frequency == NsPerSecond ? ticks : ticks / _frequency * NsPerSecond + ticks % _frequency * NsPerSecond / _frequency;
}
