using Doment.Core.TestStream;

namespace Doment.Simulation;

/// <summary>The simulated decoder and presenter family: decoded surfaces belong to it, not to a decoder instance.</summary>
public sealed class SimulatedVideoFamily
{
    /// <summary>Decoded frames released, by the decoder or the presenter.</summary>
    public long Released => Inner.Released;

    internal TestVideoFamily Inner { get; } = new();
}
