namespace Doment.Core.Seams;

public interface IVideoEncoder : IDisposable
{
    EncoderCapabilities Capabilities { get; }

    CodecStatus Start(VideoFormat format);

    CodecStatus Encode(in CapturedFrame frame, Span<byte> destination, out int written);

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Naming",
        "CA1716",
        Justification = "The seam's signature is fixed by the measurement harness spec; C# is its only consumer."
    )]
    void Stop();
}
