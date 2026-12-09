using Doment.Core.Seams;

namespace Doment.Core.TestStream;

/// <summary>Decodes reference frames only, taking the processing time for each.</summary>
public sealed class TestDecoder(IMonotonicClock clock, TimeSpan processing, TestVideoFamily family) : IVideoDecoder
{
    private readonly long _processingTicks = Timeouts.Ticks(processing, clock.Frequency);
    private VideoFormat _format;
    private bool _started;

    public DecoderCapabilities Capabilities { get; } = new(7680, 7680);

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

        _started = true;
        _format = format;
        return CodecStatus.Ok;
    }

    public CodecStatus Decode(uint frameNumber, ReadOnlySpan<byte> bitstream, out DecodedFrame frame)
    {
        frame = default;
        long began = clock.Now;
        if (!_started)
        {
            return CodecStatus.Unavailable;
        }

        if (!ReferenceFrames.Verify(frameNumber, bitstream))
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
