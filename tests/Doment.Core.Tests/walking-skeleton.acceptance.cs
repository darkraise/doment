using Doment.Core.Transport;
using Doment.Protocol.Skeleton;

namespace Doment.Core.Tests;

/// <summary>
/// Acceptance tests of the walking skeleton spec for the fragmenter and the reassembler (A9, A10). Fragments for the
/// reassembler are built byte by byte from section 4.
/// </summary>
public sealed class WalkingSkeletonAcceptance
{
    private const int FrameBytes = 64 * 64 * 4;
    private const uint Session = 0x01020304;

    private sealed class Recorder : IFrameSink
    {
        public List<(uint Number, byte[] Bytes)> Frames { get; } = [];

        public bool Frame(uint frameNumber, ReadOnlySpan<byte> bytes)
        {
            Frames.Add((frameNumber, bytes.ToArray()));
            return true;
        }
    }

    private static byte PayloadByte(int index) => (byte)((index * 31) + 7);

    private static byte[] FrameOf(int length)
    {
        var frame = new byte[length];
        for (int i = 0; i < length; i++)
        {
            frame[i] = PayloadByte(i);
        }

        return frame;
    }

    private static byte[] Fragment(uint number, int length, int index)
    {
        int count = (length + 1179) / 1180;
        int start = index * 1180;
        int payload = Math.Min(length - start, 1180);
        var d = new byte[20 + payload];
        d[0] = 0x44;
        d[1] = 0x4D;
        d[2] = 0;
        d[3] = 4;
        d[4] = 0x01;
        d[5] = 0x02;
        d[6] = 0x03;
        d[7] = 0x04;
        d[8] = (byte)(number >> 24);
        d[9] = (byte)(number >> 16);
        d[10] = (byte)(number >> 8);
        d[11] = (byte)number;
        d[12] = (byte)(length >> 24);
        d[13] = (byte)(length >> 16);
        d[14] = (byte)(length >> 8);
        d[15] = (byte)length;
        d[16] = (byte)(index >> 8);
        d[17] = (byte)index;
        d[18] = (byte)(count >> 8);
        d[19] = (byte)count;
        for (int i = 0; i < payload; i++)
        {
            d[20 + i] = PayloadByte(start + i);
        }

        return d;
    }

    private static Rejection Offer(Reassembler reassembler, byte[] datagram)
    {
        Rejection parsed = SkeletonParser.Parse(datagram, out SkeletonMessage message);
        Assert.Equal(Rejection.None, parsed);
        return reassembler.Offer(in message);
    }

    private static void Frame(Reassembler r, uint number, int skipIndex = -1)
    {
        int count = (FrameBytes + 1179) / 1180;
        for (int i = 0; i < count; i++)
        {
            if (i != skipIndex)
            {
                Offer(r, Fragment(number, FrameBytes, i));
            }
        }
    }

    private static SortedSet<int> Lengths()
    {
        var lengths = new SortedSet<int>();
        for (int l = 1; l <= 2600; l++)
        {
            lengths.Add(l);
        }

        for (int k = 1; k * 1180 <= 262144; k++)
        {
            foreach (int delta in new[] { -2, -1, 0, 1, 2 })
            {
                int l = (k * 1180) + delta;
                if (l is >= 1 and <= 262144)
                {
                    lengths.Add(l);
                }
            }
        }

        for (int l = 2600; l <= 262144; l += 4093)
        {
            lengths.Add(l);
        }

        lengths.Add(262143);
        lengths.Add(262144);
        return lengths;
    }

    [Fact]
    public void a9_fragmenter_emits_ceil_datagrams_the_parser_accepts_and_the_reassembler_rejoins()
    {
        int checkedLengths = 0;
        var datagram = new byte[1200];
        foreach (int length in Lengths())
        {
            byte[] frame = FrameOf(length);
            int expected = (length + 1179) / 1180;
            Assert.Equal(expected, Fragmenter.Count(length));
            var sink = new Recorder();
            var reassembler = new Reassembler(2, length, sink);

            for (int index = 0; index < expected; index++)
            {
                int written = Fragmenter.Write(datagram, Session, 1, frame, index);
                Assert.InRange(written, 21, 1200);
                Assert.Equal(Rejection.None, SkeletonParser.Parse(datagram.AsSpan(0, written), out SkeletonMessage message));
                Assert.Equal(MessageType.Fragment, message.Type);
                Assert.Equal(index, message.FragmentIndex);
                Assert.Equal(expected, message.FragmentCount);
                Assert.Equal((uint)length, message.FrameLength);
                Assert.Equal(Math.Min(length - (index * 1180), 1180), message.Payload.Length);
                Assert.Equal(Rejection.None, reassembler.Offer(in message));
            }

            Assert.Equal(1, reassembler.Complete);
            (uint number, byte[] joined) = Assert.Single(sink.Frames);
            Assert.Equal(1u, number);
            Assert.True(frame.AsSpan().SequenceEqual(joined), $"length {length} came back different");
            checkedLengths++;
        }

        Assert.True(checkedLengths > 2800, $"only {checkedLengths} lengths checked");
    }

    [Fact]
    public void a10_a_frame_completes_exactly_once_whatever_the_order_and_duplication()
    {
        var random = new Random(77);
        byte[] expected = FrameOf(FrameBytes);
        int count = (FrameBytes + 1179) / 1180;
        for (int round = 0; round < 400; round++)
        {
            var order = new List<int>(Enumerable.Range(0, count));
            int extras = round % 7;
            for (int e = 0; e < extras; e++)
            {
                order.Add(random.Next(count));
            }

            for (int i = order.Count - 1; i > 0; i--)
            {
                int j = random.Next(i + 1);
                (order[i], order[j]) = (order[j], order[i]);
            }

            var sink = new Recorder();
            var reassembler = new Reassembler(10, FrameBytes, sink);
            foreach (int index in order)
            {
                Assert.Equal(Rejection.None, Offer(reassembler, Fragment(3, FrameBytes, index)));
            }

            Assert.Equal(1, reassembler.Complete);
            Assert.Equal(0, reassembler.Incomplete);
            Assert.Equal(0, reassembler.Corrupt);
            Assert.Equal(0, reassembler.OutOfOrder);
            (uint number, byte[] bytes) = Assert.Single(sink.Frames);
            Assert.Equal(3u, number);
            Assert.True(expected.AsSpan().SequenceEqual(bytes));
        }
    }

    [Fact]
    public void a10_a_frame_missing_a_fragment_is_incomplete_when_a_frame_64_newer_arrives()
    {
        var sink = new Recorder();
        var reassembler = new Reassembler(1000, FrameBytes, sink);
        Frame(reassembler, 0, skipIndex: 5);

        Offer(reassembler, Fragment(63, FrameBytes, 0));
        Assert.Equal(0, reassembler.Incomplete);

        Offer(reassembler, Fragment(64, FrameBytes, 0));
        Assert.Equal(1, reassembler.Incomplete);
        Assert.Equal(0, reassembler.Complete);
        Assert.Empty(sink.Frames);
    }

    [Fact]
    public void a10_frames_still_incomplete_when_end_arrives_count_as_incomplete()
    {
        var sink = new Recorder();
        var reassembler = new Reassembler(1000, FrameBytes, sink);
        Frame(reassembler, 0, skipIndex: 13);
        Frame(reassembler, 1);
        Frame(reassembler, 2, skipIndex: 0);
        Assert.Equal(1, reassembler.Complete);
        Assert.Equal(0, reassembler.Incomplete);

        reassembler.End();

        Assert.Equal(2, reassembler.Incomplete);
        Assert.Equal(1, reassembler.Complete);
        Assert.Equal(new uint[] { 1 }, sink.Frames.Select(f => f.Number));
    }

    [Fact]
    public void a10_a_fragment_of_an_incomplete_closed_frame_is_late_and_changes_nothing_else()
    {
        var sink = new Recorder();
        var reassembler = new Reassembler(1000, FrameBytes, sink);
        Frame(reassembler, 0, skipIndex: 5);
        Offer(reassembler, Fragment(64, FrameBytes, 0));
        Assert.Equal(1, reassembler.Incomplete);
        long complete = reassembler.Complete;

        Offer(reassembler, Fragment(0, FrameBytes, 5));

        Assert.Equal(1, reassembler.Late);
        Assert.Equal(1, reassembler.Incomplete);
        Assert.Equal(complete, reassembler.Complete);
        Assert.Equal(0, reassembler.Corrupt);
        Assert.Equal(0, reassembler.OutOfOrder);
        Assert.Empty(sink.Frames);
    }

    [Fact]
    public void a10_a_fragment_of_a_delivered_frame_is_late_and_changes_nothing_else()
    {
        var sink = new Recorder();
        var reassembler = new Reassembler(1000, FrameBytes, sink);
        Frame(reassembler, 3);
        Assert.Equal(1, reassembler.Complete);

        Offer(reassembler, Fragment(3, FrameBytes, 2));
        Offer(reassembler, Fragment(3, FrameBytes, 0));

        Assert.Equal(2, reassembler.Late);
        Assert.Equal(1, reassembler.Complete);
        Assert.Equal(0, reassembler.Incomplete);
        Assert.Equal(0, reassembler.OutOfOrder);
        Assert.Single(sink.Frames);
    }

    [Fact]
    public void a10_a_fragment_64_or_more_behind_the_newest_frame_is_late_whether_seen_before_or_not()
    {
        var sink = new Recorder();
        var reassembler = new Reassembler(1000, FrameBytes, sink);
        Frame(reassembler, 100);
        Assert.Equal(1, reassembler.Complete);

        // Never seen, 64 behind, 80 behind and 100 behind the newest.
        Offer(reassembler, Fragment(36, FrameBytes, 0));
        Offer(reassembler, Fragment(20, FrameBytes, 3));
        Offer(reassembler, Fragment(0, FrameBytes, 1));

        Assert.Equal(3, reassembler.Late);
        Assert.Equal(1, reassembler.Complete);
        Assert.Equal(0, reassembler.Incomplete);
        Assert.Equal(0, reassembler.OutOfOrder);
        Assert.Single(sink.Frames);

        // 63 behind is still inside the window: accepted, not late.
        Offer(reassembler, Fragment(37, FrameBytes, 0));
        Assert.Equal(3, reassembler.Late);
    }

    [Fact]
    public void a10_a_fragment_seen_before_and_then_64_behind_the_newest_is_late()
    {
        var sink = new Recorder();
        var reassembler = new Reassembler(1000, FrameBytes, sink);
        Offer(reassembler, Fragment(10, FrameBytes, 0));
        Frame(reassembler, 74);
        Assert.Equal(1, reassembler.Incomplete);

        Offer(reassembler, Fragment(10, FrameBytes, 1));

        Assert.Equal(1, reassembler.Late);
        Assert.Equal(1, reassembler.Complete);
        Assert.Equal(1, reassembler.Incomplete);
    }

    [Fact]
    public void a10_a_frame_number_at_or_above_the_accepted_count_is_rejected_as_frame_number()
    {
        var reassembler = new Reassembler(300, FrameBytes, new Recorder());

        Assert.Equal(Rejection.FrameNumber, Offer(reassembler, Fragment(300, FrameBytes, 0)));
        Assert.Equal(Rejection.FrameNumber, Offer(reassembler, Fragment(301, FrameBytes, 0)));
        Assert.Equal(Rejection.FrameNumber, Offer(reassembler, Fragment(uint.MaxValue, FrameBytes, 0)));
        Assert.Equal(Rejection.None, Offer(reassembler, Fragment(299, FrameBytes, 0)));
        Assert.Equal(0, reassembler.Late);
        Assert.Equal(0, reassembler.Complete);
    }

    [Fact]
    public void a10_a_frame_length_other_than_the_accepted_size_is_rejected_as_frame_size()
    {
        var reassembler = new Reassembler(300, FrameBytes, new Recorder());

        Assert.Equal(Rejection.FrameSize, Offer(reassembler, Fragment(1, FrameBytes - 4, 0)));
        Assert.Equal(Rejection.FrameSize, Offer(reassembler, Fragment(1, FrameBytes + 4, 0)));
        Assert.Equal(Rejection.FrameSize, Offer(reassembler, Fragment(1, 1, 0)));
    }

    [Fact]
    public void a10_a_frame_completed_after_a_newer_one_counts_in_out_of_order_and_still_reaches_the_sink()
    {
        var sink = new Recorder();
        var reassembler = new Reassembler(1000, FrameBytes, sink);
        Offer(reassembler, Fragment(4, FrameBytes, 0));
        Frame(reassembler, 5);
        Assert.Equal(0, reassembler.OutOfOrder);

        for (int i = 1; i < (FrameBytes + 1179) / 1180; i++)
        {
            Offer(reassembler, Fragment(4, FrameBytes, i));
        }

        Assert.Equal(1, reassembler.OutOfOrder);
        Assert.Equal(2, reassembler.Complete);
        Assert.Equal(new uint[] { 5, 4 }, sink.Frames.Select(f => f.Number));
        Assert.Equal(0, reassembler.Incomplete);
        Assert.Equal(0, reassembler.Late);
    }
}
