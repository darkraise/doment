namespace Doment.Core.Transport;

public interface IFrameSink
{
    void Start(int framesPerSecond);

    FrameVerdict Frame(uint frameNumber, ReadOnlySpan<byte> bytes);
}

public enum FrameVerdict
{
    Ok,
    Corrupt,
    OrderBroken,
    TimingBroken,
}
