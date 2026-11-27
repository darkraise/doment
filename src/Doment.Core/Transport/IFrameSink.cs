namespace Doment.Core.Transport;

public interface IFrameSink
{
    bool Frame(uint frameNumber, ReadOnlySpan<byte> bytes);
}
