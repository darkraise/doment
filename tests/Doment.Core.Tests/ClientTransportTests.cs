using System.Numerics;
using Doment.Core.Seams;
using Doment.Core.TestStream;
using Doment.Core.Transport;
using Doment.Core.Transport.ErrorCorrection;
using Doment.Protocol.Media;

namespace Doment.Core.Tests;

public sealed class ClientTransportTests
{
    private const long Frequency = 1_000_000_000;
    private const long Ms = Frequency / 1000;
    private const uint None = 0xFFFF_FFFF;
    private const int MaxFrameBytes = 400_000;

    // One block of k 3: m 1 at r 0.10, m 2 at r 0.50.
    private const int DeltaBytes = 3000;

    // One block of k 11, m 2 at r 0.10.
    private const int KeyBytes = 12_000;

    [Fact]
    public void DeliversDecodableFrames()
    {
        var rig = new Rig();
        var sent = new Dictionary<uint, byte[]>();

        // Frame 1 arrives before frame 0: complete, and held for its reference.
        long first1 = rig.Now;
        sent[1] = rig.Deliver(1, FrameKind.Delta, 0);
        Assert.False(rig.Transport.TryTakeFrame(out _));
        Assert.Single(rig.Outgoing(rig.Now));
        Assert.Equal(first1 + 5 * Ms, rig.Transport.NextDue);

        sent[0] = rig.Deliver(0, FrameKind.Key, 0);
        for (uint frame = 2; frame <= 4; frame++)
        {
            sent[frame] = rig.Deliver(frame, FrameKind.Delta, frame - 1);
        }
        for (uint frame = 0; frame <= 4; frame++)
        {
            Take(rig, frame, sent[frame], frame == 0 ? FrameKind.Key : FrameKind.Delta, frame == 0 ? 0 : frame - 1);
        }
        for (uint frame = 5; frame <= 9; frame++)
        {
            rig.Now = frame * 2 * Ms;
            Take(rig, frame, rig.Deliver(frame, FrameKind.Delta, frame - 1), FrameKind.Delta, frame - 1);
        }
        Assert.Equal(0, rig.Transport.KeyFrames);

        rig.Now = 20 * Ms;
        Take(rig, 10, rig.Deliver(10, FrameKind.Key, 10), FrameKind.Key, 10);
        Assert.Equal(1, rig.Transport.KeyFrames);
        Assert.Equal(0, rig.Transport.RecoveryFrames);
        Assert.Equal(0, rig.Transport.LostInNetwork);
        Assert.Equal(0, rig.Transport.ReferenceLost);
        Assert.Equal(0, rig.Transport.FecRecoveredFrames);
        Assert.Equal(0, rig.Transport.MediaInconsistent);
        Assert.Equal(0, rig.Transport.MediaStale);

        // A first packet whose shard count is not the packetiser's for its frame bytes.
        var bad = new byte[MediaLimits.MediaHeaderBytes + 1000];
        MediaWriter.WriteMediaHead(bad, 11, 0, 1, 0, 4, 1, false, false, 10, DeltaBytes, 1000);
        rig.Media(bad);
        Assert.Equal(1, rig.Transport.MediaInconsistent);

        rig.Now = 160 * Ms;
        Take(rig, 80, rig.Deliver(80, FrameKind.Key, 80), FrameKind.Key, 80);
        Assert.Equal(2, rig.Transport.KeyFrames);
        ulong before = rig.Number;
        rig.Deliver(10, FrameKind.Key, 10);
        Assert.Equal((long)(rig.Number - before), rig.Transport.MediaStale);
        Assert.False(rig.Transport.TryTakeFrame(out _));
        Assert.Equal(0, rig.Transport.LostInNetwork);
    }

    [Fact]
    public void LossBecomesRecover()
    {
        var rig = new Rig();
        for (uint frame = 0; frame <= 4; frame++)
        {
            rig.Now = frame * 2 * Ms;
            rig.Deliver(frame, frame == 0 ? FrameKind.Key : FrameKind.Delta, frame == 0 ? 0 : frame - 1);
            Assert.Equal([frame], rig.DecodeAll());
            rig.Outgoing(rig.Now);
        }

        // Frame 5 keeps two of its four shards, one fewer than k.
        rig.Now = 10 * Ms;
        rig.Deliver(5, FrameKind.Delta, 4, drop: i => i is 1 or 2);
        long first6 = 12 * Ms;
        for (uint frame = 6; frame <= 8; frame++)
        {
            rig.Now = frame * 2 * Ms;
            rig.Deliver(frame, FrameKind.Delta, frame - 1);
        }
        Assert.Empty(rig.DecodeAll());

        long lost = first6 + 5 * Ms;
        rig.Transport.Advance(lost - 1);
        Assert.Empty(rig.Outgoing(lost - 1));
        Assert.Equal(0, rig.Transport.LostInNetwork);
        Assert.Equal(0, rig.Transport.ReferenceLost);
        Assert.Equal(lost, rig.Transport.NextDue);

        rig.Transport.Advance(lost);
        Assert.Equal(1, rig.Transport.LostInNetwork);
        Assert.Equal(3, rig.Transport.ReferenceLost);
        Assert.Empty(rig.DecodeAll());
        Assert.Equal([new Outgoing(MediaType.Recover, 5, 4, 8, 0, 0, 0)], rig.Outgoing(lost));

        // The Feedback due since 21 ms waits behind the Recover.
        List<Outgoing> both = rig.Outgoing(lost + 20 * Ms);
        Assert.Equal([MediaType.Recover, MediaType.Feedback], both.Select(o => o.Type));
        Assert.Equal(new Outgoing(MediaType.Recover, 5, 4, 8, 0, 0, 0), both[0]);
        Assert.Equal(4u, both[1].NewestDecoded);

        for (int i = 2; i <= 4; i++)
        {
            long due = lost + i * 20 * Ms;
            rig.Transport.Advance(due - 1);
            Assert.Empty(rig.Outgoing(due - 1));
            Assert.Equal(due, rig.Transport.NextDue);
            rig.Transport.Advance(due);
            Assert.Equal([new Outgoing(MediaType.Recover, 5, 4, 8, 0, 0, 0)], rig.Outgoing(due));
        }

        rig.Now = lost + 81 * Ms;
        rig.Deliver(9, FrameKind.Recovery, 4);
        Assert.Equal([9u], rig.DecodeAll());
        Assert.Equal(1, rig.Transport.RecoveryFrames);
        Assert.Equal(0, rig.Transport.KeyFrames);
        for (int i = 5; i <= 8; i++)
        {
            rig.Transport.Advance(lost + i * 20 * Ms);
            Assert.DoesNotContain(rig.Outgoing(lost + i * 20 * Ms), o => o.Type == MediaType.Recover);
        }

        // Frames 6 to 8 left their buffers when they became undecodable, so six complete frames wait and none is evicted.
        rig.Now = lost + 200 * Ms;
        for (uint frame = 10; frame <= 15; frame++)
        {
            rig.Deliver(frame, FrameKind.Delta, frame - 1);
        }
        Assert.Equal([10u, 11u, 12u, 13u, 14u, 15u], rig.DecodeAll());
        Assert.Equal(1, rig.Transport.LostInNetwork);
        Assert.Equal(3, rig.Transport.ReferenceLost);

        // A frame the decoder refused is a loss the host has to answer.
        rig.Outgoing(rig.Now);
        rig.Deliver(16, FrameKind.Delta, 15);
        Assert.True(rig.Transport.TryTakeFrame(out AssembledFrame refused));
        Assert.Equal(16u, refused.Frame);
        rig.Transport.Release(16);
        rig.Transport.DecodeFailed(16, rig.Now);
        Assert.Contains(new Outgoing(MediaType.Recover, 16, 15, 16, 0, 0, 0), rig.Outgoing(rig.Now));
        Assert.Equal(1, rig.Transport.LostInNetwork);
    }

    [Fact]
    public void EndOfStreamCountsWhatIsIncomplete()
    {
        var rig = new Rig();
        rig.Deliver(0, FrameKind.Key, 0);
        Assert.Equal([0u], rig.DecodeAll());

        // Frame 1 keeps two of its four shards, one fewer than k; frame 2 is whole and waits for it; frame 3, the
        // newest, keeps two of four and no later packet starts its loss timer.
        rig.Now = 2 * Ms;
        rig.Deliver(1, FrameKind.Delta, 0, drop: i => i is 1 or 2);
        rig.Deliver(2, FrameKind.Delta, 1);
        rig.Deliver(3, FrameKind.Delta, 2, drop: i => i is 1 or 2);
        Assert.Empty(rig.DecodeAll());
        Assert.Equal(0, rig.Transport.LostInNetwork);

        rig.Transport.EndOfStream(rig.Now);

        Assert.Equal(2, rig.Transport.LostInNetwork);
        Assert.Equal(1, rig.Transport.ReferenceLost);
        Assert.Empty(rig.DecodeAll());
    }

    [Fact]
    public void FeedbackFlows()
    {
        var rig = new Rig();
        var feedbacks = new List<(long At, Outgoing Feedback)>();
        uint? newest = null;

        // One packet a millisecond: five Media packets a frame at r 0.50 and its Timing.
        void Frame(uint frame, bool loseFirst, bool checkDue)
        {
            List<byte[]> packets = rig.Packets(
                frame,
                frame == 0 ? FrameKind.Key : FrameKind.Delta,
                frame == 0 ? 0 : frame - 1,
                0.5
            );
            for (int i = 0; i <= packets.Count; i++)
            {
                if (i == packets.Count)
                {
                    rig.Timing(frame);
                }
                else if (loseFirst && i == 0)
                {
                    rig.Number++;
                }
                else
                {
                    rig.Media(packets[i]);
                }

                foreach (uint decoded in rig.DecodeAll())
                {
                    newest = decoded;
                }
                List<Outgoing> written = rig.Outgoing(rig.Now);
                foreach (Outgoing feedback in written)
                {
                    Assert.Equal(MediaType.Feedback, feedback.Type);
                    Assert.Equal(newest ?? None, feedback.NewestDecoded);
                    feedbacks.Add((rig.Now, feedback));
                }
                if (checkDue)
                {
                    Assert.Equal(written.Count > 0 ? long.MaxValue : feedbacks[^1].At + 20 * Ms, rig.Transport.NextDue);
                }
                rig.Now += Ms;
            }
        }

        for (uint frame = 0; frame < 20; frame++)
        {
            Frame(frame, false, true);
        }
        int packets = (int)(rig.Number - 1);
        Assert.Equal(Enumerable.Range(0, (packets - 1) / 20 + 1).Select(i => i * 20 * Ms), feedbacks.Select(f => f.At));
        ulong next = 1;
        foreach ((_, Outgoing feedback) in feedbacks)
        {
            Assert.Equal(next, feedback.FirstPacket);
            Assert.Equal(feedback.Count, feedback.Received);
            next += (ulong)feedback.Count;
        }
        Assert.Equal(0, rig.Transport.FecRecoveredFrames);

        int reported = feedbacks.Count;
        for (uint frame = 20; frame < 28; frame++)
        {
            Frame(frame, frame % 2 == 0, false);
        }
        rig.Transport.Advance(rig.Now + 25 * Ms);
        feedbacks.AddRange(rig.Outgoing(rig.Now + 25 * Ms).Select(f => (rig.Now + 25 * Ms, f)));

        Assert.Equal(27u, newest);
        Assert.Equal(4, rig.Transport.FecRecoveredFrames);
        Assert.Equal(0, rig.Transport.LostInNetwork);
        Assert.Equal(4, feedbacks.Skip(reported).Sum(f => f.Feedback.Count - f.Feedback.Received));
        Assert.Equal(rig.Number - 1, (ulong)feedbacks.Sum(f => f.Feedback.Count));
        Assert.All(feedbacks.Zip(feedbacks.Skip(1)), pair => Assert.True(pair.Second.At - pair.First.At >= 20 * Ms));
    }

    // Takes the next frame as a client does: decode, release the buffer, report it decoded.
    private static void Take(Rig rig, uint frame, byte[] bytes, FrameKind kind, uint reference)
    {
        Assert.True(rig.Transport.TryTakeFrame(out AssembledFrame taken));
        Assert.Equal(frame, taken.Frame);
        Assert.Equal(kind == FrameKind.Key, taken.Key);
        Assert.Equal(kind == FrameKind.Recovery, taken.Recovery);
        Assert.Equal(reference, taken.Reference);
        Assert.True(taken.Bytes.SequenceEqual(bytes));
        // The next frame waits until this one was decoded.
        Assert.False(rig.Transport.TryTakeFrame(out _));
        rig.Transport.Release(frame);
        rig.Transport.Decoded(frame);
    }

    // First, NewestDecoded and Declared are a Recover's fields; NewestDecoded, FirstPacket, Count and Received
    // (packets marked received) a Feedback's.
    private readonly record struct Outgoing(
        MediaType Type,
        uint First,
        uint NewestDecoded,
        uint Declared,
        ulong FirstPacket,
        int Count,
        int Received
    );

    private sealed class Rig
    {
        private readonly Packetiser _packetiser = new(new ReedSolomon(), MaxFrameBytes);
        private readonly byte[] _plaintext = new byte[MediaLimits.MaxPlaintext];

        public ClientTransport Transport { get; } =
            new(new ClientTransportSettings(new StreamParameters(600, 120, 256, 256), Frequency, MaxFrameBytes));

        public ulong Number { get; set; } = 1;

        public long Now { get; set; }

        public List<byte[]> Packets(uint frame, FrameKind kind, uint reference, double r) =>
            Packets(frame, kind, reference, r, out _);

        // A lost packet keeps its packet number and its place in time.
        public byte[] Deliver(uint frame, FrameKind kind, uint reference, Func<int, bool>? drop = null)
        {
            List<byte[]> packets = Packets(frame, kind, reference, 0.10, out byte[] bytes);
            for (int i = 0; i < packets.Count; i++)
            {
                if (drop is not null && drop(i))
                {
                    Number++;
                }
                else
                {
                    Media(packets[i]);
                }
                Now += Ms / 10;
            }
            return bytes;
        }

        public void Media(byte[] packet)
        {
            Assert.Equal(MediaRejection.None, MediaParser.Parse(packet, out MediaMessage media));
            Transport.OnMedia(media, Number++, Now);
        }

        public void Timing(uint frame)
        {
            int length = MediaWriter.WriteTiming(_plaintext, frame, TimingOutcome.Sent, 0, 0, 0);
            Assert.Equal(MediaRejection.None, MediaParser.Parse(_plaintext.AsSpan(0, length), out MediaMessage timing));
            Transport.OnTiming(timing, Now);
            Transport.Arrived(Number++, Now);
        }

        public List<uint> DecodeAll()
        {
            var frames = new List<uint>();
            while (Transport.TryTakeFrame(out AssembledFrame frame))
            {
                Assert.True(ReferenceFrames.Verify(frame.Frame, frame.Bytes));
                frames.Add(frame.Frame);
                Transport.Release(frame.Frame);
                Transport.Decoded(frame.Frame);
            }
            return frames;
        }

        public List<Outgoing> Outgoing(long now)
        {
            var written = new List<Outgoing>();
            while (Transport.TryNextOutgoing(now, _plaintext, out int length))
            {
                Assert.Equal(MediaRejection.None, MediaParser.Parse(_plaintext.AsSpan(0, length), out MediaMessage m));
                if (m.Type == MediaType.Recover)
                {
                    written.Add(new Outgoing(m.Type, m.FirstUndecodable, m.NewestDecoded, m.NewestDeclared, 0, 0, 0));
                }
                else
                {
                    int received = 0;
                    foreach (byte b in m.Received)
                    {
                        received += BitOperations.PopCount(b);
                    }
                    written.Add(new Outgoing(m.Type, 0, m.NewestDecoded, 0, m.FirstPacket, m.Count, received));
                }
            }
            return written;
        }

        private List<byte[]> Packets(uint frame, FrameKind kind, uint reference, double r, out byte[] bytes)
        {
            bytes = new byte[kind == FrameKind.Key ? KeyBytes : DeltaBytes];
            ReferenceFrames.Write(frame, reference, kind, bytes);
            _packetiser.Load(frame, bytes, kind, reference, r, true);
            var packets = new List<byte[]>();
            while (_packetiser.TryNext(_plaintext, out int length))
            {
                packets.Add(_plaintext[..length]);
            }
            return packets;
        }
    }
}
