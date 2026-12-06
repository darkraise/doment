using Doment.Core.Seams;
using Doment.Core.Transport;
using Doment.Core.Transport.ErrorCorrection;
using Doment.Protocol.Media;

namespace Doment.Core.Tests;

public sealed class PacketiserTests
{
    [Theory]
    [InlineData(1, 1, 1, 1)]
    [InlineData(1144, 1, 1144, 1)]
    [InlineData(1145, 2, 573, 1)]
    [InlineData(228_800, 200, 1144, 1)]
    [InlineData(228_801, 201, 1139, 2)]
    [InlineData(286_000, 250, 1144, 2)]
    public void Plans(int frameBytes, int shards, int shardBytes, int blocks)
    {
        FramePlan plan = Packetiser.Plan(frameBytes, 0.25, errorCorrection: true);

        Assert.Equal(shards, plan.Shards);
        Assert.Equal(shardBytes, plan.ShardBytes);
        Assert.Equal(blocks, plan.Blocks);
        int data = 0;
        int parity = 0;
        for (int b = 0; b < plan.Blocks; b++)
        {
            int k = plan.DataShards(b);
            Assert.InRange(k, 1, MediaLimits.MaxBlockShards);
            Assert.Equal(Math.Min(Math.Max(1, (int)Math.Ceiling(k * 0.25)), 255 - k), plan.ParityShards(b));
            data += k;
            parity += plan.ParityShards(b);
        }
        Assert.Equal(shards, data);
        Assert.Equal(data + parity, plan.Packets);
        Assert.Equal(plan.Packets * (16 + 16 + 24 + shardBytes), plan.SealedBytes);

        FramePlan bare = Packetiser.Plan(frameBytes, 0.25, errorCorrection: false);
        Assert.Equal(shards, bare.Packets);
        for (int b = 0; b < bare.Blocks; b++)
        {
            Assert.Equal(0, bare.ParityShards(b));
        }
    }

    [Fact]
    public void PlanBlocksAndParity()
    {
        FramePlan split = Packetiser.Plan(228_801, 0.25, true);
        Assert.Equal(101, split.DataShards(0));
        Assert.Equal(100, split.DataShards(1));

        FramePlan full = Packetiser.Plan(228_800, 0.25, true);
        Assert.Equal(50, full.ParityShards(0));
        Assert.Equal(1, Packetiser.Plan(10, 0.25, true).ParityShards(0));

        FramePlan wide = Packetiser.Plan(250 * 1144, 0.25, true);
        Assert.Equal(125, wide.DataShards(0));
        Assert.Equal(125, wide.DataShards(1));

        Assert.Equal(0.10, Packetiser.ParityShare(0), 9);
        Assert.Equal(0.20, Packetiser.ParityShare(0.05), 9);
        Assert.Equal(0.50, Packetiser.ParityShare(0.5), 9);
    }

    [Fact]
    public void InterleavesAndParses()
    {
        const int FrameBytes = 300_000;
        const uint Frame = 77;
        var frame = new byte[FrameBytes];
        for (int i = 0; i < frame.Length; i++)
        {
            frame[i] = (byte)(i * 31 + 7);
        }
        var packetiser = new Packetiser(new ReedSolomon(), 400_000);
        FramePlan plan = Packetiser.Plan(FrameBytes, 0.2, true);

        packetiser.Load(Frame, frame, FrameKind.Key, Frame, 0.2, true);

        Assert.Equal(plan.Packets, packetiser.Remaining);
        var plaintext = new byte[MediaLimits.MaxPlaintext];
        var expected = new List<(int Block, int Shard)>();
        int rounds = 0;
        for (int b = 0; b < plan.Blocks; b++)
        {
            rounds = Math.Max(rounds, plan.DataShards(b) + plan.ParityShards(b));
        }
        for (int s = 0; s < rounds; s++)
        {
            for (int b = 0; b < plan.Blocks; b++)
            {
                if (s < plan.DataShards(b))
                {
                    expected.Add((b, s));
                }
            }
            for (int b = 0; b < plan.Blocks; b++)
            {
                if (s >= plan.DataShards(b) && s < plan.DataShards(b) + plan.ParityShards(b))
                {
                    expected.Add((b, s));
                }
            }
        }

        var rebuilt = new byte[plan.Shards * plan.ShardBytes];
        int index = 0;
        int blockStart = 0;
        var starts = new int[plan.Blocks];
        for (int b = 0; b < plan.Blocks; b++)
        {
            starts[b] = blockStart;
            blockStart += plan.DataShards(b);
        }
        while (packetiser.TryNext(plaintext, out int length))
        {
            Assert.InRange(length, 1, MediaLimits.MaxPlaintext);
            Assert.Equal(MediaRejection.None, MediaParser.Parse(plaintext.AsSpan(0, length), out MediaMessage m));
            Assert.Equal(MediaType.Media, m.Type);
            Assert.Equal(expected[index], (m.Block, m.Shard));
            Assert.Equal(Frame, m.Frame);
            Assert.Equal(plan.Blocks, m.Blocks);
            Assert.Equal(plan.DataShards(m.Block), m.DataShards);
            Assert.Equal(plan.ParityShards(m.Block), m.ParityShards);
            Assert.True(m.Key);
            Assert.False(m.Recovery);
            Assert.Equal(Frame, m.Reference);
            Assert.Equal((uint)FrameBytes, m.FrameBytes);
            Assert.Equal(plan.ShardBytes, m.Payload.Length);
            if (m.Shard < m.DataShards)
            {
                m.Payload.CopyTo(rebuilt.AsSpan((starts[m.Block] + m.Shard) * plan.ShardBytes));
            }
            index++;
            Assert.Equal(plan.Packets - index, packetiser.Remaining);
        }

        Assert.Equal(expected.Count, index);
        Assert.Equal(frame, rebuilt[..FrameBytes]);
        Assert.All(rebuilt[FrameBytes..], b => Assert.Equal(0, b));
    }

    [Fact]
    public void ParityRebuildsLostData()
    {
        const int FrameBytes = 5000;
        var frame = new byte[FrameBytes];
        for (int i = 0; i < frame.Length; i++)
        {
            frame[i] = (byte)(i * 13 + 1);
        }
        var codec = new ReedSolomon();
        var packetiser = new Packetiser(codec, FrameBytes);
        FramePlan plan = Packetiser.Plan(FrameBytes, 0.5, true);
        int k = plan.DataShards(0);
        int m = plan.ParityShards(0);
        var shards = new byte[(k + m) * plan.ShardBytes];
        var present = new bool[k + m];
        var plaintext = new byte[MediaLimits.MaxPlaintext];

        packetiser.Load(3, frame, FrameKind.Delta, 2, 0.5, true);
        while (packetiser.TryNext(plaintext, out int length))
        {
            Assert.Equal(MediaRejection.None, MediaParser.Parse(plaintext.AsSpan(0, length), out MediaMessage media));
            Assert.False(media.Key);
            Assert.Equal(2u, media.Reference);
            // Lose the first m shards: data only.
            if (media.Shard >= m)
            {
                media.Payload.CopyTo(shards.AsSpan(media.Shard * plan.ShardBytes));
                present[media.Shard] = true;
            }
        }

        Assert.True(codec.Decode(k, m, shards, plan.ShardBytes, present));
        Assert.Equal(frame, shards[..FrameBytes]);
    }

    [Theory]
    [InlineData(500, 0.10)]
    [InlineData(500, 0.50)]
    [InlineData(8000, 0.10)]
    [InlineData(8000, 0.50)]
    [InlineData(20000, 0.10)]
    [InlineData(20000, 0.50)]
    [InlineData(100000, 0.10)]
    [InlineData(100000, 0.50)]
    public void EncoderTargetFits(int kbps, double r)
    {
        const int Fps = 120;
        long target = kbps * 1000L / 8;
        foreach (bool key in new[] { false, true })
        {
            foreach (bool errorCorrection in new[] { true, false })
            {
                double budget = (double)target / Fps * (key ? 4 : 1);
                int f = Packetiser.MaxFrameBytes(target, Fps, r, errorCorrection, key);

                Assert.True(f > 0);
                Assert.True(Packetiser.Plan(f, r, errorCorrection).SealedBytes <= budget);
                Assert.True(Packetiser.Plan(f + 1, r, errorCorrection).SealedBytes > budget);
                // The largest fit, not merely a fit: no larger frame up to twice the size fits either.
                for (int larger = f + 1; larger <= 2 * f; larger++)
                {
                    Assert.True(Packetiser.Plan(larger, r, errorCorrection).SealedBytes > budget);
                }
            }
        }
    }
}
