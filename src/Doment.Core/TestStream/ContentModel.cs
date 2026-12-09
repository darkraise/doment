using Doment.Core.Seams;

namespace Doment.Core.TestStream;

/// <summary>A synthetic content model: its activity states and its key-frame size relative to the budget.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Performance",
    "CA1819",
    Justification = "The field types are fixed by the media sources plan's Contracts; a model is built once."
)]
public sealed record ContentModelData(string Name, ContentState[] States, double KeyRelative);

/// <summary>
/// One activity state: the quantiles of its frame size ÷ budget at <see cref="ContentModel.QuantileLevels"/>, its
/// mean dwell in frames and the probability of moving to each state, by index, when the dwell ends.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Performance",
    "CA1819",
    Justification = "The field types are fixed by the media sources plan's Contracts; a model is built once."
)]
public sealed record ContentState(string Label, double[] Quantiles, double MeanDwell, double[] Transitions);

/// <summary>
/// The synthetic source (media sources spec, section 5): frame sizes drawn from the current state's quantiles, states
/// that last a bounded random dwell, all from one SplitMix64 stream seeded by the caller.
/// </summary>
public sealed class ContentModel : IFrameSizes
{
    /// <summary>The cumulative probability of each entry of <see cref="ContentState.Quantiles"/>.</summary>
    public static IReadOnlyList<double> QuantileLevels => Levels;

    private static readonly double[] Levels = [0, 0.1, 0.2, 0.3, 0.4, 0.5, 0.6, 0.7, 0.8, 0.9, 0.99, 0.995, 0.999, 1];

    private readonly ContentState[] _states;
    private readonly double _keyRelative;
    private ulong _random;
    private int _state;
    private long _remaining;

    public ContentModel(ContentModelData data, ulong seed)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.States.Length == 0)
        {
            throw new ArgumentException("a content model needs at least one state", nameof(data));
        }
        foreach (ContentState state in data.States)
        {
            if (
                state.Quantiles.Length != Levels.Length
                || state.Transitions.Length != data.States.Length
                || state.Transitions.Sum() <= 0
                || state.MeanDwell <= 0
            )
            {
                throw new ArgumentException($"content state {state.Label} is malformed", nameof(data));
            }
        }

        _states = data.States;
        _keyRelative = data.KeyRelative;
        _random = seed;
        Enter(0);
    }

    public string CurrentState => _states[_state].Label;

    public int Next(FrameKind kind, int budgetBytes)
    {
        int size =
            kind == FrameKind.Key
                ? Math.Max(budgetBytes, Bytes(_keyRelative, budgetBytes))
                : Bytes(Draw(_states[_state].Quantiles), budgetBytes);
        if (--_remaining == 0)
        {
            Enter(NextState());
        }
        return size;
    }

    private void Enter(int state)
    {
        _state = state;
        double dwell = _states[state].MeanDwell * (0.5 + TestStreamRandom.NextUnit(ref _random));
        _remaining = Math.Max(1, (long)Math.Floor(dwell + 0.5));
    }

    private int NextState()
    {
        double[] transitions = _states[_state].Transitions;
        double u = TestStreamRandom.NextUnit(ref _random) * transitions.Sum();
        int last = 0;
        for (int i = 0; i < transitions.Length; i++)
        {
            if (transitions[i] <= 0)
            {
                continue;
            }
            last = i;
            u -= transitions[i];
            if (u < 0)
            {
                return i;
            }
        }
        return last;
    }

    // Inverse transform: the unit draw falls between two levels, and the size ÷ budget is interpolated linearly
    // between their quantiles.
    private double Draw(double[] quantiles)
    {
        double u = TestStreamRandom.NextUnit(ref _random);
        int j = 0;
        while (u >= Levels[j + 1])
        {
            j++;
        }
        double fraction = (u - Levels[j]) / (Levels[j + 1] - Levels[j]);
        return quantiles[j] + (quantiles[j + 1] - quantiles[j]) * fraction;
    }

    private static int Bytes(double relative, int budgetBytes) =>
        (int)Math.Min(int.MaxValue, Math.Round(relative * budgetBytes, MidpointRounding.AwayFromZero));
}
