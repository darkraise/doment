using Doment.Core;
using Doment.Core.Seams;

namespace Doment.Simulation;

public sealed class SimulatedEncoder(
    IMonotonicClock clock,
    TimeSpan processing,
    CodecFaults? faults = null,
    bool recreated = false
) : IVideoEncoder
{
    private readonly CodecFaults _faults = faults ?? new CodecFaults();
    private readonly long _processingTicks = Timeouts.Ticks(processing, clock.Frequency);
    private bool _started;
    private bool _lost;

    public EncoderCapabilities Capabilities { get; } = new(256, 256, 120);

    public CodecStatus Start(VideoFormat format)
    {
        if (
            format.Width < 1
            || format.Height < 1
            || format.FramesPerSecond < 1
            || format.Width > Capabilities.MaxWidth
            || format.Height > Capabilities.MaxHeight
            || format.FramesPerSecond > Capabilities.MaxFramesPerSecond
        )
        {
            return CodecStatus.Unsupported;
        }

        CodecStatus status = _faults.StartFor(recreated);
        _started = status == CodecStatus.Ok;
        return status;
    }

    public CodecStatus Encode(in CapturedFrame frame, Span<byte> destination, out int written)
    {
        written = 0;
        long began = clock.Now;
        if (!_started)
        {
            return CodecStatus.Unavailable;
        }

        if (_lost || _faults.LoseDeviceAlways)
        {
            return CodecStatus.DeviceLost;
        }

        int length = frame.Width * frame.Height * 4;
        if (frame.Surface is not SimulatedCapture.Surface || destination.Length < length)
        {
            return CodecStatus.Unsupported;
        }

        if (_faults.LoseNow(frame.Sequence))
        {
            _lost = true;
            return CodecStatus.DeviceLost;
        }

        if (_faults.InvalidAt(frame.Sequence))
        {
            return CodecStatus.InvalidData;
        }

        clock.WaitUntil(began + _processingTicks, CancellationToken.None);
        SyntheticPattern.Fill(frame.Sequence, frame.Width, frame.Height, destination);
        written = length;
        return CodecStatus.Ok;
    }

    public void Stop() => _started = false;

    public void Dispose() => _started = false;
}
