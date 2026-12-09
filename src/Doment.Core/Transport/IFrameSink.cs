namespace Doment.Core.Transport;

public interface IFrameSink
{
    bool Frame(uint frameNumber, ReadOnlySpan<byte> bytes);
}

public enum FrameVerdict
{
    Ok,
    Corrupt,
    OrderBroken,
    TimingBroken,
}
