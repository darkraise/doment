using Doment.Protocol.Skeleton;

namespace Doment.Core.Transport;

public sealed class Reassembler
{
    private const int Window = 64;

    private readonly uint _frames;
    private readonly int _frameBytes;
    private readonly int _count;
    private readonly int _words;
    private readonly IFrameSink _sink;
    private readonly byte[][] _buffers = new byte[Window][];
    private readonly ulong[] _bitmaps;
    private readonly int[] _received = new int[Window];
    private readonly long[] _slotFrame = new long[Window];
    private readonly bool[] _slotOpen = new bool[Window];
    private long _newest = -1;
    private long _newestComplete = -1;
    private bool _ended;

    public Reassembler(uint frames, int frameBytes, IFrameSink sink)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(frameBytes, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(frameBytes, SkeletonLimits.MaxFrameBytes);
        ArgumentNullException.ThrowIfNull(sink);
        _frames = frames;
        _frameBytes = frameBytes;
        _count = Fragmenter.Count(frameBytes);
        _words = (_count + 63) / 64;
        _sink = sink;
        _bitmaps = new ulong[Window * _words];
        for (int i = 0; i < Window; i++)
        {
            _buffers[i] = new byte[frameBytes];
            _slotFrame[i] = -1;
        }
    }

    public long Complete { get; private set; }

    public long Incomplete { get; private set; }

    public long Late { get; private set; }

    public long Corrupt { get; private set; }

    public long OutOfOrder { get; private set; }

    public Rejection Offer(in SkeletonMessage fragment)
    {
        if (fragment.FrameLength != (uint)_frameBytes)
        {
            return Rejection.FrameSize;
        }

        if (fragment.FrameNumber >= _frames)
        {
            return Rejection.FrameNumber;
        }

        long n = fragment.FrameNumber;
        if (_ended || n <= _newest - Window)
        {
            Late++;
            return Rejection.None;
        }

        if (n > _newest)
        {
            _newest = n;
            CloseAtOrBelow(n - Window);
        }

        int slot = (int)(n % Window);
        if (_slotFrame[slot] != n)
        {
            // Same residue, different number: the older frame is 64 or more behind and CloseAtOrBelow closed it.
            Open(slot, n);
        }
        else if (!_slotOpen[slot])
        {
            Late++;
            return Rejection.None;
        }

        int index = fragment.FragmentIndex;
        ref ulong word = ref _bitmaps[(slot * _words) + (index >> 6)];
        ulong bit = 1UL << (index & 63);
        if ((word & bit) != 0)
        {
            return Rejection.None;
        }

        word |= bit;
        fragment.Payload.CopyTo(_buffers[slot].AsSpan(index * SkeletonLimits.MaxPayload));
        if (++_received[slot] == _count)
        {
            Deliver(slot, n);
        }

        return Rejection.None;
    }

    public void End()
    {
        CloseAtOrBelow(long.MaxValue);
        _ended = true;
    }

    private void Open(int slot, long n)
    {
        _bitmaps.AsSpan(slot * _words, _words).Clear();
        _received[slot] = 0;
        _slotFrame[slot] = n;
        _slotOpen[slot] = true;
    }

    private void CloseAtOrBelow(long limit)
    {
        for (int i = 0; i < Window; i++)
        {
            if (_slotOpen[i] && _slotFrame[i] <= limit)
            {
                _slotOpen[i] = false;
                Incomplete++;
            }
        }
    }

    private void Deliver(int slot, long n)
    {
        _slotOpen[slot] = false;
        Complete++;
        if (n < _newestComplete)
        {
            OutOfOrder++;
        }
        else
        {
            _newestComplete = n;
        }

        if (!_sink.Frame((uint)n, _buffers[slot]))
        {
            Corrupt++;
        }
    }
}
