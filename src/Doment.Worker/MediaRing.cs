using System.Diagnostics;
using Doment.Core;
using Doment.Core.Seams;
using Doment.Protocol.Media;

namespace Doment.Worker;

public enum RingTake
{
    Lease,
    Timeout,
    End,
    Stopped,
    Outcome,
}

public readonly struct RingSlot
{
    private readonly byte[] _buffer;

    internal RingSlot(byte[] buffer, int index)
    {
        _buffer = buffer;
        Index = index;
    }

    public Span<byte> Bytes => _buffer;

    internal int Index { get; }
}

public readonly struct RingLease
{
    private readonly byte[] _buffer;
    private readonly int _length;

    internal RingLease(
        byte[] buffer,
        int index,
        uint frameNumber,
        int length,
        bool first,
        bool last,
        long captureTicks,
        long encodedTicks,
        FrameKind kind,
        uint reference,
        uint requestNumber
    )
    {
        _buffer = buffer;
        _length = length;
        Index = index;
        FrameNumber = frameNumber;
        First = first;
        Last = last;
        CaptureTicks = captureTicks;
        EncodedTicks = encodedTicks;
        Kind = kind;
        Reference = reference;
        RequestNumber = requestNumber;
    }

    internal RingLease(uint frameNumber, TimingOutcome outcome, long captureTicks, uint requestNumber)
    {
        _buffer = [];
        Index = -1;
        FrameNumber = frameNumber;
        Outcome = outcome;
        CaptureTicks = captureTicks;
        RequestNumber = requestNumber;
    }

    public uint FrameNumber { get; }

    public long CaptureTicks { get; }

    public long EncodedTicks { get; }

    public bool First { get; }

    public bool Last { get; }

    public FrameKind Kind { get; }

    public uint Reference { get; }

    // The newest request the encoder had read when it made, skipped or failed this frame.
    public uint RequestNumber { get; }

    // Set only for RingTake.Outcome: a captured frame that produced no lease, and why.
    public TimingOutcome? Outcome { get; }

    public ReadOnlySpan<byte> Bytes => _buffer.AsSpan(0, _length);

    internal int Index { get; }
}

// One producer thread and one consumer thread. Every state change happens under one lock and allocates nothing.
public sealed class MediaRing : IDisposable
{
    // More than four seconds of frames at 120 frames per second, past the 3 s after which a client that receives
    // nothing ends the session. A consumer stalled for longer loses the oldest outcomes, counted in OutcomesLost.
    private const int OutcomeCapacity = 512;

    private enum SlotState : byte
    {
        Free,
        Writing,
        Published,
        Leased,
    }

    // A monitor, not a Lock: a Lock's first contended entry allocates its wait event on the waiting thread, which may
    // be in its steady state by then.
    private readonly object _gate = new();
    private readonly ManualResetEventSlim _signal = new(false);
    private readonly byte[][] _buffers;
    private readonly SlotState[] _states;
    private readonly uint[] _frameNumbers;
    private readonly int[] _lengths;
    private readonly bool[] _firsts;
    private readonly bool[] _lasts;
    private readonly long[] _captureTicks;
    private readonly long[] _encodedTicks;
    private readonly FrameKind[] _kinds;
    private readonly uint[] _references;
    private readonly uint[] _requestNumbers;
    private readonly uint[] _outcomeFrames = new uint[OutcomeCapacity];
    private readonly TimingOutcome[] _outcomes = new TimingOutcome[OutcomeCapacity];
    private readonly long[] _outcomeCaptureTicks = new long[OutcomeCapacity];
    private readonly uint[] _outcomeRequestNumbers = new uint[OutcomeCapacity];
    private readonly int[] _free;
    private readonly int[] _published;
    private int _freeHead;
    private int _freeCount;
    private int _publishedHead;
    private int _publishedCount;
    private int _outcomeHead;
    private int _outcomeCount;
    private long _drops;
    private long _outcomesLost;
    private EndReason? _ended;
    private CancellationToken _registeredToken;
    private CancellationTokenRegistration _registration;

    public MediaRing(int slots, int slotBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(slots, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(slotBytes, 1);
        // ManualResetEventSlim allocates its lock object on the first wait that blocks; take that here, so the
        // consumer's first waiting Take does not allocate at steady state.
        _signal.Wait(1);
        _buffers = new byte[slots][];
        _states = new SlotState[slots];
        _frameNumbers = new uint[slots];
        _lengths = new int[slots];
        _firsts = new bool[slots];
        _lasts = new bool[slots];
        _captureTicks = new long[slots];
        _encodedTicks = new long[slots];
        _kinds = new FrameKind[slots];
        _references = new uint[slots];
        _requestNumbers = new uint[slots];
        _free = new int[slots];
        _published = new int[slots];
        for (int i = 0; i < slots; i++)
        {
            _buffers[i] = new byte[slotBytes];
            _free[i] = i;
        }

        _freeCount = slots;
    }

    public long Drops => Interlocked.Read(ref _drops);

    public long OutcomesLost => Interlocked.Read(ref _outcomesLost);

    public EndReason? Ended
    {
        get
        {
            lock (_gate)
            {
                return _ended;
            }
        }
    }

    public bool TryAcquire(out RingSlot slot)
    {
        lock (_gate)
        {
            if (_freeCount == 0)
            {
                Interlocked.Increment(ref _drops);
                slot = default;
                return false;
            }

            int index = _free[_freeHead];
            _freeHead = (_freeHead + 1) % _free.Length;
            _freeCount--;
            _states[index] = SlotState.Writing;
            slot = new RingSlot(_buffers[index], index);
            return true;
        }
    }

    public void Publish(
        in RingSlot slot,
        uint frameNumber,
        int length,
        bool first,
        bool last,
        long captureTicks,
        long encodedTicks,
        FrameKind kind = FrameKind.Key,
        uint? reference = null,
        uint requestNumber = 0
    )
    {
        int index = slot.Index;
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, _buffers[index].Length);
        lock (_gate)
        {
            if (_states[index] != SlotState.Writing)
            {
                throw new InvalidOperationException("the slot was not acquired");
            }

            _frameNumbers[index] = frameNumber;
            _lengths[index] = length;
            _firsts[index] = first;
            _lasts[index] = last;
            _captureTicks[index] = captureTicks;
            _encodedTicks[index] = encodedTicks;
            _kinds[index] = kind;
            _references[index] = reference ?? frameNumber;
            _requestNumbers[index] = requestNumber;
            _states[index] = SlotState.Published;
            _published[(_publishedHead + _publishedCount) % _published.Length] = index;
            _publishedCount++;
        }

        _signal.Set();
    }

    // A captured frame that produced no lease. The producer reports frames in frame-number order, leases and
    // outcomes alike, so Take can merge the two queues by their heads.
    public void PublishOutcome(uint frameNumber, TimingOutcome outcome, long captureTicks, uint requestNumber)
    {
        if (outcome is not (TimingOutcome.Skipped or TimingOutcome.RingDrop or TimingOutcome.EncodeFailed))
        {
            throw new ArgumentOutOfRangeException(nameof(outcome));
        }

        lock (_gate)
        {
            if (_outcomeCount == OutcomeCapacity)
            {
                _outcomeHead = (_outcomeHead + 1) % OutcomeCapacity;
                _outcomeCount--;
                Interlocked.Increment(ref _outcomesLost);
            }

            int tail = (_outcomeHead + _outcomeCount) % OutcomeCapacity;
            _outcomeFrames[tail] = frameNumber;
            _outcomes[tail] = outcome;
            _outcomeCaptureTicks[tail] = captureTicks;
            _outcomeRequestNumbers[tail] = requestNumber;
            _outcomeCount++;
        }

        _signal.Set();
    }

    // Puts an acquired slot that will not be published back on the free list; it is not a drop.
    public void Abandon(in RingSlot slot)
    {
        int index = slot.Index;
        lock (_gate)
        {
            if (_states[index] != SlotState.Writing)
            {
                throw new InvalidOperationException("the slot was not acquired");
            }

            _states[index] = SlotState.Free;
            _free[(_freeHead + _freeCount) % _free.Length] = index;
            _freeCount++;
        }
    }

    public void Complete(EndReason reason)
    {
        lock (_gate)
        {
            _ended ??= reason;
        }

        _signal.Set();
    }

    public RingTake Take(TimeSpan timeout, CancellationToken stop, out RingLease lease)
    {
        lease = default;
        long deadline = Stopwatch.GetTimestamp() + Timeouts.Ticks(timeout, Stopwatch.Frequency);
        Register(stop);
        while (true)
        {
            if (stop.IsCancellationRequested)
            {
                return RingTake.Stopped;
            }

            lock (_gate)
            {
                if (
                    _outcomeCount > 0
                    && (_publishedCount == 0 || _outcomeFrames[_outcomeHead] < _frameNumbers[_published[_publishedHead]])
                )
                {
                    lease = new RingLease(
                        _outcomeFrames[_outcomeHead],
                        _outcomes[_outcomeHead],
                        _outcomeCaptureTicks[_outcomeHead],
                        _outcomeRequestNumbers[_outcomeHead]
                    );
                    _outcomeHead = (_outcomeHead + 1) % OutcomeCapacity;
                    _outcomeCount--;
                    return RingTake.Outcome;
                }

                if (_publishedCount > 0)
                {
                    int index = _published[_publishedHead];
                    _publishedHead = (_publishedHead + 1) % _published.Length;
                    _publishedCount--;
                    _states[index] = SlotState.Leased;
                    lease = new RingLease(
                        _buffers[index],
                        index,
                        _frameNumbers[index],
                        _lengths[index],
                        _firsts[index],
                        _lasts[index],
                        _captureTicks[index],
                        _encodedTicks[index],
                        _kinds[index],
                        _references[index],
                        _requestNumbers[index]
                    );
                    return RingTake.Lease;
                }

                if (_ended is not null)
                {
                    return RingTake.End;
                }

                _signal.Reset();
            }

            // Checked after the reset: a cancel that lands before it is seen here, one that lands after it sets the
            // signal through the registration.
            if (stop.IsCancellationRequested)
            {
                return RingTake.Stopped;
            }

            long remaining = deadline - Stopwatch.GetTimestamp();
            if (remaining <= 0)
            {
                return RingTake.Timeout;
            }

            _signal.Wait(TimeSpan.FromSeconds((double)remaining / Stopwatch.Frequency));
        }
    }

    public void Release(in RingLease lease)
    {
        int index = lease.Index;
        if (index < 0)
        {
            return;
        }

        lock (_gate)
        {
            if (_states[index] != SlotState.Leased)
            {
                throw new InvalidOperationException("the lease was not taken");
            }

            _states[index] = SlotState.Free;
            _free[(_freeHead + _freeCount) % _free.Length] = index;
            _freeCount++;
        }
    }

    public void Dispose()
    {
        _registration.Dispose();
        _signal.Dispose();
    }

    // One registration per token, made by the consumer thread, so a waiting Take allocates nothing at steady state.
    private void Register(CancellationToken stop)
    {
        if (!stop.CanBeCanceled || stop == _registeredToken)
        {
            return;
        }

        _registration.Dispose();
        _registeredToken = stop;
        _registration = stop.UnsafeRegister(static state => ((ManualResetEventSlim)state!).Set(), _signal);
    }
}
