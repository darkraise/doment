using Doment.Core.Seams;
using Doment.Core.Tests;
using Doment.Core.TestStream;
using Doment.Core.Transport;

namespace Doment.Simulation.Tests;

public sealed class SimulatedDecoderContract : VideoDecoderContract
{
    private readonly byte[] _bitstream = new byte[1024];

    protected override IVideoDecoder CreateDecoder() =>
        new SimulatedDecoder(new ManualClock(), TimeSpan.Zero, new SimulatedVideoFamily());

    protected override ReadOnlySpan<byte> Bitstream(uint frameNumber)
    {
        ReferenceFrames.Write(frameNumber, frameNumber, FrameKind.Key, _bitstream);
        return _bitstream;
    }
}

public sealed class TestDecoderContract : VideoDecoderContract
{
    private readonly byte[] _bitstream = new byte[1024];

    protected override IVideoDecoder CreateDecoder() => new TestDecoder(new ManualClock(), TimeSpan.Zero, new TestVideoFamily());

    protected override ReadOnlySpan<byte> Bitstream(uint frameNumber)
    {
        ReferenceFrames.Write(frameNumber, frameNumber, FrameKind.Key, _bitstream);
        return _bitstream;
    }
}

public sealed class SimulatedDecoderCases
{
    private static readonly VideoFormat Format = new(64, 64, 60);
    private readonly ManualClock _clock = new();
    private readonly SimulatedVideoFamily _family = new();
    private readonly byte[] _bitstream = new byte[1024];

    [Fact]
    public void DecodeTakesProcessingTimeAndKeepsTheFrameNumber()
    {
        using var decoder = new SimulatedDecoder(_clock, TimeSpan.FromMilliseconds(3), _family);
        Assert.Equal(CodecStatus.Ok, decoder.Start(Format));
        long began = _clock.Now;

        Assert.Equal(CodecStatus.Ok, decoder.Decode(42, Reference(42), out var frame));

        Assert.Equal(began + 3_000, _clock.Now);
        Assert.Equal(42u, frame.FrameNumber);
        Assert.Equal(64, frame.Width);
        Assert.Equal(64, frame.Height);
        Assert.NotNull(frame.Surface);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(64 * 64 * 4 - 1)]
    [InlineData(64 * 64 * 4)]
    [InlineData(64 * 64 * 4 + 1)]
    public void ABitstreamThatIsNoReferenceFrameIsInvalidData(int length)
    {
        using var decoder = new SimulatedDecoder(_clock, TimeSpan.Zero, _family);
        Assert.Equal(CodecStatus.Ok, decoder.Start(Format));

        Assert.Equal(CodecStatus.InvalidData, decoder.Decode(0, new byte[length], out _));
    }

    [Fact]
    public void DecodesReferenceFrames()
    {
        using var decoder = new SimulatedDecoder(_clock, TimeSpan.FromMilliseconds(3), _family);
        Assert.Equal(CodecStatus.Ok, decoder.Start(Format));
        byte[] reference = new byte[20_833];
        ReferenceFrames.Write(5, 4, FrameKind.Delta, reference);
        long began = _clock.Now;

        Assert.Equal(CodecStatus.Ok, decoder.Decode(5, reference, out var frame));

        Assert.Equal(began + 3_000, _clock.Now);
        Assert.Equal(5u, frame.FrameNumber);
        Assert.Equal(64, frame.Width);
        Assert.Equal(64, frame.Height);
        Assert.NotNull(frame.Surface);

        Assert.Equal(CodecStatus.InvalidData, decoder.Decode(6, reference, out _));
        byte[] changed = [.. reference];
        changed[^1] ^= 1;
        Assert.Equal(CodecStatus.InvalidData, decoder.Decode(5, changed, out _));

        Assert.Equal(CodecStatus.Ok, decoder.Decode(5, reference, out _));
    }

    [Fact]
    public void LoseDeviceOnceAtSurvivesRecreation()
    {
        var faults = new CodecFaults { LoseDeviceOnceAt = 10 };
        using var first = new SimulatedDecoder(_clock, TimeSpan.Zero, _family, faults);
        Assert.Equal(CodecStatus.Ok, first.Start(Format));
        for (uint n = 0; n < 10; n++)
        {
            Assert.Equal(CodecStatus.Ok, Decode(first, n));
        }

        Assert.Equal(CodecStatus.DeviceLost, Decode(first, 10));

        using var second = new SimulatedDecoder(_clock, TimeSpan.Zero, _family, faults, recreated: true);
        Assert.Equal(CodecStatus.Ok, second.Start(Format));
        Assert.Equal(CodecStatus.Ok, Decode(second, 10));
        Assert.Equal(CodecStatus.Ok, Decode(second, 11));
    }

    [Fact]
    public void LoseDeviceAlways()
    {
        using var decoder = new SimulatedDecoder(_clock, TimeSpan.Zero, _family, new CodecFaults { LoseDeviceAlways = true });
        Assert.Equal(CodecStatus.Ok, decoder.Start(Format));

        Assert.Equal(CodecStatus.DeviceLost, Decode(decoder, 0));
        Assert.Equal(CodecStatus.DeviceLost, Decode(decoder, 1));
    }

    [Fact]
    public void InvalidDataRange()
    {
        using var decoder = new SimulatedDecoder(
            _clock,
            TimeSpan.Zero,
            _family,
            new CodecFaults { InvalidDataFrom = 5, InvalidDataTo = 7 }
        );
        Assert.Equal(CodecStatus.Ok, decoder.Start(Format));

        var statuses = Enumerable.Range(3, 7).Select(n => Decode(decoder, (uint)n)).ToArray();

        CodecStatus[] expected =
        [
            CodecStatus.Ok,
            CodecStatus.Ok,
            CodecStatus.InvalidData,
            CodecStatus.InvalidData,
            CodecStatus.InvalidData,
            CodecStatus.Ok,
            CodecStatus.Ok,
        ];
        Assert.Equal(expected, statuses);
    }

    [Fact]
    public void StartAndRestartStatuses()
    {
        var faults = new CodecFaults { StartStatus = CodecStatus.Unavailable, RestartStatus = CodecStatus.Unavailable };
        using var first = new SimulatedDecoder(_clock, TimeSpan.Zero, _family, faults);
        using var recreated = new SimulatedDecoder(_clock, TimeSpan.Zero, _family, faults, recreated: true);
        var restartOnly = new CodecFaults { RestartStatus = CodecStatus.Unavailable };
        using var fresh = new SimulatedDecoder(_clock, TimeSpan.Zero, _family, restartOnly);
        using var again = new SimulatedDecoder(_clock, TimeSpan.Zero, _family, restartOnly, recreated: true);

        Assert.Equal(CodecStatus.Unavailable, first.Start(Format));
        Assert.Equal(CodecStatus.Unavailable, recreated.Start(Format));
        Assert.Equal(CodecStatus.Ok, fresh.Start(Format));
        Assert.Equal(CodecStatus.Unavailable, again.Start(Format));
    }

    [Fact]
    public void EachReleaseCountsOnTheFamily()
    {
        using var decoder = new SimulatedDecoder(_clock, TimeSpan.Zero, _family);
        Assert.Equal(CodecStatus.Ok, decoder.Start(Format));

        for (uint n = 0; n < 3; n++)
        {
            Assert.Equal(CodecStatus.Ok, decoder.Decode(n, Reference(n), out var frame));
            Assert.Equal(n, _family.Released);
            decoder.Release(frame);
            Assert.Equal(n + 1, _family.Released);
        }
    }

    private CodecStatus Decode(SimulatedDecoder decoder, uint frameNumber)
    {
        CodecStatus status = decoder.Decode(frameNumber, Reference(frameNumber), out var frame);
        if (status == CodecStatus.Ok)
        {
            decoder.Release(frame);
        }
        return status;
    }

    private byte[] Reference(uint frameNumber)
    {
        ReferenceFrames.Write(frameNumber, frameNumber, FrameKind.Key, _bitstream);
        return _bitstream;
    }
}
