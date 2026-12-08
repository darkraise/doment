using Doment.Core.Seams;
using Doment.Core.Transport;
using Doment.Core.Transport.ErrorCorrection;
using Doment.Protocol.Media;

namespace Doment.Core.Tests;

/// <summary>
/// Acceptance tests of the walking skeleton spec for splitting a frame into datagrams and joining it again (A9, A10).
/// Wire format 0's fragmenter and reassembler are retired, so the statements are held against the packetiser and the
/// frame assembler that replaced them (media transport spec, sections 2 and 3). Packets for the assembler are built
/// byte by byte from section 2.
/// </summary>
public sealed class WalkingSkeletonAcceptance
{
    private const long Frequency = 1_000_000_000;
    private const long Ms = Frequency / 1000;

    // 16,384 bytes: one block of 15 data shards of 1,093 bytes.
    private const int FrameBytes = 64 * 64 * 4;
    private const int Shards = 15;

    private static readonly byte[] Master = MasterBytes();

    private static byte[] MasterBytes()
    {
        var bytes = new byte[MediaLimits.MaxFrameBytes];
        for (int i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)((i * 31) + 7);
        }

        return bytes;
    }

    // A key frame's packet without parity: every frame here is one block.
    private static byte[] Packet(uint number, int length, int index, byte flags = 1, uint? reference = null)
    {
        int shards = (length + 1143) / 1144;
        int shardBytes = (length + shards - 1) / shards;
        int start = index * shardBytes;
        var d = new byte[24 + shardBytes];
        d[0] = 0x44;
        d[1] = 0x4D;
        d[2] = 1;
        d[3] = 43;
        U32(d, 4, number);
        d[8] = 0;
        d[9] = 1;
        d[10] = (byte)index;
        d[11] = (byte)shards;
        d[12] = 0;
        d[13] = flags;
        U32(d, 14, reference ?? number);
        U32(d, 18, (uint)length);
        d[22] = (byte)(shardBytes >> 8);
        d[23] = (byte)shardBytes;
        // The last shard is padded with zero bytes.
        Master.AsSpan(start, Math.Max(0, Math.Min(length - start, shardBytes))).CopyTo(d.AsSpan(24));
        return d;
    }

    private static void U32(byte[] bytes, int at, uint value)
    {
        bytes[at] = (byte)(value >> 24);
        bytes[at + 1] = (byte)(value >> 16);
        bytes[at + 2] = (byte)(value >> 8);
        bytes[at + 3] = (byte)value;
    }

    private sealed class Feed
    {
        private ulong _packetNumber;

        public FrameAssembler Assembler { get; } = new(new ReedSolomon(), FrameBytes, Frequency);

        public AssembleStatus Add(byte[] datagram, long now = 0)
        {
            Assert.Equal(MediaRejection.None, MediaParser.Parse(datagram, out MediaMessage message));
            return Assembler.Add(in message, _packetNumber++, now);
        }

        public void Frame(uint number, int skipIndex = -1)
        {
            for (int i = 0; i < Shards; i++)
            {
                if (i != skipIndex)
                {
                    Assert.Equal(AssembleStatus.Accepted, Add(Packet(number, FrameBytes, i)));
                }
            }
        }

        public List<uint> Complete()
        {
            var frames = new List<uint>();
            while (Assembler.TryTakeComplete(out AssembledFrame frame))
            {
                Assert.True(frame.Bytes.SequenceEqual(Master.AsSpan(0, FrameBytes)), $"frame {frame.Frame} came back different");
                frames.Add(frame.Frame);
            }

            return frames;
        }

        public List<uint> Lost()
        {
            var frames = new List<uint>();
            while (Assembler.TryTakeLost(out uint frame))
            {
                frames.Add(frame);
            }

            return frames;
        }
    }

    // Every length to 2,600, each multiple of 1,144 with its neighbours up to 262,144, and above that each multiple of
    // a full block (200 shards of 1,144 bytes) with its neighbours, up to the largest frame.
    private static SortedSet<int> Lengths()
    {
        var lengths = new SortedSet<int>();
        for (int l = 1; l <= 2600; l++)
        {
            lengths.Add(l);
        }

        for (int k = 1; k * 1144 <= 262144; k++)
        {
            foreach (int delta in new[] { -2, -1, 0, 1, 2 })
            {
                lengths.Add((k * 1144) + delta);
            }
        }

        for (int l = 2600; l <= 262144; l += 4093)
        {
            lengths.Add(l);
        }

        int block = MediaLimits.MaxBlockShards * MediaLimits.MaxShardBytes;
        for (int k = 1; k * block <= MediaLimits.MaxFrameBytes; k++)
        {
            foreach (int delta in new[] { -1, 0, 1 })
            {
                lengths.Add((k * block) + delta);
            }
        }

        lengths.Add(MediaLimits.MaxFrameBytes - 1);
        lengths.Add(MediaLimits.MaxFrameBytes);
        return lengths;
    }

    [Fact]
    public void a9_packetiser_emits_ceil_datagrams_the_parser_accepts_and_the_assembler_rejoins()
    {
        int checkedLengths = 0;
        var codec = new ReedSolomon();
        var packetiser = new Packetiser(codec, MediaLimits.MaxFrameBytes);
        var assembler = new FrameAssembler(codec, MediaLimits.MaxFrameBytes, Frequency);
        var plaintext = new byte[MediaLimits.MaxPlaintext];
        uint number = 0;
        ulong packetNumber = 0;
        foreach (int length in Lengths())
        {
            ReadOnlySpan<byte> frame = Master.AsSpan(0, length);
            int expected = (length + 1143) / 1144;
            number++;
            packetiser.Load(number, frame, FrameKind.Key, number, 0, errorCorrection: false);
            Assert.Equal(expected, packetiser.Remaining);

            int packets = 0;
            while (packetiser.TryNext(plaintext, out int written))
            {
                // Sealing adds a 16-byte header and a 16-byte tag: the datagram is at most 1,200 bytes.
                Assert.InRange(written + 32, 57, 1200);
                Assert.Equal(MediaRejection.None, MediaParser.Parse(plaintext.AsSpan(0, written), out MediaMessage message));
                Assert.Equal(MediaType.Media, message.Type);
                Assert.Equal((uint)length, message.FrameBytes);
                Assert.Equal(0, message.ParityShards);
                Assert.Equal(AssembleStatus.Accepted, assembler.Add(in message, packetNumber++, 0));
                packets++;
            }

            Assert.Equal(expected, packets);
            Assert.True(assembler.TryTakeComplete(out AssembledFrame joined), $"length {length} did not complete");
            Assert.Equal(number, joined.Frame);
            Assert.True(frame.SequenceEqual(joined.Bytes), $"length {length} came back different");
            Assert.False(assembler.TryTakeComplete(out _));
            assembler.Release(number);
            checkedLengths++;
        }

        Assert.False(assembler.TryTakeLost(out _));
        Assert.True(checkedLengths > 2800, $"only {checkedLengths} lengths checked");
    }

    [Fact]
    public void a10_a_frame_completes_exactly_once_whatever_the_order_and_duplication()
    {
        var random = new Random(77);
        for (int round = 0; round < 400; round++)
        {
            var order = new List<int>(Enumerable.Range(0, Shards));
            int extras = round % 7;
            for (int e = 0; e < extras; e++)
            {
                order.Add(random.Next(Shards));
            }

            for (int i = order.Count - 1; i > 0; i--)
            {
                int j = random.Next(i + 1);
                (order[i], order[j]) = (order[j], order[i]);
            }

            var feed = new Feed();
            int accepted = 0;
            foreach (int index in order)
            {
                AssembleStatus status = feed.Add(Packet(3, FrameBytes, index));
                Assert.True(status is AssembleStatus.Accepted or AssembleStatus.Duplicate, status.ToString());
                accepted += status == AssembleStatus.Accepted ? 1 : 0;
            }

            Assert.Equal(Shards, accepted);
            Assert.Equal(new uint[] { 3 }, feed.Complete());
            Assert.Empty(feed.Lost());
        }
    }

    [Fact]
    public void a10_a_frame_missing_a_packet_is_lost_when_its_loss_timer_runs_out_after_a_later_frame_arrives()
    {
        var feed = new Feed();
        feed.Frame(0, skipIndex: 5);

        // Nothing later has arrived: time alone loses no frame.
        feed.Assembler.Advance(1000 * Ms);
        Assert.Empty(feed.Lost());

        // A later frame's first packet starts the 5 ms loss timer.
        Assert.Equal(AssembleStatus.Accepted, feed.Add(Packet(1, FrameBytes, 0), 1010 * Ms));
        feed.Assembler.Advance(1015 * Ms - 1);
        Assert.Empty(feed.Lost());

        feed.Assembler.Advance(1015 * Ms);
        Assert.Equal(new uint[] { 0 }, feed.Lost());
        Assert.Empty(feed.Complete());
    }

    [Fact]
    public void a10_frames_still_incomplete_when_the_stream_ends_count_as_lost()
    {
        var feed = new Feed();
        feed.Frame(0, skipIndex: 13);
        feed.Frame(1);
        feed.Frame(2, skipIndex: 0);
        Assert.Empty(feed.Lost());

        feed.Assembler.EndOfStream();

        Assert.Equal(new uint[] { 0, 2 }, feed.Lost());
        Assert.Equal(new uint[] { 1 }, feed.Complete());
    }

    [Fact]
    public void a10_a_packet_of_a_lost_frame_is_dropped_and_changes_nothing_else()
    {
        var feed = new Feed();
        feed.Frame(0, skipIndex: 5);
        feed.Add(Packet(1, FrameBytes, 0), 10 * Ms);
        feed.Assembler.Advance(15 * Ms);
        Assert.Equal(new uint[] { 0 }, feed.Lost());

        Assert.Equal(AssembleStatus.Duplicate, feed.Add(Packet(0, FrameBytes, 5), 16 * Ms));

        Assert.Empty(feed.Lost());
        Assert.Empty(feed.Complete());
    }

    [Fact]
    public void a10_a_packet_of_a_delivered_frame_is_dropped_and_changes_nothing_else()
    {
        var feed = new Feed();
        feed.Frame(3);
        Assert.Equal(new uint[] { 3 }, feed.Complete());

        Assert.Equal(AssembleStatus.Duplicate, feed.Add(Packet(3, FrameBytes, 2)));
        Assert.Equal(AssembleStatus.Duplicate, feed.Add(Packet(3, FrameBytes, 0)));

        Assert.Empty(feed.Complete());
        Assert.Empty(feed.Lost());
    }

    [Fact]
    public void a10_a_packet_64_or_more_behind_the_newest_frame_is_stale_whether_seen_before_or_not()
    {
        var feed = new Feed();
        feed.Frame(100);
        Assert.Equal(new uint[] { 100 }, feed.Complete());

        // Never seen, 64 behind, 80 behind and 100 behind the newest.
        Assert.Equal(AssembleStatus.Stale, feed.Add(Packet(36, FrameBytes, 0)));
        Assert.Equal(AssembleStatus.Stale, feed.Add(Packet(20, FrameBytes, 3)));
        Assert.Equal(AssembleStatus.Stale, feed.Add(Packet(0, FrameBytes, 1)));

        Assert.Empty(feed.Complete());
        Assert.Empty(feed.Lost());

        // 63 behind is still inside the window: accepted, not stale.
        Assert.Equal(AssembleStatus.Accepted, feed.Add(Packet(37, FrameBytes, 0)));
    }

    [Fact]
    public void a10_a_packet_seen_before_and_then_64_behind_the_newest_is_stale()
    {
        var feed = new Feed();
        Assert.Equal(AssembleStatus.Accepted, feed.Add(Packet(10, FrameBytes, 0)));
        feed.Frame(74);

        Assert.Equal(AssembleStatus.Stale, feed.Add(Packet(10, FrameBytes, 1)));

        Assert.Equal(new uint[] { 74 }, feed.Complete());
        feed.Assembler.Advance(5 * Ms);
        Assert.Equal(new uint[] { 10 }, feed.Lost());
    }

    // Wire format 0 rejected a fragment whose frame number or frame length was not the accepted stream's
    // (`frame-number`, `frame-size`). The media format carries a frame's size in every packet, so the rule that
    // replaces both is `media-inconsistent`: a packet that differs from the first of its frame is dropped.
    [Fact]
    public void a10_a_packet_that_differs_from_the_first_of_its_frame_is_dropped_as_inconsistent()
    {
        var feed = new Feed();
        Assert.Equal(AssembleStatus.Accepted, feed.Add(Packet(1, FrameBytes, 0)));

        Assert.Equal(AssembleStatus.Inconsistent, feed.Add(Packet(1, FrameBytes - 4, 1)));
        Assert.Equal(AssembleStatus.Inconsistent, feed.Add(Packet(1, FrameBytes - 1100, 1)));
        Assert.Equal(AssembleStatus.Inconsistent, feed.Add(Packet(1, FrameBytes, 1, flags: 0)));
        Assert.Equal(AssembleStatus.Inconsistent, feed.Add(Packet(1, FrameBytes, 1, flags: 2)));
        Assert.Equal(AssembleStatus.Inconsistent, feed.Add(Packet(1, FrameBytes, 1, reference: 0)));
        // A frame larger than the stream's largest never opens.
        Assert.Equal(AssembleStatus.Inconsistent, feed.Add(Packet(2, FrameBytes + 4, 0)));

        Assert.Equal(AssembleStatus.Accepted, feed.Add(Packet(1, FrameBytes, 1)));
        Assert.Empty(feed.Complete());
        Assert.Empty(feed.Lost());
    }

    [Fact]
    public void a10_a_frame_completed_after_a_newer_one_is_still_delivered()
    {
        var feed = new Feed();
        Assert.Equal(AssembleStatus.Accepted, feed.Add(Packet(4, FrameBytes, 0)));
        feed.Frame(5);

        for (int i = 1; i < Shards; i++)
        {
            Assert.Equal(AssembleStatus.Accepted, feed.Add(Packet(4, FrameBytes, i)));
        }

        Assert.Equal(new uint[] { 5, 4 }, feed.Complete());
        Assert.Empty(feed.Lost());
    }
}
