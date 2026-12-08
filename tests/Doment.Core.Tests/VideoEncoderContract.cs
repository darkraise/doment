using Doment.Core.Seams;

namespace Doment.Core.Tests;

// Every encoder's contract; M7's real encoders derive from it as the simulated one does.
public abstract class VideoEncoderContract
{
    protected virtual VideoFormat Format => new(64, 64, 60);

    protected abstract IVideoEncoder CreateEncoder();

    /// <summary>The next frame at <see cref="Format"/> whose surface the encoder's family made.</summary>
    protected abstract CapturedFrame NextFrame();

    /// <summary>The size of the first frame the plain Encode writes at <see cref="Format"/>.</summary>
    protected virtual int FrameBytes => Format.Width * Format.Height * 4;

    [Fact]
    public void StartBeyondCapabilitiesIsUnsupported()
    {
        using IVideoEncoder encoder = CreateEncoder();
        EncoderCapabilities caps = encoder.Capabilities;

        Assert.Equal(CodecStatus.Unsupported, encoder.Start(Format with { Width = caps.MaxWidth + 1 }));
        Assert.Equal(CodecStatus.Unsupported, encoder.Start(Format with { Height = caps.MaxHeight + 1 }));
        Assert.Equal(CodecStatus.Unsupported, encoder.Start(Format with { FramesPerSecond = caps.MaxFramesPerSecond + 1 }));
    }

    [Fact]
    public void DestinationOneByteTooSmallIsUnsupported()
    {
        using IVideoEncoder encoder = CreateEncoder();
        Assert.Equal(CodecStatus.Ok, encoder.Start(Format));

        CodecStatus status = encoder.Encode(NextFrame(), new byte[FrameBytes - 1], out int written);

        Assert.Equal(CodecStatus.Unsupported, status);
        Assert.Equal(0, written);
    }

    [Fact]
    public void NoCallThrowsForAnyStatus()
    {
        var destination = new byte[FrameBytes];
        using (IVideoEncoder unsupported = CreateEncoder())
        {
            Assert.Equal(
                CodecStatus.Unsupported,
                unsupported.Start(Format with { Width = unsupported.Capabilities.MaxWidth + 1 })
            );
            unsupported.Encode(NextFrame(), destination, out _);
            unsupported.Stop();
        }

        using IVideoEncoder encoder = CreateEncoder();
        Assert.Equal(CodecStatus.Ok, encoder.Start(Format));
        Assert.Equal(CodecStatus.Unsupported, encoder.Encode(NextFrame(), destination.AsSpan(1), out _));
        Assert.Equal(CodecStatus.Ok, encoder.Encode(NextFrame(), destination, out int written));
        Assert.InRange(written, 1, destination.Length);
        encoder.Stop();
        encoder.Encode(NextFrame(), destination, out _);
        encoder.Stop();
    }

    [Fact]
    public void DisposeWorksAfterEachStatus()
    {
        var destination = new byte[FrameBytes];

        IVideoEncoder unsupported = CreateEncoder();
        unsupported.Start(Format with { Height = unsupported.Capabilities.MaxHeight + 1 });
        unsupported.Dispose();

        IVideoEncoder small = CreateEncoder();
        small.Start(Format);
        small.Encode(NextFrame(), destination.AsSpan(1), out _);
        small.Dispose();

        IVideoEncoder encoder = CreateEncoder();
        encoder.Start(Format);
        encoder.Encode(NextFrame(), destination, out _);
        encoder.Dispose();

        IVideoEncoder stopped = CreateEncoder();
        stopped.Start(Format);
        stopped.Stop();
        stopped.Encode(NextFrame(), destination, out _);
        stopped.Dispose();
        stopped.Dispose();
    }

    [Fact]
    public void EncodeAllocatesNothing()
    {
        using IVideoEncoder encoder = CreateEncoder();
        Assert.Equal(CodecStatus.Ok, encoder.Start(Format));
        var destination = new byte[FrameBytes];

        for (int i = 0; i < 100; i++)
        {
            Cycle(encoder, destination);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            Cycle(encoder, destination);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private void Cycle(IVideoEncoder encoder, byte[] destination)
    {
        if (encoder.Encode(NextFrame(), destination, out _) != CodecStatus.Ok)
        {
            Assert.Fail("Encode did not return Ok");
        }
    }
}
