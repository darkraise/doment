using Doment.Core;
using Doment.Core.Seams;
using Doment.Core.TestStream;

namespace Doment.Simulation;

// The reference encoder with injected faults: a fault answers before the reference encoder sees the frame.
public sealed class SimulatedEncoder(
    IMonotonicClock clock,
    TimeSpan processing,
    CodecFaults? faults = null,
    bool recreated = false
) : IRequestEncoder
{
    private readonly CodecFaults _faults = faults ?? new CodecFaults();
    private readonly ReferenceEncoder _reference = new(clock, processing);
    private bool _started;
    private bool _lost;

    public EncoderCapabilities Capabilities => _reference.Capabilities;

    public CodecStatus Start(VideoFormat format)
    {
        CodecStatus status = _reference.Start(format);
        if (status != CodecStatus.Ok)
        {
            return status;
        }

        status = _faults.StartFor(recreated);
        _started = status == CodecStatus.Ok;
        if (!_started)
        {
            _reference.Stop();
        }

        return status;
    }

    public CodecStatus Encode(in CapturedFrame frame, Span<byte> destination, out int written)
    {
        CodecStatus status = Encode(frame, default, destination, out EncodedFrame encoded);
        written = encoded.Written;
        return status;
    }

    public CodecStatus Encode(
        in CapturedFrame frame,
        in FrameDirective directive,
        Span<byte> destination,
        out EncodedFrame encoded
    )
    {
        encoded = default;
        if (!_started)
        {
            return CodecStatus.Unavailable;
        }

        if (_lost || _faults.LoseDeviceAlways)
        {
            return CodecStatus.DeviceLost;
        }

        if (frame.Surface is not SimulatedCapture.Surface)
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

        return _reference.Encode(frame, directive, destination, out encoded);
    }

    public void Stop()
    {
        _started = false;
        _reference.Stop();
    }

    public void Dispose()
    {
        _started = false;
        _reference.Dispose();
    }
}
