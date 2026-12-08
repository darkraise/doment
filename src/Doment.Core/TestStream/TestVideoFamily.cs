using Doment.Core.Seams;

namespace Doment.Core.TestStream;

/// <summary>The test stream's decoder and presenter family: decoded surfaces belong to it, not to a decoder instance.</summary>
public sealed class TestVideoFamily
{
    private long _released;

    /// <summary>Decoded frames released, by the decoder or the presenter.</summary>
    public long Released => Interlocked.Read(ref _released);

    internal IFrameSurface Surface { get; } = new FamilySurface();

    internal bool Owns(in DecodedFrame frame) => ReferenceEquals(frame.Surface, Surface);

    internal void Release(in DecodedFrame frame)
    {
        if (Owns(frame))
        {
            Interlocked.Increment(ref _released);
        }
    }

    private sealed class FamilySurface : IFrameSurface { }
}
