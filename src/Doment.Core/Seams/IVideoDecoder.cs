namespace Doment.Core.Seams;

public interface IVideoDecoder : IDisposable
{
    DecoderCapabilities Capabilities { get; }

    CodecStatus Start(VideoFormat format);

    CodecStatus Decode(uint frameNumber, ReadOnlySpan<byte> bitstream, out DecodedFrame frame);

    void Release(in DecodedFrame frame);

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Naming",
        "CA1716",
        Justification = "The seam's signature is fixed by the measurement harness spec; C# is its only consumer."
    )]
    void Stop();
}
