using Doment.Core.Seams;

namespace Doment.Core.TestStream;

/// <summary>The size of each frame the reference encoder writes, given its kind and the budget at the current target.</summary>
public interface IFrameSizes
{
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Naming",
        "CA1716",
        Justification = "The member name is fixed by the media sources plan's Contracts; C# is the only consumer."
    )]
    int Next(FrameKind kind, int budgetBytes);
}

/// <summary>Every delta and recovery frame at the budget, every key frame at four times it.</summary>
public sealed class ConstantSizes : IFrameSizes
{
    public int Next(FrameKind kind, int budgetBytes) =>
        kind == FrameKind.Key
            ? ReferenceEncoder.KeyFrameFactor * Math.Max(ReferenceFrames.HeaderBytes, budgetBytes)
            : budgetBytes;
}
