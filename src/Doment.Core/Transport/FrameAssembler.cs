using Doment.Core.Transport.ErrorCorrection;
using Doment.Protocol.Media;

namespace Doment.Core.Transport;

public enum AssembleStatus
{
    Accepted,
    Duplicate,
    Inconsistent,
    Stale,
}

public readonly ref struct AssembledFrame(
    uint frame,
    bool key,
    bool recovery,
    uint reference,
    ReadOnlySpan<byte> bytes,
    bool usedParity,
    long firstPacketAt
)
{
    public uint Frame { get; } = frame;
    public bool Key { get; } = key;
    public bool Recovery { get; } = recovery;
    public uint Reference { get; } = reference;
    public ReadOnlySpan<byte> Bytes { get; } = bytes;
    public bool UsedParity { get; } = usedParity;
    public long FirstPacketAt { get; } = firstPacketAt;
}

// Rebuilds frames from Media packets (spec sections 3 and 4) in eight preallocated buffers. A frame stays in its buffer
// from its first packet until it is lost or, once complete and taken, released.
public sealed class FrameAssembler
{
    private const int Buffers = MediaLimits.FrameBuffers;
    private const int RecordCapacity = 4096;
    private const int DepthCapacity = 256;

    private readonly ReedSolomon _codec;
    private readonly int _maxFrameBytes;
    private readonly long _frequency;
    private readonly long _minimumTimer;
    private readonly Slot[] _slots;
    private readonly uint[] _finished = new uint[MediaLimits.FrameWindow];
    private readonly int[] _completeQueue = new int[Buffers];
    private readonly uint[] _completeFrames = new uint[Buffers];
    private int _completeHead;
    private int _completeCount;
    private readonly uint[] _lostQueue = new uint[MediaLimits.FrameWindow];
    private int _lostHead;
    private int _lostCount;
    private bool _anyFrame;
    private uint _newest;

    // Record highs of the packet number with their arrival times: the first arrival of any number above p is the
    // first record above p.
    private readonly ulong[] _recordNumbers = new ulong[RecordCapacity];
    private readonly long[] _recordTimes = new long[RecordCapacity];
    private int _recordHead;
    private int _recordCount;

    // Reordering depths of the last second, largest first (a monotonic queue).
    private readonly long[] _depthAt = new long[DepthCapacity];
    private readonly long[] _depth = new long[DepthCapacity];
    private int _depthHead;
    private int _depthCount;

    public FrameAssembler(ReedSolomon codec, int maxFrameBytes, long frequency)
    {
        ArgumentNullException.ThrowIfNull(codec);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxFrameBytes, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxFrameBytes, MediaLimits.MaxFrameBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(frequency, 1000);
        _codec = codec;
        _maxFrameBytes = maxFrameBytes;
        _frequency = frequency;
        _minimumTimer = frequency * 5 / 1000;
        int shards = (maxFrameBytes + MediaLimits.MaxShardBytes - 1) / MediaLimits.MaxShardBytes;
        int blocks = (shards + MediaLimits.MaxBlockShards - 1) / MediaLimits.MaxBlockShards;
        _slots = new Slot[Buffers];
        for (int i = 0; i < Buffers; i++)
        {
            _slots[i] = new Slot(blocks);
        }
    }

    // max(5 ms, 2 × the reordering depth over the last second).
    public long LossTimerTicks => Math.Max(_minimumTimer, 2 * (_depthCount > 0 ? _depth[_depthHead] : 0));

    // The earliest time Advance loses a frame: long.MaxValue while no incomplete frame's loss timer runs.
    public long NextDue
    {
        get
        {
            long due = long.MaxValue;
            long timer = LossTimerTicks;
            foreach (Slot slot in _slots)
            {
                if (slot.InUse && !slot.Complete && slot.TimerStarted)
                {
                    due = Math.Min(due, slot.TimerStart + timer);
                }
            }
            return due;
        }
    }

    public AssembleStatus Add(in MediaMessage media, ulong packetNumber, long now)
    {
        TrackReordering(packetNumber, now);

        uint frame = media.Frame;
        if (_anyFrame && frame < _newest && _newest - frame >= MediaLimits.FrameWindow)
        {
            return AssembleStatus.Stale;
        }
        if (_finished[frame % MediaLimits.FrameWindow] == frame + 1)
        {
            return AssembleStatus.Duplicate;
        }

        Slot? slot = Find(frame);
        if (slot is null)
        {
            if (!Opens(media))
            {
                return AssembleStatus.Inconsistent;
            }
            slot = Open(media, now);
        }
        else if (
            media.Blocks != slot.Blocks
            || media.FrameBytes != slot.FrameBytes
            || media.Payload.Length != slot.ShardBytes
            || media.Key != slot.Key
            || media.Recovery != slot.Recovery
            || media.Reference != slot.Reference
            || media.DataShards != slot.Plan.DataShards(media.Block)
            || (slot.ParityKnown[media.Block] && media.ParityShards != slot.Parity[media.Block])
        )
        {
            return AssembleStatus.Inconsistent;
        }

        int block = media.Block;
        int k = media.DataShards;
        int shard = media.Shard;
        int bit = block * MediaLimits.MaxShards + shard;
        if (slot.Present[bit])
        {
            return AssembleStatus.Duplicate;
        }
        slot.Present[bit] = true;
        slot.Parity[block] = media.ParityShards;
        slot.ParityKnown[block] = true;
        if (slot.Received[block] >= k)
        {
            return AssembleStatus.Accepted;
        }

        int s = slot.ShardBytes;
        media.Payload.CopyTo(slot.Bytes.AsSpan((block * MediaLimits.MaxShards + shard) * s));
        if (++slot.Received[block] == k)
        {
            CompleteBlock(slot, block);
        }
        return AssembleStatus.Accepted;
    }

    public void OnTiming(uint frame, long now) => StartTimers(frame, now);

    public void Advance(long now)
    {
        PruneDepths(now);
        long timer = LossTimerTicks;
        while (true)
        {
            Slot? oldest = null;
            foreach (Slot slot in _slots)
            {
                if (
                    slot.InUse
                    && !slot.Complete
                    && slot.TimerStarted
                    && now - slot.TimerStart >= timer
                    && (oldest is null || slot.Frame < oldest.Frame)
                )
                {
                    oldest = slot;
                }
            }
            if (oldest is null)
            {
                return;
            }
            Lose(oldest);
        }
    }

    // The stream is over and nothing more arrives: every frame still incomplete is lost, oldest first, whether its
    // loss timer runs or not (the newest frame's never starts).
    public void EndOfStream()
    {
        while (true)
        {
            Slot? oldest = null;
            foreach (Slot slot in _slots)
            {
                if (slot.InUse && !slot.Complete && (oldest is null || slot.Frame < oldest.Frame))
                {
                    oldest = slot;
                }
            }
            if (oldest is null)
            {
                return;
            }
            Lose(oldest);
        }
    }

    public bool TryTakeComplete(out AssembledFrame frame)
    {
        while (_completeCount > 0)
        {
            Slot slot = _slots[_completeQueue[_completeHead]];
            uint number = _completeFrames[_completeHead];
            _completeHead = (_completeHead + 1) % Buffers;
            _completeCount--;
            if (slot.InUse && slot.Complete && !slot.Taken && slot.Frame == number)
            {
                slot.Taken = true;
                frame = slot.Assembled;
                return true;
            }
        }
        frame = default;
        return false;
    }

    // A complete frame stays readable in its buffer until Release, or until a ninth frame's packet takes the buffer.
    public bool TryRead(uint frame, out AssembledFrame assembled)
    {
        if (Find(frame) is { Complete: true } slot)
        {
            assembled = slot.Assembled;
            return true;
        }
        assembled = default;
        return false;
    }

    public bool TryTakeLost(out uint frame)
    {
        if (_lostCount == 0)
        {
            frame = 0;
            return false;
        }
        frame = _lostQueue[_lostHead];
        _lostHead = (_lostHead + 1) % _lostQueue.Length;
        _lostCount--;
        return true;
    }

    public void Release(uint frame)
    {
        Slot? slot = Find(frame);
        if (slot is { Complete: true })
        {
            slot.InUse = false;
        }
    }

    // The first packet fixes the frame's geometry, which must be the packetiser's for its frame bytes (spec section 3).
    private bool Opens(in MediaMessage media)
    {
        if (media.FrameBytes > _maxFrameBytes)
        {
            return false;
        }
        FramePlan plan = Packetiser.Plan((int)media.FrameBytes, 0, false);
        return media.Blocks == plan.Blocks
            && media.Payload.Length == plan.ShardBytes
            && media.DataShards == plan.DataShards(media.Block);
    }

    private Slot Open(in MediaMessage media, long now)
    {
        Slot? free = null;
        Slot? oldest = null;
        foreach (Slot slot in _slots)
        {
            if (!slot.InUse)
            {
                free ??= slot;
            }
            else if (oldest is null || slot.Frame < oldest.Frame)
            {
                oldest = slot;
            }
        }
        if (free is null)
        {
            // Spec section 4: a packet of a new frame that finds all eight buffers in use loses the oldest.
            Lose(oldest!);
            free = oldest!;
        }

        uint frame = media.Frame;
        free.Reset(frame, media, now);
        if (!_anyFrame || frame > _newest)
        {
            _newest = frame;
            _anyFrame = true;
            StartTimers(frame, now);
        }
        else
        {
            // A later frame has already arrived.
            free.StartTimer(now);
        }
        return free;
    }

    private void StartTimers(uint later, long now)
    {
        foreach (Slot slot in _slots)
        {
            if (slot.InUse && !slot.Complete && slot.Frame < later)
            {
                slot.StartTimer(now);
            }
        }
    }

    private void CompleteBlock(Slot slot, int block)
    {
        int k = slot.Plan.DataShards(block);
        int m = slot.Parity[block];
        int s = slot.ShardBytes;
        int start = block * MediaLimits.MaxShards;
        if (slot.Present.AsSpan(start, k).Contains(false))
        {
            _codec.Decode(k, m, slot.Bytes.AsSpan(start * s, (k + m) * s), s, slot.Present.AsSpan(start, k + m));
            slot.UsedParity = true;
        }
        if (++slot.CompleteBlocks < slot.Blocks)
        {
            return;
        }

        // Every block's data moves down to its place in the frame; destinations never pass their sources.
        for (int b = 1; b < slot.Blocks; b++)
        {
            slot.Bytes.AsSpan(b * MediaLimits.MaxShards * s, slot.Plan.DataShards(b) * s)
                .CopyTo(slot.Bytes.AsSpan(slot.Plan.FirstDataShard(b) * s));
        }
        slot.Complete = true;
        Finish(slot.Frame);
        int tail = (_completeHead + _completeCount) % Buffers;
        _completeQueue[tail] = Array.IndexOf(_slots, slot);
        _completeFrames[tail] = slot.Frame;
        _completeCount++;
    }

    private void Lose(Slot slot)
    {
        slot.InUse = false;
        Finish(slot.Frame);
        if (_lostCount == _lostQueue.Length)
        {
            _lostHead = (_lostHead + 1) % _lostQueue.Length;
            _lostCount--;
        }
        _lostQueue[(_lostHead + _lostCount) % _lostQueue.Length] = slot.Frame;
        _lostCount++;
    }

    private void Finish(uint frame) => _finished[frame % MediaLimits.FrameWindow] = frame + 1;

    private Slot? Find(uint frame)
    {
        foreach (Slot slot in _slots)
        {
            if (slot.InUse && slot.Frame == frame)
            {
                return slot;
            }
        }
        return null;
    }

    private void TrackReordering(ulong packetNumber, long now)
    {
        PruneDepths(now);
        if (_recordCount == 0 || packetNumber > _recordNumbers[(_recordHead + _recordCount - 1) % RecordCapacity])
        {
            if (_recordCount == RecordCapacity)
            {
                _recordHead = (_recordHead + 1) % RecordCapacity;
                _recordCount--;
            }
            int tail = (_recordHead + _recordCount) % RecordCapacity;
            _recordNumbers[tail] = packetNumber;
            _recordTimes[tail] = now;
            _recordCount++;
            return;
        }

        int low = 0;
        int high = _recordCount - 1;
        while (low < high)
        {
            int mid = (low + high) / 2;
            if (_recordNumbers[(_recordHead + mid) % RecordCapacity] > packetNumber)
            {
                high = mid;
            }
            else
            {
                low = mid + 1;
            }
        }
        int first = (_recordHead + low) % RecordCapacity;
        if (_recordNumbers[first] > packetNumber)
        {
            AddDepth(now - _recordTimes[first], now);
        }
    }

    private void AddDepth(long depth, long now)
    {
        while (_depthCount > 0 && _depth[(_depthHead + _depthCount - 1) % DepthCapacity] <= depth)
        {
            _depthCount--;
        }
        if (_depthCount == DepthCapacity)
        {
            _depthCount--;
        }
        int tail = (_depthHead + _depthCount) % DepthCapacity;
        _depth[tail] = depth;
        _depthAt[tail] = now;
        _depthCount++;
    }

    private void PruneDepths(long now)
    {
        while (_depthCount > 0 && now - _depthAt[_depthHead] >= _frequency)
        {
            _depthHead = (_depthHead + 1) % DepthCapacity;
            _depthCount--;
        }
    }

    // A frame's buffer lays block b out from shard b × 255, data then parity, so each block's k + m shards are
    // contiguous for the codec; the data moves together once the frame is complete.
    private sealed class Slot(int blocks)
    {
        public readonly byte[] Bytes = new byte[blocks * MediaLimits.MaxShards * MediaLimits.MaxShardBytes];
        public readonly bool[] Present = new bool[blocks * MediaLimits.MaxShards];
        public readonly int[] Received = new int[blocks];
        public readonly int[] Parity = new int[blocks];
        public readonly bool[] ParityKnown = new bool[blocks];
        public bool InUse;
        public bool Complete;
        public bool Taken;
        public bool UsedParity;
        public bool TimerStarted;
        public long TimerStart;
        public long FirstPacketAt;
        public uint Frame;
        public bool Key;
        public bool Recovery;
        public uint Reference;
        public uint FrameBytes;
        public int ShardBytes;
        public int Blocks;
        public int CompleteBlocks;
        public FramePlan Plan;

        public AssembledFrame Assembled =>
            new(Frame, Key, Recovery, Reference, Bytes.AsSpan(0, (int)FrameBytes), UsedParity, FirstPacketAt);

        public void Reset(uint frame, in MediaMessage media, long now)
        {
            Blocks = media.Blocks;
            Array.Clear(Present, 0, Blocks * MediaLimits.MaxShards);
            Array.Clear(Received, 0, Blocks);
            Array.Clear(Parity, 0, Blocks);
            Array.Clear(ParityKnown, 0, Blocks);
            InUse = true;
            Complete = false;
            Taken = false;
            UsedParity = false;
            TimerStarted = false;
            TimerStart = 0;
            FirstPacketAt = now;
            Frame = frame;
            Key = media.Key;
            Recovery = media.Recovery;
            Reference = media.Reference;
            FrameBytes = media.FrameBytes;
            ShardBytes = media.Payload.Length;
            CompleteBlocks = 0;
            Plan = Packetiser.Plan((int)media.FrameBytes, 0, false);
        }

        public void StartTimer(long now)
        {
            if (!TimerStarted)
            {
                TimerStarted = true;
                TimerStart = now;
            }
        }
    }
}
