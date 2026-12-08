using Doment.Protocol.Media;

namespace Doment.Core.Timing;

public readonly record struct EndCounts(uint FramesSent, uint RingDrops, uint EncodeFailures, EndReason Reason)
{
    public uint CongestionSkips { get; init; }
}

/// <summary>One frame's instants in client nanoseconds and its delivery class (spec section 8).</summary>
public readonly record struct FrameRecord(
    uint Frame,
    long? CaptureNs,
    long? EncodedNs,
    long? SentNs,
    long? ReceivedNs,
    long? DecodedNs,
    long? PresentedNs,
    long? OffsetNs,
    string Class
);

public sealed record TimelineSummary
{
    public required StageStats Encode { get; init; }

    public required StageStats Send { get; init; }

    public required StageStats Receive { get; init; }

    public required StageStats Decode { get; init; }

    public required StageStats Present { get; init; }

    public required StageStats EndToEnd { get; init; }

    public long? Captured { get; init; }

    public long? Skipped { get; init; }

    public long? Dropped { get; init; }

    public long? RingDrops { get; init; }

    public long? EncodeFailed { get; init; }

    public long? LostInNetwork { get; init; }

    public long Shown { get; init; }

    public long OnTime { get; init; }

    public long Late { get; init; }

    public long Untimed { get; init; }

    public long DecodeFailed { get; init; }

    public long Replaced { get; init; }

    public long Refreshes { get; init; }

    public long Duplicated { get; init; }

    public long TimingsReceived { get; init; }

    public OffsetEstimate? FinalEstimate { get; init; }

    public long? MaxBoundNs { get; init; }

    public required IReadOnlyList<FrameRecord> Frames { get; init; }
}
