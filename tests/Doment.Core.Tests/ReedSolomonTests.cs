using System.Diagnostics;
using Doment.Core.Transport.ErrorCorrection;

namespace Doment.Core.Tests;

// Throughput times the codec, so the class runs alone, after the parallel tests.
[Collection(TimedGroup.Name)]
public sealed class ReedSolomonTests
{
    private const int ErasureSets = 3;

    [Fact]
    public void AnyKShardsRebuild()
    {
        const int shardBytes = 37;
        var codec = new ReedSolomon();
        var shards = new byte[ReedSolomon.MaxShards * shardBytes];
        var original = new byte[ReedSolomon.MaxShards * shardBytes];
        var present = new bool[ReedSolomon.MaxShards];
        var order = new int[ReedSolomon.MaxShards];

        for (int k = 1; k <= 200; k++)
        {
            int maxParity = Math.Min((k + 1) / 2, ReedSolomon.MaxShards - k);
            for (int m = 1; m <= maxParity; m++)
            {
                ulong state = (ulong)(k * 1000 + m);
                Span<byte> data = original.AsSpan(0, k * shardBytes);
                Fill(data, ref state);
                codec.Encode(k, m, data, shardBytes, original.AsSpan(k * shardBytes, m * shardBytes));

                for (int set = 0; set < ErasureSets; set++)
                {
                    original.AsSpan(0, (k + m) * shardBytes).CopyTo(shards);
                    Erase(k + m, m, present, order, ref state);
                    for (int t = 0; t < k + m; t++)
                    {
                        if (!present[t])
                        {
                            shards.AsSpan(t * shardBytes, shardBytes).Fill(0xA5);
                        }
                    }

                    Assert.True(codec.Decode(k, m, shards, shardBytes, present), $"k {k}, m {m}, set {set}");
                    Assert.True(
                        data.SequenceEqual(shards.AsSpan(0, k * shardBytes)),
                        $"k {k}, m {m}, set {set}: data differs after decoding"
                    );
                }
            }
        }
    }

    [Fact]
    public void TooFewShardsFail()
    {
        const int k = 10;
        const int m = 3;
        const int shardBytes = 64;
        var codec = new ReedSolomon();
        var shards = new byte[(k + m) * shardBytes];
        ulong state = 7;
        Fill(shards.AsSpan(0, k * shardBytes), ref state);
        codec.Encode(k, m, shards.AsSpan(0, k * shardBytes), shardBytes, shards.AsSpan(k * shardBytes));
        var present = new bool[k + m];
        Array.Fill(present, true);
        present[0] = false;
        present[4] = false;
        present[9] = false;
        present[11] = false;
        byte[] before = [.. shards];

        Assert.False(codec.Decode(k, m, shards, shardBytes, present));
        for (int t = 0; t < k + m; t++)
        {
            if (present[t])
            {
                Assert.True(
                    before.AsSpan(t * shardBytes, shardBytes).SequenceEqual(shards.AsSpan(t * shardBytes, shardBytes)),
                    $"present shard {t} changed"
                );
            }
        }
    }

    [Fact]
    public void KnownParity()
    {
        var codec = new ReedSolomon();
        byte[] parity = new byte[1];

        codec.Encode(2, 1, [0x01, 0x02], 1, parity);

        // C[0][0] = 1 / 2 = 0x8E and C[0][1] = 1 / 3 = 0xF4 over 0x11D; 0x8E · 1 ⊕ 0xF4 · 2 = 0x7B.
        Assert.Equal(0x7B, parity[0]);
    }

    [Fact]
    public void Throughput()
    {
#if DEBUG
        Assert.Skip("the throughput bounds hold for Release builds only");
#endif
        const int k = 200;
        const int m = 50;
        const int shardBytes = 1144;
        const int runs = 20;
        var codec = new ReedSolomon();
        var shards = new byte[(k + m) * shardBytes];
        ulong state = 42;
        Fill(shards.AsSpan(0, k * shardBytes), ref state);
        var present = new bool[k + m];
        Array.Fill(present, true);
        present.AsSpan(0, m).Clear();
        var encodeTicks = new long[runs];
        var decodeTicks = new long[runs];

        // One second of a 100,000 kbit/s stream at r = 0.25: 12,500,000 bytes in 55 blocks of up to 200 shards.
        const int secondBytes = 12_500_000;
        int secondShards = (secondBytes + shardBytes - 1) / shardBytes;
        int blocks = (secondShards + k - 1) / k;
        var second = new byte[secondShards * shardBytes];
        Fill(second, ref state);
        var secondParity = new byte[m * shardBytes];

        Encode(codec, shards, k, m, shardBytes);
        codec.Decode(k, m, shards, shardBytes, present);
        EncodeSecond(codec, second, secondParity, secondShards, blocks, shardBytes);

        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int run = 0; run < runs; run++)
        {
            long start = Stopwatch.GetTimestamp();
            Encode(codec, shards, k, m, shardBytes);
            encodeTicks[run] = Stopwatch.GetTimestamp() - start;
        }
        for (int run = 0; run < runs; run++)
        {
            long start = Stopwatch.GetTimestamp();
            Assert.True(codec.Decode(k, m, shards, shardBytes, present));
            decodeTicks[run] = Stopwatch.GetTimestamp() - start;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;

        // The process's CPU time bounds the thread's from above: the test runs alone in its collection.
        TimeSpan cpuBefore = Environment.CpuUsage.TotalTime;
        long secondAllocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        EncodeSecond(codec, second, secondParity, secondShards, blocks, shardBytes);
        allocated += GC.GetAllocatedBytesForCurrentThread() - secondAllocatedBefore;
        TimeSpan secondCpu = Environment.CpuUsage.TotalTime - cpuBefore;

        double encodeMs = MedianMilliseconds(encodeTicks);
        double decodeMs = MedianMilliseconds(decodeTicks);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"encode k 200 m 50 median {encodeMs:F3} ms; decode 50 erasures median {decodeMs:F3} ms; "
                + $"one second at 100,000 kbit/s, r 0.25: {secondCpu.TotalMilliseconds:F1} ms CPU; allocated {allocated} bytes"
        );
        Assert.True(encodeMs <= 2, $"encode median {encodeMs:F3} ms exceeds 2 ms");
        Assert.True(decodeMs <= 4, $"decode median {decodeMs:F3} ms exceeds 4 ms");
        Assert.True(secondCpu.TotalMilliseconds < 250, $"one second's encoding took {secondCpu.TotalMilliseconds:F1} ms CPU");
        Assert.Equal(0, allocated);
    }

    private static void Encode(ReedSolomon codec, byte[] shards, int k, int m, int shardBytes) =>
        codec.Encode(k, m, shards.AsSpan(0, k * shardBytes), shardBytes, shards.AsSpan(k * shardBytes, m * shardBytes));

    private static void EncodeSecond(ReedSolomon codec, byte[] second, byte[] parity, int shards, int blocks, int shardBytes)
    {
        int first = 0;
        for (int block = 0; block < blocks; block++)
        {
            int k = shards / blocks + (block < shards % blocks ? 1 : 0);
            int m = Math.Min(Math.Max(1, (k + 3) / 4), ReedSolomon.MaxShards - k);
            codec.Encode(k, m, second.AsSpan(first * shardBytes, k * shardBytes), shardBytes, parity);
            first += k;
        }
    }

    private static double MedianMilliseconds(long[] ticks)
    {
        Array.Sort(ticks);
        return ticks[ticks.Length / 2] * 1000.0 / Stopwatch.Frequency;
    }

    private static void Erase(int total, int count, bool[] present, int[] order, ref ulong state)
    {
        for (int t = 0; t < total; t++)
        {
            order[t] = t;
            present[t] = true;
        }
        for (int t = 0; t < count; t++)
        {
            int pick = t + (int)(Next(ref state) % (ulong)(total - t));
            (order[t], order[pick]) = (order[pick], order[t]);
            present[order[t]] = false;
        }
    }

    private static void Fill(Span<byte> bytes, ref ulong state)
    {
        for (int i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)Next(ref state);
        }
    }

    private static ulong Next(ref ulong state)
    {
        ulong z = state += 0x9E3779B97F4A7C15;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EB;
        return z ^ (z >> 31);
    }
}
