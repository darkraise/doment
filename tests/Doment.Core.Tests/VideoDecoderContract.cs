using Doment.Core.Seams;

namespace Doment.Core.Tests;

// Every decoder's contract; M7's real decoders derive from it as the simulated one does.
public abstract class VideoDecoderContract
{
    protected virtual VideoFormat Format => new(64, 64, 60);

    protected abstract IVideoDecoder CreateDecoder();

    /// <summary>A bitstream of one whole frame at <see cref="Format"/> that the decoder decodes; called on the hot path, so it must not allocate.</summary>
    protected abstract ReadOnlySpan<byte> Bitstream(uint frameNumber);

    [Fact]
    public void StartBeyondCapabilitiesIsUnsupported()
    {
        using IVideoDecoder decoder = CreateDecoder();
        DecoderCapabilities caps = decoder.Capabilities;

        Assert.Equal(CodecStatus.Unsupported, decoder.Start(Format with { Width = caps.MaxWidth + 1 }));
        Assert.Equal(CodecStatus.Unsupported, decoder.Start(Format with { Height = caps.MaxHeight + 1 }));
    }

    [Fact]
    public void UndecodableBitstreamIsInvalidData()
    {
        using IVideoDecoder decoder = CreateDecoder();
        Assert.Equal(CodecStatus.Ok, decoder.Start(Format));

        Assert.Equal(CodecStatus.InvalidData, decoder.Decode(0, [], out _));
    }

    [Fact]
    public void NoCallThrowsForAnyStatus()
    {
        using (IVideoDecoder unsupported = CreateDecoder())
        {
            Assert.Equal(
                CodecStatus.Unsupported,
                unsupported.Start(Format with { Width = unsupported.Capabilities.MaxWidth + 1 })
            );
            unsupported.Decode(0, Bitstream(0), out _);
            unsupported.Stop();
        }

        using IVideoDecoder decoder = CreateDecoder();
        Assert.Equal(CodecStatus.Ok, decoder.Start(Format));
        Assert.Equal(CodecStatus.InvalidData, decoder.Decode(0, [], out _));
        Assert.Equal(CodecStatus.Ok, decoder.Decode(1, Bitstream(1), out var frame));
        Assert.Equal(1u, frame.FrameNumber);
        Assert.Equal(Format.Width, frame.Width);
        Assert.Equal(Format.Height, frame.Height);
        decoder.Release(frame);
        decoder.Stop();
        decoder.Decode(2, Bitstream(2), out _);
        decoder.Stop();
    }

    [Fact]
    public void DisposeWorksAfterEachStatus()
    {
        IVideoDecoder unsupported = CreateDecoder();
        unsupported.Start(Format with { Height = unsupported.Capabilities.MaxHeight + 1 });
        unsupported.Dispose();

        IVideoDecoder invalid = CreateDecoder();
        invalid.Start(Format);
        invalid.Decode(0, [], out _);
        invalid.Dispose();

        IVideoDecoder decoder = CreateDecoder();
        decoder.Start(Format);
        decoder.Decode(0, Bitstream(0), out var frame);
        decoder.Release(frame);
        decoder.Dispose();

        IVideoDecoder stopped = CreateDecoder();
        stopped.Start(Format);
        stopped.Stop();
        stopped.Decode(0, Bitstream(0), out _);
        stopped.Dispose();
        stopped.Dispose();
    }

    [Fact]
    public void DecodeAndReleaseAllocateNothing()
    {
        using IVideoDecoder decoder = CreateDecoder();
        Assert.Equal(CodecStatus.Ok, decoder.Start(Format));
        uint frameNumber = 0;

        for (int i = 0; i < 100; i++)
        {
            Cycle(decoder, frameNumber++);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            Cycle(decoder, frameNumber++);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private void Cycle(IVideoDecoder decoder, uint frameNumber)
    {
        if (decoder.Decode(frameNumber, Bitstream(frameNumber), out var frame) != CodecStatus.Ok)
        {
            Assert.Fail("Decode did not return Ok");
        }

        decoder.Release(frame);
    }
}
