using Doment.Protocol.Media;
using Doment.Protocol.Skeleton;

namespace Doment.Simulation.Tests;

public sealed class PatternTests
{
    private const int Side = 64;
    private const int Bytes = Side * Side * 4;

    [Fact]
    public void PatternDetectsAnyChange()
    {
        var frame = new byte[Bytes];
        SyntheticPattern.Fill(7, Side, Side, frame);

        Assert.True(SyntheticPattern.Verify(7, Side, Side, frame));
        foreach (int index in new[] { 0, 1, 4095, 16383 })
        {
            byte[] changed = (byte[])frame.Clone();
            changed[index] ^= 0x01;
            Assert.False(SyntheticPattern.Verify(7, Side, Side, changed), $"byte {index} changed was accepted");
        }

        Assert.False(SyntheticPattern.Verify(8, Side, Side, frame));
        var other = new byte[Bytes];
        SyntheticPattern.Fill(8, Side, Side, other);
        Assert.NotEqual(frame, other);
    }

    [Fact]
    public void OddSizesFillAndVerifyEveryByte()
    {
        var frame = new byte[3 * 1 * 4];
        SyntheticPattern.Fill(2, 3, 1, frame);

        Assert.True(SyntheticPattern.Verify(2, 3, 1, frame));
        frame[^1] ^= 0x80;
        Assert.False(SyntheticPattern.Verify(2, 3, 1, frame));
    }

    [Fact]
    public void VerifyingSinkReportsCorrupt()
    {
        var sink = new VerifyingSink(new StreamParameters(10, 60, Side, Side));
        var frame = new byte[Bytes];
        SyntheticPattern.Fill(3, Side, Side, frame);

        Assert.True(sink.Frame(3, frame));

        byte[] changed = (byte[])frame.Clone();
        changed[100] ^= 0xFF;
        Assert.False(sink.Frame(3, changed));
        Assert.False(sink.Frame(3, frame.AsSpan(0, Bytes - 4)));
    }
}
