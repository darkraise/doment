using Doment.Core;
using Doment.Core.Seams;
using Doment.Core.TestStream;

namespace Doment.Simulation;

public sealed class SimulatedDecoder(
    IMonotonicClock clock,
    TimeSpan processing,
    SimulatedVideoFamily family,
    CodecFaults? faults = null,
    bool recreated = false
) : IVideoDecoder
{
    private readonly CodecFaults _faults = faults ?? new CodecFaults();
    private readonly long _processingTicks = Timeouts.Ticks(processing, clock.Frequency);
    private VideoFormat _format;
    private bool _started;
    private bool _lost;

    public DecoderCapabilities Capabilities { get; } = new(256, 256);

    public CodecStatus Start(VideoFormat format)
    {
        if (
            format.Width < 1
            || format.Height < 1
            || format.FramesPerSecond < 1
            || format.Width > Capabilities.MaxWidth
            || format.Height > Capabilities.MaxHeight
        )
        {
            return CodecStatus.Unsupported;
        }

        CodecStatus status = _faults.StartFor(recreated);
        _started = status == CodecStatus.Ok;
        _format = format;
        return status;
    }

    public CodecStatus Decode(uint frameNumber, ReadOnlySpan<byte> bitstream, out DecodedFrame frame)
    {
        frame = default;
        long began = clock.Now;
        if (!_started)
        {
            return CodecStatus.Unavailable;
        }

        if (_lost || _faults.LoseDeviceAlways)
        {
            return CodecStatus.DeviceLost;
        }

        if (_faults.LoseNow(frameNumber))
        {
            _lost = true;
            return CodecStatus.DeviceLost;
        }

        if (
            _faults.InvalidAt(frameNumber)
            || (bitstream.Length != _format.Width * _format.Height * 4 && !ReferenceFrames.Verify(frameNumber, bitstream))
        )
        {
            return CodecStatus.InvalidData;
        }

        clock.WaitUntil(began + _processingTicks, CancellationToken.None);
        frame = new DecodedFrame(frameNumber, _format.Width, _format.Height, family.Surface);
        return CodecStatus.Ok;
    }

    public void Release(in DecodedFrame frame) => family.Release(frame);

    public void Stop() => _started = false;

    public void Dispose() => _started = false;
}
