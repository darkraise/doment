namespace Doment.Core.Seams;

public interface IMonotonicClock
{
    long Frequency { get; }

    long Now { get; }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Naming",
        "CA1716",
        Justification = "The seam's signature is fixed by the walking skeleton spec; C# is its only consumer."
    )]
    bool WaitUntil(long ticks, CancellationToken stop);
}
