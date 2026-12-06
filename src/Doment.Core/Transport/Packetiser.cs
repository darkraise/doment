using Doment.Core.Seams;
using Doment.Core.Transport.ErrorCorrection;
using Doment.Protocol.Media;

namespace Doment.Core.Transport;

// How a frame of F bytes is cut (spec section 3): n data shards of S bytes in blocks of near-equal k, the larger
// blocks first, each block's shards contiguous in frame order.
public readonly record struct FramePlan(int Shards, int ShardBytes, int Blocks)
{
    private readonly int _largeParity;
    private readonly int _smallParity;

    internal FramePlan(int shards, int shardBytes, int blocks, int largeParity, int smallParity)
        : this(shards, shardBytes, blocks)
    {
        _largeParity = largeParity;
        _smallParity = smallParity;
    }

    private int LargeBlocks => Shards % Blocks;

    public int DataShards(int block) => Shards / Blocks + (block < LargeBlocks ? 1 : 0);

    public int ParityShards(int block) => block < LargeBlocks ? _largeParity : _smallParity;

    public int Packets => Shards + LargeBlocks * _largeParity + (Blocks - LargeBlocks) * _smallParity;

    public int SealedBytes => Packets * (Packetiser.EnvelopeBytes + MediaLimits.MediaHeaderBytes + ShardBytes);

    internal int FirstDataShard(int block) => block * (Shards / Blocks) + Math.Min(block, LargeBlocks);

    internal int FirstParityShard(int block) =>
        block < LargeBlocks ? block * _largeParity : LargeBlocks * _largeParity + (block - LargeBlocks) * _smallParity;
}

public sealed class Packetiser
{
    // The sealed envelope's 16-byte header and 16-byte tag around every plaintext.
    internal const int EnvelopeBytes = 32;

    private readonly ReedSolomon _codec;
    private readonly int _maxFrameBytes;
    private readonly byte[] _data;
    private readonly byte[] _parity;
    private FramePlan _plan;
    private uint _frame;
    private uint _reference;
    private FrameKind _kind;
    private int _frameBytes;
    private int _rounds;
    private int _round;
    private int _block;

    public Packetiser(ReedSolomon codec, int maxFrameBytes)
    {
        ArgumentNullException.ThrowIfNull(codec);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxFrameBytes, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxFrameBytes, MediaLimits.MaxFrameBytes);
        _codec = codec;
        _maxFrameBytes = maxFrameBytes;
        int shards = (maxFrameBytes + MediaLimits.MaxShardBytes - 1) / MediaLimits.MaxShardBytes;
        _data = new byte[shards * MediaLimits.MaxShardBytes];
        // A parity share of at most 1 gives a block at most k parity shards.
        _parity = new byte[shards * MediaLimits.MaxShardBytes];
    }

    public int Remaining { get; private set; }

    public static double ParityShare(double lossFraction) => Math.Clamp(3 * lossFraction + 0.05, 0.10, 0.50);

    public static FramePlan Plan(int frameBytes, double r, bool errorCorrection)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(frameBytes, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(frameBytes, MediaLimits.MaxFrameBytes);
        int shards = (frameBytes + MediaLimits.MaxShardBytes - 1) / MediaLimits.MaxShardBytes;
        int shardBytes = (frameBytes + shards - 1) / shards;
        return PlanShards(shards, shardBytes, r, errorCorrection);
    }

    // The largest frame whose sealed packets fit the per-frame budget: the send target over the frame rate, four times
    // that for a key frame (spec sections 4 and 6). Sealed bytes do not grow monotonically with the frame size (one
    // more shard shrinks every shard), so each shard count is solved for its largest shard size.
    public static int MaxFrameBytes(long sendTargetBytesPerSecond, int fps, double r, bool errorCorrection, bool keyFrame)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(fps, 1);
        long budget = sendTargetBytesPerSecond * (keyFrame ? 4 : 1) / fps;
        int perPacket = EnvelopeBytes + MediaLimits.MediaHeaderBytes;
        int maxShards = (MediaLimits.MaxFrameBytes + MediaLimits.MaxShardBytes - 1) / MediaLimits.MaxShardBytes;
        int best = 0;
        for (int n = 1; n <= maxShards && (long)n * (perPacket + 1) <= budget; n++)
        {
            int packets = PlanShards(n, 1, r, errorCorrection).Packets;
            long shardBytes = Math.Min(budget / packets - perPacket, MediaLimits.MaxShardBytes);
            long largest = Math.Min(n * shardBytes, MediaLimits.MaxFrameBytes);
            if (largest > (long)(n - 1) * MediaLimits.MaxShardBytes)
            {
                best = Math.Max(best, (int)largest);
            }
        }
        return best;
    }

    public void Load(uint frame, ReadOnlySpan<byte> bytes, FrameKind kind, uint reference, double r, bool errorCorrection)
    {
        if (bytes.IsEmpty || bytes.Length > _maxFrameBytes)
        {
            throw new ArgumentException($"a frame is 1 to {_maxFrameBytes} bytes", nameof(bytes));
        }
        ArgumentOutOfRangeException.ThrowIfLessThan(r, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(r, 1);

        FramePlan plan = Plan(bytes.Length, r, errorCorrection);
        int s = plan.ShardBytes;
        bytes.CopyTo(_data);
        _data.AsSpan(bytes.Length, plan.Shards * s - bytes.Length).Clear();
        for (int b = 0; b < plan.Blocks; b++)
        {
            int k = plan.DataShards(b);
            int m = plan.ParityShards(b);
            if (m > 0)
            {
                _codec.Encode(
                    k,
                    m,
                    _data.AsSpan(plan.FirstDataShard(b) * s, k * s),
                    s,
                    _parity.AsSpan(plan.FirstParityShard(b) * s, m * s)
                );
            }
        }

        _plan = plan;
        _frame = frame;
        _reference = reference;
        _kind = kind;
        _frameBytes = bytes.Length;
        // Block 0 is the largest and has the most shards.
        _rounds = plan.DataShards(0) + plan.ParityShards(0);
        _round = 0;
        _block = 0;
        Remaining = plan.Packets;
    }

    // Round i sends shard i of every block that has one, in block order; the larger blocks come first, so a round's
    // data shards precede its parity shards.
    public bool TryNext(Span<byte> plaintext, out int length)
    {
        length = 0;
        while (Remaining > 0 && _round < _rounds)
        {
            int block = _block;
            int shard = _round;
            if (++_block == _plan.Blocks)
            {
                _block = 0;
                _round++;
            }
            int k = _plan.DataShards(block);
            int m = _plan.ParityShards(block);
            if (shard >= k + m)
            {
                continue;
            }

            int s = _plan.ShardBytes;
            ReadOnlySpan<byte> payload =
                shard < k
                    ? _data.AsSpan((_plan.FirstDataShard(block) + shard) * s, s)
                    : _parity.AsSpan((_plan.FirstParityShard(block) + shard - k) * s, s);
            int head = MediaWriter.WriteMediaHead(
                plaintext,
                _frame,
                (byte)block,
                (byte)_plan.Blocks,
                (byte)shard,
                (byte)k,
                (byte)m,
                _kind == FrameKind.Key,
                _kind == FrameKind.Recovery,
                _reference,
                (uint)_frameBytes,
                (ushort)s
            );
            payload.CopyTo(plaintext[head..]);
            length = head + s;
            Remaining--;
            return true;
        }
        return false;
    }

    private static FramePlan PlanShards(int shards, int shardBytes, double r, bool errorCorrection)
    {
        int blocks = (shards + MediaLimits.MaxBlockShards - 1) / MediaLimits.MaxBlockShards;
        int small = shards / blocks;
        return new FramePlan(
            shards,
            shardBytes,
            blocks,
            Parity(small + 1, r, errorCorrection),
            Parity(small, r, errorCorrection)
        );
    }

    // m = min(max(1, ⌈k × r⌉), 255 − k); the small allowance keeps k × r from rounding up past a whole number.
    private static int Parity(int k, double r, bool errorCorrection) =>
        errorCorrection ? Math.Min(Math.Max(1, (int)Math.Ceiling(k * r - 1e-9)), MediaLimits.MaxShards - k) : 0;
}
