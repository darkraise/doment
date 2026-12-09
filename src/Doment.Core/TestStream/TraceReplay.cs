using Doment.Core.Seams;

namespace Doment.Core.TestStream;

/// <summary>
/// The recorded source (media sources spec, section 6): plays a trace's sizes from its first frame, wrapping, scaled
/// by the current budget over the trace's own.
/// </summary>
public sealed class TraceReplay : IFrameSizes
{
    private readonly int[] _sizes;
    private readonly int[] _keySizes;
    private readonly long _traceBudget;
    private int _position;
    private int _key;

    public TraceReplay(Trace trace)
    {
        ArgumentNullException.ThrowIfNull(trace);
        _sizes = trace.Sizes;
        _keySizes = [.. trace.Sizes.Where((_, i) => trace.Key[i])];
        if (_keySizes.Length == 0)
        {
            throw new ArgumentException("the trace has no key frame", nameof(trace));
        }
        _traceBudget = trace.BudgetBytes;
    }

    public int Next(FrameKind kind, int budgetBytes)
    {
        int size;
        if (kind == FrameKind.Key)
        {
            size = Math.Max(budgetBytes, Scaled(_keySizes[_key], budgetBytes));
            _key = (_key + 1) % _keySizes.Length;
        }
        else
        {
            size = Scaled(_sizes[_position], budgetBytes);
        }
        _position = (_position + 1) % _sizes.Length;
        return size;
    }

    // size × budget ÷ trace budget, rounded half away from zero, in integers so that a scale of exactly one or one half
    // gives the recorded or halved size.
    private int Scaled(int size, int budgetBytes) =>
        (int)Math.Min(int.MaxValue, (2L * size * budgetBytes + _traceBudget) / (2 * _traceBudget));
}
