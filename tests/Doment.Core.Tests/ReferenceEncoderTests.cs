using System.Buffers.Binary;
using Doment.Core.Seams;
using Doment.Core.TestStream;
using Doment.Core.Transport;
using Doment.Simulation;

namespace Doment.Core.Tests;

public sealed class ReferenceEncoderTests
{
    private const int Delta = 20_833;
    private static readonly VideoFormat Format = new(64, 64, 120);
    private static readonly FrameDirective Plain = new(20_000, false, null);

    [Fact]
    public void SizesAndKinds()
    {
        var clock = new ManualClock();
        using var encoder = new ReferenceEncoder(clock, TimeSpan.FromMilliseconds(2));
        var destination = new byte[4 * Delta];
        Assert.Equal(CodecStatus.Unavailable, encoder.Encode(Captured(0), Plain, destination, out EncodedFrame none));
        Assert.Equal(default, none);
        Assert.Equal(CodecStatus.Unsupported, encoder.Start(Format with { FramesPerSecond = 9 }));
        Assert.Equal(CodecStatus.Unsupported, encoder.Start(Format with { Width = 7681 }));
        Assert.Equal(CodecStatus.Ok, encoder.Start(Format));

        long began = clock.Now;
        Assert.Equal(new EncodedFrame(4 * Delta, FrameKind.Key, 0), Encode(encoder, 0, Plain, destination));
        Assert.Equal(began + clock.Frequency / 500, clock.Now);
        for (uint frame = 1; frame <= 4; frame++)
        {
            Assert.Equal(new EncodedFrame(Delta, FrameKind.Delta, frame - 1), Encode(encoder, frame, Plain, destination));
        }
        // Frame 5 was never encoded: a delta references the previous encoded frame.
        Assert.Equal(new EncodedFrame(Delta, FrameKind.Delta, 4), Encode(encoder, 6, Plain, destination));
        Assert.Equal(
            new EncodedFrame(Delta, FrameKind.Recovery, 3),
            Encode(encoder, 7, Plain with { RecoverFrom = 3 }, destination)
        );
        Assert.Equal(new EncodedFrame(Delta, FrameKind.Delta, 7), Encode(encoder, 8, Plain, destination));

        var lower = new FrameDirective(8000, false, null);
        Assert.Equal(new EncodedFrame(8333, FrameKind.Delta, 8), Encode(encoder, 9, lower, destination));
        // No target in the directive, and the plain call, keep the last one.
        Assert.Equal(new EncodedFrame(8333, FrameKind.Delta, 9), Encode(encoder, 10, default, destination));
        Assert.Equal(CodecStatus.Ok, encoder.Encode(Captured(11), destination, out int written));
        Assert.Equal(8333, written);
        Assert.True(ReferenceFrames.Verify(11, destination.AsSpan(0, written)));
        Assert.Equal(new EncodedFrame(8333, FrameKind.Delta, 11), Encode(encoder, 12, lower, destination));

        // A key frame wins over a recovery frame, and a recover-from frame that is not older gives a key frame.
        var both = new FrameDirective(8000, true, 3);
        Assert.Equal(new EncodedFrame(4 * 8333, FrameKind.Key, 13), Encode(encoder, 13, both, destination));
        Assert.Equal(
            new EncodedFrame(4 * 8333, FrameKind.Key, 14),
            Encode(encoder, 14, lower with { RecoverFrom = 14 }, destination)
        );

        // A destination one byte too small writes nothing, and the frame is not a reference afterwards.
        Assert.Equal(
            CodecStatus.Unsupported,
            encoder.Encode(Captured(15), lower, destination.AsSpan(0, 8332), out EncodedFrame small)
        );
        Assert.Equal(default, small);
        Assert.Equal(CodecStatus.Unsupported, encoder.Encode(Captured(15), destination.AsSpan(0, 8332), out written));
        Assert.Equal(0, written);
        Assert.Equal(new EncodedFrame(8333, FrameKind.Delta, 14), Encode(encoder, 16, lower, destination));

        encoder.Stop();
        Assert.Equal(CodecStatus.Unavailable, encoder.Encode(Captured(17), Plain, destination, out _));
        Assert.Equal(CodecStatus.Ok, encoder.Start(Format with { FramesPerSecond = 60 }));
        Assert.Equal(new EncodedFrame(4 * 16_666, FrameKind.Key, 18), Encode(encoder, 18, lower, destination));
    }

    [Fact]
    public void SinkVerifiesEveryByte()
    {
        var sink = new VerifyingSink(SinkChecks.Integrity);
        using var encoder = new ReferenceEncoder(new ManualClock(), TimeSpan.Zero);
        Assert.Equal(CodecStatus.Ok, encoder.Start(Format));
        var destination = new byte[4 * Delta];
        Assert.Equal(FrameKind.Key, Encode(encoder, 0, Plain, destination, sink).Kind);
        Assert.Equal(FrameKind.Delta, Encode(encoder, 1, Plain, destination, sink).Kind);
        Assert.Equal(FrameKind.Recovery, Encode(encoder, 2, Plain with { RecoverFrom = 0 }, destination, sink).Kind);

        // 500 kbit/s at 120 fps: every byte of a small frame, then a sample of a larger one.
        var small = new byte[Encode(encoder, 3, new FrameDirective(500, false, null), destination, sink).Written];
        destination.AsSpan(0, small.Length).CopyTo(small);
        Assert.Equal(520, small.Length);
        for (int i = 0; i < small.Length; i++)
        {
            foreach (byte flip in new byte[] { 0x01, 0x80 })
            {
                small[i] ^= flip;
                Assert.True(sink.Frame(3, small) == FrameVerdict.Corrupt, $"byte {i} changed by {flip}");
                small[i] ^= flip;
            }
        }
        Assert.Equal(FrameVerdict.Ok, sink.Frame(3, small));

        var large = new byte[Encode(encoder, 4, Plain, destination, sink).Written];
        destination.AsSpan(0, large.Length).CopyTo(large);
        for (int i = 0; i < large.Length; i += i < 32 ? 1 : 97)
        {
            large[i] ^= 0x10;
            Assert.True(sink.Frame(4, large) == FrameVerdict.Corrupt, $"byte {i} changed");
            large[i] ^= 0x10;
        }
        large[^1] ^= 0x01;
        Assert.Equal(FrameVerdict.Corrupt, sink.Frame(4, large));
        large[^1] ^= 0x01;
        Assert.Equal(FrameVerdict.Ok, sink.Frame(4, large));

        // A header naming another frame.
        Assert.Equal(FrameVerdict.Corrupt, sink.Frame(5, large));
        var other = new byte[large.Length];
        ReferenceFrames.Write(5, 3, FrameKind.Delta, other);
        Assert.Equal(FrameVerdict.Ok, sink.Frame(5, other));
        Assert.Equal(FrameVerdict.Corrupt, sink.Frame(4, other));
        other.AsSpan(ReferenceFrames.HeaderBytes).CopyTo(large.AsSpan(ReferenceFrames.HeaderBytes));
        Assert.Equal(FrameVerdict.Corrupt, sink.Frame(4, large));

        // A truncated frame, and one with a byte added.
        Assert.Equal(FrameVerdict.Corrupt, sink.Frame(5, other.AsSpan(0, other.Length - 1)));
        Assert.Equal(FrameVerdict.Corrupt, sink.Frame(5, other.AsSpan(0, ReferenceFrames.HeaderBytes)));
        Assert.Equal(FrameVerdict.Corrupt, sink.Frame(5, other.AsSpan(0, ReferenceFrames.HeaderBytes - 1)));
        Assert.Equal(FrameVerdict.Corrupt, sink.Frame(5, []));
        var longer = new byte[other.Length + 1];
        other.CopyTo(longer, 0);
        Assert.Equal(FrameVerdict.Corrupt, sink.Frame(5, longer));
    }

    // Operations: t, s, r merge a request with that target, skip count or recover-from frame; k merges a key-frame
    // request; S consumes a skip; d reads the directive a frame is made from; uk, ur, ud report the frame's kind.
    [Theory]
    [InlineData("t8000 t12000", 12_000, false, -1, 0)]
    [InlineData("t8000 s2 k", 8000, true, -1, 2)]
    [InlineData("s3 s1", 0, false, -1, 1)]
    [InlineData("s3 S", 0, false, -1, 2)]
    [InlineData("s2 S S", 0, false, -1, 0)]
    [InlineData("r3 r7", 0, false, 7, 0)]
    [InlineData("r3 k", 0, true, -1, 0)]
    [InlineData("k r5", 0, true, -1, 0)]
    [InlineData("r3 k d uk", 0, false, -1, 0)]
    [InlineData("k d r5 uk", 0, false, -1, 0)]
    [InlineData("k d ur", 0, true, -1, 0)]
    [InlineData("r3 d ur", 0, false, -1, 0)]
    [InlineData("r3 d uk", 0, false, -1, 0)]
    [InlineData("r3 d ud", 0, false, 3, 0)]
    // A request merged after the directive was read was not used by that frame.
    [InlineData("r3 d r9 ur", 0, false, 9, 0)]
    [InlineData("d k uk", 0, true, -1, 0)]
    public void RequestsMerge(string operations, int targetKbps, bool keyFrame, int recoverFrom, int skips)
    {
        var requests = new EncoderRequests();
        Assert.Equal(default, requests.Directive(out uint number));
        Assert.Equal(0u, number);
        Assert.False(requests.TrySkip(out _));

        uint merged = 100;
        foreach (string operation in operations.Split(' '))
        {
            int value =
                operation.Length > 1 && char.IsDigit(operation[1])
                    ? int.Parse(operation[1..], System.Globalization.CultureInfo.InvariantCulture)
                    : 0;
            switch (operation[0])
            {
                case 't':
                    requests.Merge(new EncoderRequest(++merged, value, null, null, false));
                    break;
                case 's':
                    requests.Merge(new EncoderRequest(++merged, null, value, null, false));
                    break;
                case 'r':
                    requests.Merge(new EncoderRequest(++merged, null, null, (uint)value, false));
                    break;
                case 'k':
                    requests.Merge(new EncoderRequest(++merged, null, null, null, true));
                    break;
                case 'S':
                    Assert.True(requests.TrySkip(out number));
                    Assert.Equal(merged, number);
                    break;
                case 'd':
                    requests.Directive(out _);
                    break;
                default:
                    requests.Used(
                        operation switch
                        {
                            "uk" => FrameKind.Key,
                            "ur" => FrameKind.Recovery,
                            _ => FrameKind.Delta,
                        }
                    );
                    break;
            }
        }

        var expected = new FrameDirective(targetKbps, keyFrame, recoverFrom < 0 ? null : (uint)recoverFrom);
        Assert.Equal(expected, requests.Directive(out number));
        Assert.Equal(merged, number);
        int taken = 0;
        while (requests.TrySkip(out number))
        {
            Assert.Equal(merged, number);
            taken++;
        }
        Assert.Equal(skips, taken);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (uint i = 0; i < 1000; i++)
        {
            requests.Merge(new EncoderRequest(merged + i, 8000 + (int)i, 1, i, i % 7 == 0));
            requests.TrySkip(out _);
            FrameDirective directive = requests.Directive(out _);
            requests.Used(directive.KeyFrame ? FrameKind.Key : FrameKind.Recovery);
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void header_carries_capture_instant()
    {
        using var encoder = new ReferenceEncoder(new NanosecondClock(), TimeSpan.Zero);
        Assert.Equal(CodecStatus.Ok, encoder.Start(Format));
        var destination = new byte[4 * Delta];
        var frame = new CapturedFrame(5, 1_000_000, Format.Width, Format.Height, new Surface());

        Assert.Equal(CodecStatus.Ok, encoder.Encode(frame, Plain, destination, out EncodedFrame encoded));

        Assert.Equal(1, destination[15]);
        Assert.Equal(1_000_000, BinaryPrimitives.ReadInt64BigEndian(destination.AsSpan(16)));
        Assert.True(ReferenceFrames.TryReadHeader(destination.AsSpan(0, encoded.Written), out FrameHeader header));
        Assert.Equal(new FrameHeader(5, 5, FrameKind.Key, (uint)encoded.Written, 1, 1_000_000), header);
    }

    [Fact]
    public void content_depends_on_capture_instant()
    {
        var early = new byte[256];
        var late = new byte[256];
        ReferenceFrames.Write(9, 8, FrameKind.Delta, 1_000, early);
        ReferenceFrames.Write(9, 8, FrameKind.Delta, 1_001, late);

        Assert.NotEqual(early[ReferenceFrames.HeaderBytes], late[ReferenceFrames.HeaderBytes]);
        Assert.True(ReferenceFrames.TryReadHeader(early, out FrameHeader earlyHeader));
        Assert.True(ReferenceFrames.ContentMatches(earlyHeader, early));
        Assert.False(ReferenceFrames.ContentMatches(earlyHeader, late));
    }

    [Fact]
    public void sizes_come_from_frame_sizes_and_are_clamped()
    {
        var sizes = new StubSizes(10, 10_000_000, 10_000_000, 10_000_000);
        using var encoder = new ReferenceEncoder(new ManualClock(), TimeSpan.Zero, sizes);
        Assert.Equal(CodecStatus.Ok, encoder.Start(Format));
        var destination = new byte[4 * Delta];

        Assert.Equal(new EncodedFrame(ReferenceFrames.HeaderBytes, FrameKind.Key, 0), Encode(encoder, 0, Plain, destination));
        Assert.Equal(new EncodedFrame(4 * Delta, FrameKind.Delta, 0), Encode(encoder, 1, Plain, destination));
        Assert.Equal([(FrameKind.Key, Delta), (FrameKind.Delta, Delta)], sizes.Seen);

        Assert.Equal(
            CodecStatus.Unsupported,
            encoder.Encode(Captured(2), Plain, destination.AsSpan(0, 4 * Delta - 1), out EncodedFrame short_)
        );
        Assert.Equal(default, short_);
        Assert.Equal(new EncodedFrame(4 * Delta, FrameKind.Delta, 1), Encode(encoder, 3, Plain, destination));
    }

    // A16: the encoder with ConstantSizes; Tasks 10 and 13 measure it with the other two sources.
    [Fact]
    public void allocates_nothing_per_frame()
    {
        using var encoder = new ReferenceEncoder(new ManualClock(), TimeSpan.Zero, new ConstantSizes());
        Assert.Equal(CodecStatus.Ok, encoder.Start(Format));
        var destination = new byte[4 * Delta];
        var surface = new Surface();
        long before = 0;
        int failed = 0;
        for (uint frame = 1; frame <= 1200; frame++)
        {
            if (frame == 121)
            {
                before = GC.GetAllocatedBytesForCurrentThread();
            }
            var captured = new CapturedFrame(frame, 0, Format.Width, Format.Height, surface);
            if (encoder.Encode(captured, Plain, destination, out EncodedFrame _) != CodecStatus.Ok)
            {
                failed++;
            }
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, failed);
        Assert.Equal(0, allocated);
    }

    private static CapturedFrame Captured(uint frame) => new(frame, 0, Format.Width, Format.Height, new Surface());

    private sealed class StubSizes(params int[] sizes) : IFrameSizes
    {
        private int _next;

        public List<(FrameKind Kind, int Budget)> Seen { get; } = [];

        public int Next(FrameKind kind, int budgetBytes)
        {
            Seen.Add((kind, budgetBytes));
            return sizes[Math.Min(_next++, sizes.Length - 1)];
        }
    }

    private static EncodedFrame Encode(
        ReferenceEncoder encoder,
        uint frame,
        FrameDirective directive,
        byte[] destination,
        VerifyingSink? sink = null
    )
    {
        Assert.Equal(CodecStatus.Ok, encoder.Encode(Captured(frame), directive, destination, out EncodedFrame encoded));
        Assert.Equal(
            FrameVerdict.Ok,
            (sink ?? new VerifyingSink(SinkChecks.Integrity)).Frame(frame, destination.AsSpan(0, encoded.Written))
        );
        return encoded;
    }

    private sealed class Surface : IFrameSurface;

    private sealed class NanosecondClock : IMonotonicClock
    {
        public long Frequency => 1_000_000_000;

        public long Now => 0;

        public bool WaitUntil(long ticks, CancellationToken stop) => true;
    }
}
