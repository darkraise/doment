using Doment.Core.Seams;
using Doment.Core.Tests;
using Doment.Core.TestStream;

namespace Doment.Simulation.Tests;

public sealed class SimulatedEncoderContract : VideoEncoderContract, IDisposable
{
    private readonly ManualClock _clock = new();
    private readonly SimulatedCapture _capture;

    public SimulatedEncoderContract()
    {
        _capture = new SimulatedCapture(new SimulatedScreen(_clock));
        _capture.Start(new CaptureFormat(64, 64, 60));
    }

    public void Dispose() => _capture.Dispose();

    // A new encoder's first frame is a key frame: four deltas of 20,000 kbit/s at 60 fps, 41,666 bytes each.
    protected override int FrameBytes => 4 * 41_666;

    protected override IVideoEncoder CreateEncoder() => new SimulatedEncoder(_clock, TimeSpan.Zero);

    protected override CapturedFrame NextFrame()
    {
        _capture.WaitFrame(TimeSpan.FromSeconds(2), CancellationToken.None, out var frame);
        return frame;
    }
}

public sealed class ReferenceEncoderContract : VideoEncoderContract, IDisposable
{
    private readonly ManualClock _clock = new();
    private readonly TestCapture _capture;

    public ReferenceEncoderContract()
    {
        _capture = new TestCapture(new TestScreen(_clock));
        _capture.Start(new CaptureFormat(64, 64, 60));
    }

    public void Dispose() => _capture.Dispose();

    // A new encoder's first frame is a key frame: four deltas of 20,000 kbit/s at 60 fps, 41,666 bytes each.
    protected override int FrameBytes => 4 * 41_666;

    protected override IVideoEncoder CreateEncoder() => new ReferenceEncoder(_clock, TimeSpan.Zero);

    protected override CapturedFrame NextFrame()
    {
        _capture.WaitFrame(TimeSpan.FromSeconds(2), CancellationToken.None, out var frame);
        return frame;
    }
}

public sealed class SimulatedEncoderCases : IDisposable
{
    private static readonly VideoFormat Format = new(64, 64, 60);
    private readonly ManualClock _clock = new();
    private readonly SimulatedCapture _capture;
    private readonly CapturedFrame _frame;
    private readonly byte[] _destination = new byte[4 * 41_666];

    public SimulatedEncoderCases()
    {
        _capture = new SimulatedCapture(new SimulatedScreen(_clock));
        _capture.Start(new CaptureFormat(64, 64, 60));
        _capture.WaitFrame(TimeSpan.FromSeconds(2), CancellationToken.None, out _frame);
    }

    public void Dispose() => _capture.Dispose();

    [Fact]
    public void EncodeTakesProcessingTimeAndWritesAReferenceFrame()
    {
        using var encoder = new SimulatedEncoder(_clock, TimeSpan.FromMilliseconds(5));
        Assert.Equal(CodecStatus.Ok, encoder.Start(Format));
        long began = _clock.Now;

        Assert.Equal(CodecStatus.Ok, encoder.Encode(_frame with { Sequence = 7 }, _destination, out int written));

        Assert.Equal(began + 5_000, _clock.Now);
        Assert.Equal(_destination.Length, written);
        Assert.True(ReferenceFrames.Verify(7, _destination.AsSpan(0, written)));

        // The frames after the first are deltas at the default 20,000 kbit/s.
        Assert.Equal(CodecStatus.Ok, encoder.Encode(_frame with { Sequence = 8 }, _destination, out written));
        Assert.Equal(41_666, written);
        Assert.True(ReferenceFrames.Verify(8, _destination.AsSpan(0, written)));
        Assert.False(ReferenceFrames.Verify(7, _destination.AsSpan(0, written)));
    }

    [Fact]
    public void ForeignSurfaceIsUnsupported()
    {
        using var encoder = new SimulatedEncoder(_clock, TimeSpan.Zero);
        Assert.Equal(CodecStatus.Ok, encoder.Start(Format));

        Assert.Equal(CodecStatus.Unsupported, encoder.Encode(_frame with { Surface = new Foreign() }, _destination, out _));
    }

    [Fact]
    public void LoseDeviceOnceAtSurvivesRecreation()
    {
        var faults = new CodecFaults { LoseDeviceOnceAt = 10 };
        using var first = new SimulatedEncoder(_clock, TimeSpan.Zero, faults);
        Assert.Equal(CodecStatus.Ok, first.Start(Format));
        for (long s = 0; s < 10; s++)
        {
            Assert.Equal(CodecStatus.Ok, Encode(first, s));
        }

        Assert.Equal(CodecStatus.DeviceLost, Encode(first, 10));

        using var second = new SimulatedEncoder(_clock, TimeSpan.Zero, faults, recreated: true);
        Assert.Equal(CodecStatus.Ok, second.Start(Format));
        Assert.Equal(CodecStatus.Ok, Encode(second, 10));
        Assert.Equal(CodecStatus.Ok, Encode(second, 11));
    }

    [Fact]
    public void LoseDeviceAlways()
    {
        using var encoder = new SimulatedEncoder(_clock, TimeSpan.Zero, new CodecFaults { LoseDeviceAlways = true });
        Assert.Equal(CodecStatus.Ok, encoder.Start(Format));

        Assert.Equal(CodecStatus.DeviceLost, Encode(encoder, 0));
        Assert.Equal(CodecStatus.DeviceLost, Encode(encoder, 1));
    }

    [Fact]
    public void InvalidDataRange()
    {
        using var encoder = new SimulatedEncoder(
            _clock,
            TimeSpan.Zero,
            new CodecFaults { InvalidDataFrom = 5, InvalidDataTo = 7 }
        );
        Assert.Equal(CodecStatus.Ok, encoder.Start(Format));

        var statuses = Enumerable.Range(3, 7).Select(s => Encode(encoder, s)).ToArray();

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
        using var first = new SimulatedEncoder(_clock, TimeSpan.Zero, faults);
        using var recreated = new SimulatedEncoder(_clock, TimeSpan.Zero, faults, recreated: true);
        using var restartOnly = new SimulatedEncoder(
            _clock,
            TimeSpan.Zero,
            new CodecFaults { RestartStatus = CodecStatus.Unavailable }
        );
        using var restartRecreated = new SimulatedEncoder(
            _clock,
            TimeSpan.Zero,
            new CodecFaults { RestartStatus = CodecStatus.Unavailable },
            recreated: true
        );

        Assert.Equal(CodecStatus.Unavailable, first.Start(Format));
        Assert.Equal(CodecStatus.Unavailable, recreated.Start(Format));
        Assert.Equal(CodecStatus.Ok, restartOnly.Start(Format));
        Assert.Equal(CodecStatus.Unavailable, restartRecreated.Start(Format));
    }

    private CodecStatus Encode(SimulatedEncoder encoder, long sequence) =>
        encoder.Encode(_frame with { Sequence = sequence }, _destination, out _);

    private sealed class Foreign : IFrameSurface { }
}
