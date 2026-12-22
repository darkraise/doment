using System.Diagnostics.CodeAnalysis;
using Doment.Core.Seams;
using Doment.Protocol.Media;

namespace Doment.Worker;

public interface IMediaLink : IDisposable
{
    EndReason? EndReason { get; }

    long RingDrops { get; }

    int Recreations { get; }

    long EncodeFailures { get; }

    // The first exception a capture or an encoder threw, for the host's log alone: its text can hold paths.
    string? Failure => null;

    // slotBytes: the largest encoded frame the stream can carry.
    MediaStartStatus Start(CaptureFormat format, uint frames, int slotBytes);

    void Request(in EncoderRequest request);

    [SuppressMessage(
        "Naming",
        "CA1716",
        Justification = "The seam's signature is fixed by the walking skeleton spec; C# is its only consumer."
    )]
    RingTake Take(TimeSpan timeout, CancellationToken stop, out RingLease lease);

    void Release(in RingLease lease);

    [SuppressMessage(
        "Naming",
        "CA1716",
        Justification = "The seam's signature is fixed by the walking skeleton spec; C# is its only consumer."
    )]
    void Stop();
}

public enum MediaStartStatus
{
    Ok,
    Unavailable,
    Unsupported,
}
