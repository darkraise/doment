namespace Doment.Core.TestStream;

/// <summary>The SplitMix64 stream the test stream's frame content and synthetic frame sizes draw from.</summary>
internal static class TestStreamRandom
{
    public static ulong Next(ref ulong state)
    {
        ulong z = state += 0x9E3779B97F4A7C15;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EB;
        return z ^ (z >> 31);
    }

    /// <summary>A double uniform in [0, 1) from the top 53 bits of the next output.</summary>
    public static double NextUnit(ref ulong state) => (Next(ref state) >> 11) * (1.0 / (1UL << 53));
}
