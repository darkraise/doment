using Doment.Protocol.Skeleton;

namespace Doment.Protocol.Media;

public enum EndReason : byte
{
    Done = 1,
    Stopped,
    DeviceLost,
    CaptureStalled,
    ControlTimeout,
}

public enum BusyReason : byte
{
    Busy = 1,
    OutOfRange,
    CaptureUnavailable,
}

public readonly record struct StreamParameters(
    uint Frames,
    ushort FramesPerSecond,
    ushort Width,
    ushort Height,
    uint BitrateKbps = 20000,
    uint MaxBitrateKbps = 100000,
    bool Fixed = false
)
{
    public bool InBounds =>
        Frames is >= 1 and <= MediaLimits.MaxFrames
        && FramesPerSecond is >= SkeletonLimits.MinFramesPerSecond and <= SkeletonLimits.MaxFramesPerSecond
        && Width is >= 1 and <= SkeletonLimits.MaxSide
        && Height is >= 1 and <= SkeletonLimits.MaxSide
        && BitrateKbps >= MediaLimits.MinBitrateKbps
        && BitrateKbps <= MaxBitrateKbps
        && MaxBitrateKbps <= MediaLimits.MaxBitrateKbps;

    public int FrameBytes => Width * Height * 4;
}

public static class MediaIdentifiers
{
    public static string Identifier(this EndReason r) =>
        r switch
        {
            EndReason.Done => "done",
            EndReason.Stopped => "stopped",
            EndReason.DeviceLost => "device-lost",
            EndReason.CaptureStalled => "capture-stalled",
            EndReason.ControlTimeout => "control-timeout",
            _ => throw new ArgumentOutOfRangeException(nameof(r), r, null),
        };
}
