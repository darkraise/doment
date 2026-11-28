namespace Doment.Protocol.Skeleton;

public enum MessageType : byte
{
    Hello = 1,
    Accept,
    Busy,
    Fragment,
    End,
    Bye,
    Keepalive,
    Timing,
    Probe,
    ProbeReply,
}

public enum BusyReason : byte
{
    Busy = 1,
    OutOfRange,
    CaptureUnavailable,
}

public enum EndReason : byte
{
    Done = 1,
    Stopped,
    DeviceLost,
    CaptureStalled,
}

public enum Rejection
{
    None,

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Naming",
        "CA1720",
        Justification = "The wire format names this rejection `short`."
    )]
    Short,

    Magic,
    Version,
    Type,
    Length,
    AcceptBounds,
    BusyReason,
    EndReason,
    FragmentLength,
    FragmentCount,
    FragmentIndex,
    FragmentPayload,
    FrameSize,
    FrameNumber,
    AcceptMismatch,
}

public static class SkeletonLimits
{
    public const int HeaderBytes = 8;
    public const int FragmentHeaderBytes = 20;
    public const int MaxPayload = 1180;
    public const int MaxDatagram = 1200;
    public const int MaxFrames = 100000;
    public const int MinFramesPerSecond = 10;
    public const int MaxFramesPerSecond = 120;
    public const int MaxSide = 256;
    public const int MaxFrameBytes = 262144;
}

public readonly record struct StreamParameters(uint Frames, ushort FramesPerSecond, ushort Width, ushort Height)
{
    public bool InBounds =>
        Frames is >= 1 and <= SkeletonLimits.MaxFrames
        && FramesPerSecond is >= SkeletonLimits.MinFramesPerSecond and <= SkeletonLimits.MaxFramesPerSecond
        && Width is >= 1 and <= SkeletonLimits.MaxSide
        && Height is >= 1 and <= SkeletonLimits.MaxSide;

    public int FrameBytes => Width * Height * 4;
}

public readonly ref struct SkeletonMessage
{
    public MessageType Type { get; init; }

    public uint Session { get; init; }

    public StreamParameters Parameters { get; init; }

    public BusyReason Busy { get; init; }

    public uint FrameNumber { get; init; }

    public uint FrameLength { get; init; }

    public ushort FragmentIndex { get; init; }

    public ushort FragmentCount { get; init; }

    public ReadOnlySpan<byte> Payload { get; init; }

    public uint FramesSent { get; init; }

    public uint RingDrops { get; init; }

    public uint EncodeFailures { get; init; }

    public EndReason End { get; init; }

    public ulong CaptureNs { get; init; }

    public ulong EncodedNs { get; init; }

    public ulong SentNs { get; init; }

    public uint ProbeSequence { get; init; }

    public ulong T1 { get; init; }

    public ulong T2 { get; init; }

    public ulong T3 { get; init; }
}

public static class SkeletonIdentifiers
{
    public static string Identifier(this Rejection r) =>
        r switch
        {
            Rejection.None => "none",
            Rejection.Short => "short",
            Rejection.Magic => "magic",
            Rejection.Version => "version",
            Rejection.Type => "type",
            Rejection.Length => "length",
            Rejection.AcceptBounds => "accept-bounds",
            Rejection.BusyReason => "busy-reason",
            Rejection.EndReason => "end-reason",
            Rejection.FragmentLength => "fragment-length",
            Rejection.FragmentCount => "fragment-count",
            Rejection.FragmentIndex => "fragment-index",
            Rejection.FragmentPayload => "fragment-payload",
            Rejection.FrameSize => "frame-size",
            Rejection.FrameNumber => "frame-number",
            Rejection.AcceptMismatch => "accept-mismatch",
            _ => throw new ArgumentOutOfRangeException(nameof(r), r, null),
        };

    public static string Identifier(this EndReason r) =>
        r switch
        {
            EndReason.Done => "done",
            EndReason.Stopped => "stopped",
            EndReason.DeviceLost => "device-lost",
            EndReason.CaptureStalled => "capture-stalled",
            _ => throw new ArgumentOutOfRangeException(nameof(r), r, null),
        };
}
