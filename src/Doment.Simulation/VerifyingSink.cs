using Doment.Core.Transport;
using Doment.Protocol.Media;
using Doment.Protocol.Skeleton;

namespace Doment.Simulation;

public sealed class VerifyingSink(StreamParameters accepted) : IFrameSink
{
    public bool Frame(uint frameNumber, ReadOnlySpan<byte> bytes) =>
        bytes.Length == accepted.FrameBytes && SyntheticPattern.Verify(frameNumber, accepted.Width, accepted.Height, bytes);
}
