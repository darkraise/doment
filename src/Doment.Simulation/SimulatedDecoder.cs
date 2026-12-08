using Doment.Core.Seams;
using Doment.Core.TestStream;

namespace Doment.Simulation;

/// <summary>The test stream's decoder with codec faults applied before each call reaches it.</summary>
public sealed class SimulatedDecoder(
    IMonotonicClock clock,
    TimeSpan processing,
    SimulatedVideoFamily family,
    CodecFaults? faults = null,
    bool recreated = false
) : IVideoDecoder
{
    private readonly CodecFaults _faults = faults ?? new CodecFaults();
    private readonly TestDecoder _inner = new(clock, processing, family.Inner);
    private bool _started;
    private bool _lost;

    public DecoderCapabilities Capabilities => _inner.Capabilities;

    public CodecStatus Start(VideoFormat format)
    {
        // The inner start comes first, so that an unsupported format is refused as such whatever the faults.
        CodecStatus status = _inner.Start(format);
        if (status != CodecStatus.Ok)
        {
            return status;
        }

        status = _faults.StartFor(recreated);
        _started = status == CodecStatus.Ok;
        if (!_started)
        {
            _inner.Stop();
        }

        return status;
    }

    public CodecStatus Decode(uint frameNumber, ReadOnlySpan<byte> bitstream, out DecodedFrame frame)
    {
        frame = default;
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

        if (_faults.InvalidAt(frameNumber))
        {
            return CodecStatus.InvalidData;
        }

        return _inner.Decode(frameNumber, bitstream, out frame);
    }

    public void Release(in DecodedFrame frame) => _inner.Release(frame);

    public void Stop()
    {
        _started = false;
        _inner.Stop();
    }

    public void Dispose()
    {
        _started = false;
        _inner.Dispose();
    }
}
