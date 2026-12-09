using Doment.Protocol.Media;

namespace Doment.Protocol.Tests;

public sealed class StreamParametersTests
{
    [Theory]
    [InlineData(1u, (ushort)60, (ushort)64, (ushort)64, 20000u, 100000u, false, true)]
    [InlineData(432000u, (ushort)60, (ushort)64, (ushort)64, 20000u, 100000u, false, true)]
    [InlineData(100u, (ushort)10, (ushort)64, (ushort)64, 20000u, 100000u, false, true)]
    [InlineData(100u, (ushort)120, (ushort)64, (ushort)64, 20000u, 100000u, false, true)]
    [InlineData(100u, (ushort)60, (ushort)1, (ushort)256, 20000u, 100000u, false, true)]
    [InlineData(100u, (ushort)60, (ushort)256, (ushort)1, 20000u, 100000u, false, true)]
    [InlineData(100u, (ushort)60, (ushort)64, (ushort)64, 500u, 500u, false, true)]
    [InlineData(100u, (ushort)60, (ushort)64, (ushort)64, 100000u, 100000u, true, true)]
    [InlineData(0u, (ushort)60, (ushort)64, (ushort)64, 20000u, 100000u, false, false)]
    [InlineData(432001u, (ushort)60, (ushort)64, (ushort)64, 20000u, 100000u, false, false)]
    [InlineData(100u, (ushort)60, (ushort)64, (ushort)64, 499u, 100000u, false, false)]
    [InlineData(100u, (ushort)60, (ushort)64, (ushort)64, 499u, 100000u, true, false)]
    [InlineData(100u, (ushort)60, (ushort)64, (ushort)64, 20000u, 100001u, false, false)]
    [InlineData(100u, (ushort)60, (ushort)64, (ushort)64, 100001u, 100001u, true, false)]
    [InlineData(100u, (ushort)60, (ushort)64, (ushort)64, 30000u, 20000u, false, false)]
    [InlineData(100u, (ushort)9, (ushort)64, (ushort)64, 20000u, 100000u, false, false)]
    [InlineData(100u, (ushort)121, (ushort)64, (ushort)64, 20000u, 100000u, false, false)]
    [InlineData(100u, (ushort)60, (ushort)0, (ushort)64, 20000u, 100000u, false, false)]
    [InlineData(100u, (ushort)60, (ushort)7681, (ushort)64, 20000u, 100000u, false, false)]
    [InlineData(100u, (ushort)60, (ushort)64, (ushort)0, 20000u, 100000u, false, false)]
    [InlineData(100u, (ushort)60, (ushort)64, (ushort)7681, 20000u, 100000u, false, false)]
    public void Bounds(
        uint frames,
        ushort fps,
        ushort width,
        ushort height,
        uint bitrateKbps,
        uint maxBitrateKbps,
        bool isFixed,
        bool expected
    )
    {
        var parameters = new StreamParameters(frames, fps, width, height, bitrateKbps, maxBitrateKbps, isFixed);

        Assert.Equal(expected, parameters.InBounds);
    }
}
