using System.Buffers.Binary;
using Doment.Core.Seams;
using Doment.Core.TestStream;
using Doment.Core.Transport;

namespace Doment.Core.Tests;

public sealed class VerifyingSinkTests
{
    private const int Fps = 120;
    private const int Length = 256;

    [Theory]
    [InlineData("content", FrameVerdict.Corrupt, "content")]
    [InlineData("version", FrameVerdict.Corrupt, "version")]
    [InlineData("frame", FrameVerdict.Corrupt, "frame")]
    [InlineData("magic", FrameVerdict.Corrupt, "magic")]
    [InlineData("kind", FrameVerdict.Corrupt, "kind")]
    [InlineData("size", FrameVerdict.Corrupt, "size")]
    [InlineData("first-key", FrameVerdict.OrderBroken, "first-key")]
    [InlineData("number", FrameVerdict.OrderBroken, "number")]
    [InlineData("delta-reference", FrameVerdict.OrderBroken, "delta-reference")]
    [InlineData("recovery-reference", FrameVerdict.OrderBroken, "recovery-reference")]
    [InlineData("key-reference", FrameVerdict.OrderBroken, "key-reference")]
    [InlineData("capture-grid", FrameVerdict.TimingBroken, "capture-grid")]
    [InlineData("capture-order", FrameVerdict.TimingBroken, "capture-order")]
    public void refuses_and_counts(string row, FrameVerdict verdict, string rule)
    {
        VerifyingSink sink = row == "first-key" ? Started() : Primed(2);
        uint number = 3;
        byte[] frame = row switch
        {
            "first-key" => Frame(0, 0, FrameKind.Delta),
            "frame" => Frame(4, 2, FrameKind.Delta),
            "number" => Frame(2, 1, FrameKind.Delta),
            "delta-reference" => Frame(3, 1, FrameKind.Delta),
            "recovery-reference" => Frame(5, 4, FrameKind.Recovery),
            "key-reference" => Frame(3, 2, FrameKind.Key),
            "capture-grid" => Frame(3, 2, FrameKind.Delta, Grid(3) + 1_001),
            "capture-order" => Frame(3, 2, FrameKind.Delta, Grid(2) - 1),
            _ => Frame(3, 2, FrameKind.Delta),
        };
        number = row switch
        {
            "first-key" => 0,
            "number" => 2,
            "recovery-reference" => 5,
            _ => number,
        };
        switch (row)
        {
            case "content":
                frame[30] ^= 0x01;
                break;
            case "version":
                frame[15] = 2;
                break;
            case "magic":
                frame[0] = (byte)'X';
                break;
            case "kind":
                frame[10] = 3;
                break;
            case "size":
                BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(11), Length + 1);
                break;
        }
        (long verified, long corrupt, long order, long timing) before = Counters(sink);

        Assert.Equal(verdict, sink.Frame(number, frame));

        (long verified, long corrupt, long order, long timing) after = Counters(sink);
        Assert.Equal(before.verified, after.verified);
        Assert.Equal(before.corrupt + (verdict == FrameVerdict.Corrupt ? 1 : 0), after.corrupt);
        Assert.Equal(before.order + (verdict == FrameVerdict.OrderBroken ? 1 : 0), after.order);
        Assert.Equal(before.timing + (verdict == FrameVerdict.TimingBroken ? 1 : 0), after.timing);
        Assert.Equal(rule, sink.FirstRefusal?.Rule);
        Assert.Equal(number, sink.FirstRefusal?.Frame);
    }

    [Fact]
    public void a_recovery_frame_may_reference_only_the_last_64_verified()
    {
        VerifyingSink sink = Primed(64);

        Assert.Equal(FrameVerdict.OrderBroken, sink.Frame(65, Frame(65, 0, FrameKind.Recovery)));
        Assert.Equal(new SinkRefusal(65, "recovery-reference", 1, 0), sink.FirstRefusal);
        Assert.Equal(FrameVerdict.Ok, sink.Frame(65, Frame(65, 1, FrameKind.Recovery)));
        Assert.Equal(66, sink.Verified);
    }

    [Fact]
    public void a_refusal_changes_no_ordering_or_timing_state()
    {
        VerifyingSink sink = Primed(2);
        byte[] changed = Frame(3, 2, FrameKind.Delta);
        changed[^1] ^= 0x80;

        Assert.Equal(FrameVerdict.Corrupt, sink.Frame(3, changed));
        Assert.Equal(FrameVerdict.Ok, sink.Frame(3, Frame(3, 2, FrameKind.Delta)));
        Assert.Equal(4, sink.Verified);
        Assert.Equal(1, sink.Corrupt);
    }

    [Fact]
    public void capture_instants_lie_on_the_grid_within_1_us()
    {
        VerifyingSink on = Primed(0);
        Assert.Equal(FrameVerdict.Ok, on.Frame(1, Frame(1, 0, FrameKind.Delta, 8_333_335)));

        VerifyingSink off = Primed(0);
        Assert.Equal(FrameVerdict.TimingBroken, off.Frame(1, Frame(1, 0, FrameKind.Delta, 8_334_400)));
        Assert.Equal(new SinkRefusal(1, "capture-grid", 8_333_333, 8_334_400), off.FirstRefusal);

        Assert.Equal(FrameVerdict.TimingBroken, on.Frame(2, Frame(2, 1, FrameKind.Delta, 8_333_334)));
        Assert.Equal(new SinkRefusal(2, "capture-order", 8_333_336, 8_333_334), on.FirstRefusal);
    }

    // The host chooses capture instants, so a grid slot or an offset outside the long range is refused, never thrown.
    [Theory]
    [InlineData(long.MinValue, 8_333_333L, long.MinValue + 8_333_333L)]
    [InlineData(long.MaxValue - 10, long.MaxValue, long.MaxValue)]
    public void capture_instants_at_the_long_range_ends_are_refused(long first, long second, long grid)
    {
        VerifyingSink sink = Started();
        Assert.Equal(FrameVerdict.Ok, sink.Frame(0, Frame(0, 0, FrameKind.Key, first)));

        Assert.Equal(FrameVerdict.TimingBroken, sink.Frame(1, Frame(1, 0, FrameKind.Delta, second)));
        Assert.Equal(new SinkRefusal(1, "capture-grid", grid, second), sink.FirstRefusal);
    }

    [Fact]
    public void the_first_refusal_is_kept()
    {
        VerifyingSink sink = Primed(2);
        byte[] version = Frame(3, 2, FrameKind.Delta);
        version[15] = 7;

        Assert.Equal(FrameVerdict.Corrupt, sink.Frame(3, version));
        Assert.Equal(FrameVerdict.OrderBroken, sink.Frame(3, Frame(3, 0, FrameKind.Delta)));

        Assert.Equal(new SinkRefusal(3, "version", 1, 7), sink.FirstRefusal);
        Assert.Equal(1, sink.Corrupt);
        Assert.Equal(1, sink.OrderBroken);
    }

    [Fact]
    public void verified_frames_give_their_capture_instant()
    {
        VerifyingSink sink = Primed(70);

        Assert.True(sink.TryCaptureNs(70, out long last));
        Assert.Equal(Grid(70), last);
        Assert.True(sink.TryCaptureNs(7, out long oldest));
        Assert.Equal(Grid(7), oldest);
        Assert.False(sink.TryCaptureNs(6, out _));
        Assert.False(sink.TryCaptureNs(71, out _));
    }

    [Fact]
    public void integrity_mode_skips_order_and_timing()
    {
        var sink = new VerifyingSink(SinkChecks.Integrity);

        Assert.Equal(FrameVerdict.Ok, sink.Frame(5, Frame(5, 5, FrameKind.Key, 77)));
        Assert.Equal(FrameVerdict.Ok, sink.Frame(9, Frame(9, 9, FrameKind.Key, 3)));
        Assert.Equal(FrameVerdict.Ok, sink.Frame(2, Frame(2, 2, FrameKind.Key, 123_456)));
        Assert.Equal(FrameVerdict.Ok, sink.Frame(4, Frame(4, 100, FrameKind.Delta, 0)));
        byte[] changed = Frame(6, 6, FrameKind.Key, 0);
        changed[40] ^= 0x04;
        Assert.Equal(FrameVerdict.Corrupt, sink.Frame(6, changed));
        Assert.Equal(4, sink.Verified);
        Assert.Equal(1, sink.Corrupt);
    }

    [Fact]
    public void allocates_nothing_per_frame()
    {
        VerifyingSink sink = Started();
        var frame = new byte[Length];
        long allocated = 0;
        for (uint number = 0; number < 1200; number++)
        {
            FrameKind kind = number == 0 ? FrameKind.Key : FrameKind.Delta;
            uint reference = number == 0 ? 0 : number - 1;
            if (number % 50 == 7)
            {
                kind = FrameKind.Recovery;
                reference = number - 5;
            }
            ReferenceFrames.Write(number, reference, kind, Grid(number), frame);

            long before = GC.GetAllocatedBytesForCurrentThread();
            FrameVerdict verdict = sink.Frame(number, frame);
            long used = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.Equal(FrameVerdict.Ok, verdict);
            if (number >= 120)
            {
                allocated += used;
            }
        }
        Assert.Equal(0, allocated);
        Assert.Equal(1200, sink.Verified);
    }

    private static VerifyingSink Started()
    {
        var sink = new VerifyingSink(SinkChecks.All);
        sink.Start(Fps);
        return sink;
    }

    // Key frame 0 and deltas 1 to last, each captured on the grid.
    private static VerifyingSink Primed(uint last)
    {
        VerifyingSink sink = Started();
        Assert.Equal(FrameVerdict.Ok, sink.Frame(0, Frame(0, 0, FrameKind.Key)));
        for (uint number = 1; number <= last; number++)
        {
            Assert.Equal(FrameVerdict.Ok, sink.Frame(number, Frame(number, number - 1, FrameKind.Delta)));
        }
        return sink;
    }

    private static byte[] Frame(uint number, uint reference, FrameKind kind) => Frame(number, reference, kind, Grid(number));

    private static byte[] Frame(uint number, uint reference, FrameKind kind, long captureNs)
    {
        var frame = new byte[Length];
        ReferenceFrames.Write(number, reference, kind, captureNs, frame);
        return frame;
    }

    private static long Grid(uint number) => number * 1_000_000_000L / Fps;

    private static (long, long, long, long) Counters(VerifyingSink sink) =>
        (sink.Verified, sink.Corrupt, sink.OrderBroken, sink.TimingBroken);
}
