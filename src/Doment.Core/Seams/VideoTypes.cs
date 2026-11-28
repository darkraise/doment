namespace Doment.Core.Seams;

public readonly record struct VideoFormat(int Width, int Height, int FramesPerSecond);

public enum CodecStatus
{
    Ok,
    InvalidData,
    DeviceLost,
    Unavailable,
    Unsupported,
}

public enum PresentStatus
{
    Ok,
    Timeout,
    Stopped,
    DeviceLost,
}

public readonly record struct EncoderCapabilities(int MaxWidth, int MaxHeight, int MaxFramesPerSecond);

public readonly record struct DecoderCapabilities(int MaxWidth, int MaxHeight);

public readonly record struct PresenterCapabilities(int MinRefreshHz, int MaxRefreshHz);

public readonly record struct DecodedFrame(uint FrameNumber, int Width, int Height, IFrameSurface Surface);

public readonly record struct RefreshEvent(long Index, long Ticks, uint FrameNumber, bool IsNew);
