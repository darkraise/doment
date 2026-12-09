using Doment.Core.Seams;
using Doment.Core.Transport;
using Doment.Core.Transport.ErrorCorrection;
using Doment.Protocol.Media;

namespace Doment.Core.Tests;

public sealed class FrameAssemblerTests
{
    private const long Frequency = 1_000_000_000;
    private const long Ms = Frequency / 1000;

    // 3,000 bytes at r 0.5: one block of k 3, m 2, shards of 1,000 bytes.
    private const int SmallFrame = 3000;

    [Fact]
    public void CompletesWithAndWithoutParity()
    {
        byte[] original = Bytes(300_000, 3);
        List<byte[]> packets = Packets(5, original, FrameKind.Key, 5, 0.2);
        FramePlan plan = Packetiser.Plan(original.Length, 0.2, true);

        foreach (bool lose in new[] { false, true })
        {
            var assembler = new FrameAssembler(new ReedSolomon(), 400_000, Frequency);
            ulong number = 0;
            foreach (byte[] packet in packets)
            {
                Parse(packet, out MediaMessage m);
                if (lose && m.Shard < m.ParityShards)
                {
                    continue;
                }
                // Parity still arriving after the frame completed is a duplicate of a finished frame.
                AssembleStatus status = Add(assembler, packet, number++, 0);
                Assert.True(status is AssembleStatus.Accepted or AssembleStatus.Duplicate, status.ToString());
            }

            Assert.True(assembler.TryTakeComplete(out AssembledFrame frame));
            Assert.Equal(5u, frame.Frame);
            Assert.True(frame.Key);
            Assert.False(frame.Recovery);
            Assert.Equal(5u, frame.Reference);
            Assert.Equal(lose, frame.UsedParity);
            Assert.Equal(original.Length, frame.Bytes.Length);
            Assert.True(frame.Bytes.SequenceEqual(original));
            Assert.Equal(0, frame.FirstPacketAt);
            Assert.False(assembler.TryTakeComplete(out _));
            Assert.False(assembler.TryTakeLost(out _));
            Assert.True(assembler.TryRead(5, out AssembledFrame again));
            Assert.True(again.Bytes.SequenceEqual(original));
            Assert.Equal(lose, again.UsedParity);
            assembler.Release(5);
            Assert.False(assembler.TryRead(5, out _));
        }
        Assert.Equal(2, plan.Blocks);
    }

    [Fact]
    public void LossTimer()
    {
        List<byte[]> one = Packets(1, Bytes(SmallFrame, 1), FrameKind.Key, 1, 0.5);
        List<byte[]> two = Packets(2, Bytes(SmallFrame, 2), FrameKind.Delta, 1, 0.5);

        // Packets of one frame keep arriving over 20 ms and nothing of a later frame comes: never lost.
        var a = new FrameAssembler(new ReedSolomon(), SmallFrame, Frequency);
        Add(a, one[0], 0, 0);
        Add(a, one[1], 1, 20 * Ms);
        a.Advance(1000 * Ms);
        Assert.False(a.TryTakeLost(out _));

        // A later frame's first packet at 10 ms starts the timer: lost exactly at 15 ms.
        var b = new FrameAssembler(new ReedSolomon(), SmallFrame, Frequency);
        Add(b, one[0], 0, 0);
        Add(b, one[1], 1, 1 * Ms);
        Add(b, two[0], 2, 10 * Ms);
        Assert.Equal(5 * Ms, b.LossTimerTicks);
        b.Advance(15 * Ms - 1);
        Assert.False(b.TryTakeLost(out _));
        b.Advance(15 * Ms);
        Assert.True(b.TryTakeLost(out uint lost));
        Assert.Equal(1u, lost);
        Assert.False(b.TryTakeLost(out _));
        // Frame 2 has no later frame: it is never lost, and frame numbers that got no packet are never reported.
        b.Advance(5000 * Ms);
        Assert.False(b.TryTakeLost(out _));

        // With no later Media, a later frame's Timing starts the timer at its arrival.
        var c = new FrameAssembler(new ReedSolomon(), SmallFrame, Frequency);
        Add(c, one[0], 0, 0);
        c.OnTiming(4, 7 * Ms);
        c.Advance(12 * Ms - 1);
        Assert.False(c.TryTakeLost(out _));
        c.Advance(12 * Ms);
        Assert.True(c.TryTakeLost(out lost));
        Assert.Equal(1u, lost);

        // A packet 4 ms behind a higher packet number makes the timer 8 ms; a second without reordering, 5 ms.
        var d = new FrameAssembler(new ReedSolomon(), SmallFrame, Frequency);
        Add(d, one[1], 10, 0);
        Add(d, one[0], 9, 4 * Ms);
        Assert.Equal(8 * Ms, d.LossTimerTicks);
        Add(d, two[0], 11, 10 * Ms);
        d.Advance(18 * Ms - 1);
        Assert.False(d.TryTakeLost(out _));
        d.Advance(18 * Ms);
        Assert.True(d.TryTakeLost(out lost));
        Assert.Equal(1u, lost);
        d.Advance(4 * Ms + Frequency - 1);
        Assert.Equal(8 * Ms, d.LossTimerTicks);
        d.Advance(4 * Ms + Frequency);
        Assert.Equal(5 * Ms, d.LossTimerTicks);
    }

    [Theory]
    [InlineData("k")]
    [InlineData("m")]
    [InlineData("blocks")]
    [InlineData("frameBytes")]
    [InlineData("shardBytes")]
    [InlineData("flags")]
    [InlineData("reference")]
    public void DropsInconsistent(string field)
    {
        var assembler = new FrameAssembler(new ReedSolomon(), SmallFrame, Frequency);
        Assert.Equal(AssembleStatus.Accepted, Add(assembler, Media(1, 0), 0, 0));

        byte[] packet = field switch
        {
            "k" => Media(1, 1, k: 4),
            "m" => Media(1, 1, m: 3),
            "blocks" => Media(1, 1, blocks: 2),
            "frameBytes" => Media(1, 1, frameBytes: SmallFrame - 1),
            "shardBytes" => Media(1, 1, shardBytes: 999),
            "flags" => Media(1, 1, key: true),
            _ => Media(1, 1, reference: 5),
        };

        Assert.Equal(AssembleStatus.Inconsistent, Add(assembler, packet, 1, 0));
        Assert.Equal(AssembleStatus.Accepted, Add(assembler, Media(1, 1), 2, 0));
    }

    [Fact]
    public void DropsAParityCountAfterAFirstPacketWithNone()
    {
        var assembler = new FrameAssembler(new ReedSolomon(), SmallFrame, Frequency);
        Assert.Equal(AssembleStatus.Accepted, Add(assembler, Media(1, 0, m: 0), 0, 0));

        Assert.Equal(AssembleStatus.Inconsistent, Add(assembler, Media(1, 1, m: 3), 1, 0));
        Assert.Equal(AssembleStatus.Accepted, Add(assembler, Media(1, 1, m: 0), 2, 0));
    }

    [Fact]
    public void DropsStaleAndDuplicate()
    {
        var assembler = new FrameAssembler(new ReedSolomon(), SmallFrame, Frequency);
        Assert.Equal(AssembleStatus.Accepted, Add(assembler, Media(100, 0), 0, 0));
        Assert.Equal(AssembleStatus.Duplicate, Add(assembler, Media(100, 0), 1, 0));
        Assert.Equal(AssembleStatus.Stale, Add(assembler, Media(36, 0), 2, 0));
        Assert.Equal(AssembleStatus.Accepted, Add(assembler, Media(37, 0), 3, 0));
    }

    [Fact]
    public void EndOfStreamLosesWhatIsIncomplete()
    {
        var assembler = new FrameAssembler(new ReedSolomon(), SmallFrame, Frequency);
        for (byte shard = 0; shard < 3; shard++)
        {
            Assert.Equal(AssembleStatus.Accepted, Add(assembler, Media(1, shard), shard, 0));
        }
        Assert.Equal(AssembleStatus.Accepted, Add(assembler, Media(2, 0), 3, 0));
        Assert.Equal(AssembleStatus.Accepted, Add(assembler, Media(3, 0), 4, 0));
        Assert.Equal(AssembleStatus.Accepted, Add(assembler, Media(4, 0), 5, 0));

        // Frame 4 is the newest: no later packet starts its loss timer, so time alone never loses it.
        assembler.Advance(1000 * Ms);
        Assert.True(assembler.TryTakeLost(out uint lost));
        Assert.Equal(2u, lost);
        Assert.True(assembler.TryTakeLost(out lost));
        Assert.Equal(3u, lost);
        Assert.False(assembler.TryTakeLost(out _));
        Assert.Equal(long.MaxValue, assembler.NextDue);

        assembler.EndOfStream();

        Assert.True(assembler.TryTakeLost(out lost));
        Assert.Equal(4u, lost);
        Assert.False(assembler.TryTakeLost(out _));
        Assert.Equal(AssembleStatus.Duplicate, Add(assembler, Media(4, 1), 6, 1000 * Ms));
        Assert.True(assembler.TryTakeComplete(out AssembledFrame complete));
        Assert.Equal(1u, complete.Frame);
        assembler.EndOfStream();
        Assert.False(assembler.TryTakeLost(out _));
    }

    [Fact]
    public void EightBuffers()
    {
        var assembler = new FrameAssembler(new ReedSolomon(), SmallFrame, Frequency);
        for (uint f = 1; f <= 8; f++)
        {
            Assert.Equal(AssembleStatus.Accepted, Add(assembler, Media(f, 0), f, 0));
        }
        Assert.False(assembler.TryTakeLost(out _));

        Assert.Equal(AssembleStatus.Accepted, Add(assembler, Media(9, 0), 9, 0));

        Assert.True(assembler.TryTakeLost(out uint lost));
        Assert.Equal(1u, lost);
        Assert.False(assembler.TryTakeLost(out _));
        Assert.Equal(AssembleStatus.Duplicate, Add(assembler, Media(1, 1), 10, 0));
    }

    private static AssembleStatus Add(FrameAssembler assembler, byte[] packet, ulong number, long now)
    {
        Parse(packet, out MediaMessage m);
        return assembler.Add(m, number, now);
    }

    private static void Parse(byte[] packet, out MediaMessage m) =>
        Assert.Equal(MediaRejection.None, MediaParser.Parse(packet, out m));

    private static byte[] Media(
        uint frame,
        byte shard,
        byte k = 3,
        byte m = 2,
        byte blocks = 1,
        uint frameBytes = SmallFrame,
        ushort shardBytes = 1000,
        bool key = false,
        uint reference = 0
    )
    {
        var packet = new byte[MediaLimits.MediaHeaderBytes + shardBytes];
        MediaWriter.WriteMediaHead(packet, frame, 0, blocks, shard, k, m, key, false, reference, frameBytes, shardBytes);
        return packet;
    }

    private static List<byte[]> Packets(uint frame, byte[] bytes, FrameKind kind, uint reference, double r)
    {
        var packetiser = new Packetiser(new ReedSolomon(), bytes.Length);
        packetiser.Load(frame, bytes, kind, reference, r, true);
        var plaintext = new byte[MediaLimits.MaxPlaintext];
        var packets = new List<byte[]>();
        while (packetiser.TryNext(plaintext, out int length))
        {
            packets.Add(plaintext[..length]);
        }
        return packets;
    }

    private static byte[] Bytes(int length, int seed)
    {
        var bytes = new byte[length];
        for (int i = 0; i < length; i++)
        {
            bytes[i] = (byte)(i * 29 + seed);
        }
        return bytes;
    }
}
