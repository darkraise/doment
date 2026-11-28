namespace Doment.Core.Seams;

public interface IFrameCapture : IDisposable
{
    CaptureCapabilities Capabilities { get; }

    CaptureStatus Start(CaptureFormat format);

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Naming",
        "CA1716",
        Justification = "The seam's signature is fixed by the walking skeleton spec; C# is its only consumer."
    )]
    CaptureStatus WaitFrame(TimeSpan timeout, CancellationToken stop, out CapturedFrame frame);

    void Release(in CapturedFrame frame);

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Naming",
        "CA1716",
        Justification = "The seam's signature is fixed by the walking skeleton spec; C# is its only consumer."
    )]
    void Stop();
}

public interface IPixelReadback
{
    int ReadPixels(in CapturedFrame frame, Span<byte> destination);
}

public enum CaptureStatus
{
    Ok,
    Timeout,
    Stopped,
    DeviceLost,
    Unavailable,
    Unsupported,
}

public readonly record struct CaptureFormat(int Width, int Height, int FramesPerSecond);

public readonly record struct CaptureCapabilities(int MaxWidth, int MaxHeight, int MaxFramesPerSecond);

public readonly record struct CapturedFrame(long Sequence, long Timestamp, int Width, int Height, IFrameSurface Surface);

public interface IFrameSurface { }
