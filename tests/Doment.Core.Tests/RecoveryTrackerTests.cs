using Doment.Core.Transport;
using Doment.Protocol.Media;

namespace Doment.Core.Tests;

public sealed class RecoveryTrackerTests
{
    private const long Frequency = 1_000_000_000;
    private const long Ms = Frequency / 1000;
    private const long Interval = Frequency / 120;
    private const long LossTimer = 5 * Ms;
    private const uint None = 0xFFFF_FFFF;

    [Fact]
    public void DecodableChain()
    {
        var tracker = new RecoveryTracker(Frequency);
        Assert.Null(tracker.NewestDecoded);
        Assert.False(tracker.TryTakeDecodable(out _));

        tracker.Complete(1, true, 0, Interval, Interval);
        for (uint frame = 2; frame <= 5; frame++)
        {
            tracker.Complete(frame, false, frame - 1, frame * Interval, frame * Interval);
        }
        Assert.Equal(new uint[] { 1, 2, 3, 4, 5 }, TakeAndDecode(tracker));
        Assert.Equal(5u, tracker.NewestDecoded);

        // A recovery frame is a frame whose reference is an older decoded frame.
        tracker.Complete(9, false, 3, 9 * Interval, 9 * Interval);
        Assert.Equal(new uint[] { 9 }, TakeAndDecode(tracker));
        Assert.Equal(9u, tracker.NewestDecoded);
        Assert.Equal(0, tracker.ReferenceLost);
        Assert.False(tracker.TryTakeUndecodable(out _));
        Assert.Null(Recover(tracker, 10 * Interval));

        // A delta waits until its reference was decoded, not only handed out.
        var strict = new RecoveryTracker(Frequency);
        strict.Complete(1, true, 0, 0, 0);
        strict.Complete(2, false, 1, 0, 0);
        Assert.True(strict.TryTakeDecodable(out uint first));
        Assert.Equal(1u, first);
        Assert.False(strict.TryTakeDecodable(out _));
        strict.Decoded(1);
        Assert.True(strict.TryTakeDecodable(out uint second));
        Assert.Equal(2u, second);

        // Frames that completed out of order still come out in frame order.
        var reordered = new RecoveryTracker(Frequency);
        reordered.Complete(1, true, 0, 0, 0);
        reordered.Complete(3, false, 2, 0, 0);
        reordered.Complete(2, false, 1, 0, 0);
        Assert.Equal(new uint[] { 1, 2, 3 }, TakeAndDecode(reordered));
    }

    [Fact]
    public void HoldsThenGivesUp()
    {
        long start = 7 * Interval;

        // The reference completes: both come out in order.
        RecoveryTracker completes = DecodedThrough(5);
        completes.Complete(7, false, 6, start, start);
        Assert.False(completes.TryTakeDecodable(out _));
        completes.Advance(LossTimer, start + LossTimer - 1);
        Assert.False(completes.TryTakeDecodable(out _));
        completes.Complete(6, false, 5, start - Interval, start + LossTimer - 1);
        Assert.Equal(new uint[] { 6, 7 }, TakeAndDecode(completes));
        Assert.Equal(0, completes.ReferenceLost);
        Assert.False(completes.TryTakeUndecodable(out _));
        Assert.Null(Recover(completes, start + LossTimer));

        // The reference is declared lost.
        RecoveryTracker lost = DecodedThrough(5);
        lost.Complete(7, false, 6, start, start);
        Assert.Equal(0, lost.ReferenceLost);
        lost.Lost(6, start + Ms);
        Assert.Equal(1, lost.ReferenceLost);
        Assert.False(lost.TryTakeDecodable(out _));
        Assert.True(lost.TryTakeUndecodable(out uint dropped));
        Assert.Equal(7u, dropped);
        Assert.False(lost.TryTakeUndecodable(out _));
        Assert.Equal((6u, 5u, 7u), Recover(lost, start + Ms));

        // The reference never completes: the loss timer runs from the held frame's first packet.
        RecoveryTracker absent = DecodedThrough(5);
        absent.Complete(7, false, 6, start, start + 2 * Ms);
        absent.Advance(LossTimer, start + LossTimer - 1);
        Assert.Equal(0, absent.ReferenceLost);
        Assert.Null(Recover(absent, start + LossTimer - 1));
        absent.Advance(LossTimer, start + LossTimer);
        Assert.Equal(1, absent.ReferenceLost);
        Assert.False(absent.TryTakeDecodable(out _));
        Assert.True(absent.TryTakeUndecodable(out dropped));
        Assert.Equal(7u, dropped);
        Assert.Equal((7u, 5u, 7u), Recover(absent, start + LossTimer));

        // A frame held behind another held frame has a complete reference, so only the first one's timer counts.
        RecoveryTracker chain = DecodedThrough(5);
        chain.Complete(8, false, 7, start, start);
        chain.Complete(7, false, 6, start + 2 * Ms, start + 2 * Ms);
        chain.Advance(LossTimer, start + LossTimer + Ms);
        Assert.Equal(0, chain.ReferenceLost);
        chain.Advance(LossTimer, start + LossTimer + 2 * Ms);
        Assert.Equal(2, chain.ReferenceLost);
        Assert.True(chain.TryTakeUndecodable(out dropped));
        Assert.Equal(7u, dropped);
        Assert.True(chain.TryTakeUndecodable(out dropped));
        Assert.Equal(8u, dropped);
        Assert.Equal((7u, 5u, 8u), Recover(chain, start + LossTimer + 2 * Ms));
    }

    [Fact]
    public void RecoverCadence()
    {
        RecoveryTracker tracker = DecodedThrough(5);
        long start = 50 * Ms;
        Assert.Null(Recover(tracker, start));

        tracker.Lost(6, start);
        var written = new List<long>();
        for (long t = start; t < start + 90 * Ms; t += Ms)
        {
            while (Recover(tracker, t) is { } recover)
            {
                Assert.Equal((6u, 5u, 6u), recover);
                written.Add(t - start);
            }
        }
        Assert.Equal(new[] { 0, 20 * Ms, 40 * Ms, 60 * Ms, 80 * Ms }, written);

        // A second loss in the same episode goes out at once with the first field unchanged.
        tracker.Lost(12, start + 90 * Ms);
        Assert.Equal((6u, 5u, 12u), Recover(tracker, start + 90 * Ms));
        Assert.Null(Recover(tracker, start + 110 * Ms - 1));
        Assert.Equal((6u, 5u, 12u), Recover(tracker, start + 110 * Ms));

        // A complete frame that cannot be decoded ends nothing.
        tracker.Complete(13, false, 12, start + 112 * Ms, start + 112 * Ms);
        Assert.Equal((6u, 5u, 13u), Recover(tracker, start + 112 * Ms));
        Assert.Equal(1, tracker.ReferenceLost);

        tracker.Complete(14, false, 5, start + 120 * Ms, start + 120 * Ms);
        for (long t = start + 120 * Ms; t < start + 400 * Ms; t += Ms)
        {
            Assert.Null(Recover(tracker, t));
        }
        Assert.Equal(new uint[] { 14 }, TakeAndDecode(tracker));

        // A loss older than a decodable frame needs no answer; a newer one starts again from the newest decoded.
        tracker.Lost(11, start + 400 * Ms);
        Assert.Null(Recover(tracker, start + 400 * Ms));
        tracker.Lost(20, start + 401 * Ms);
        Assert.Equal((20u, 14u, 20u), Recover(tracker, start + 401 * Ms));
        Assert.Equal(1, tracker.ReferenceLost);

        var nothing = new RecoveryTracker(Frequency);
        nothing.Lost(0, 0);
        Assert.Equal((0u, None, 0u), Recover(nothing, 0));
    }

    private static RecoveryTracker DecodedThrough(uint newest)
    {
        var tracker = new RecoveryTracker(Frequency);
        for (uint frame = 1; frame <= newest; frame++)
        {
            tracker.Complete(frame, frame == 1, frame - 1, frame * Interval, frame * Interval);
        }
        Assert.Equal((int)newest, TakeAndDecode(tracker).Count);
        return tracker;
    }

    private static List<uint> TakeAndDecode(RecoveryTracker tracker)
    {
        var taken = new List<uint>();
        while (tracker.TryTakeDecodable(out uint frame))
        {
            taken.Add(frame);
            tracker.Decoded(frame);
        }
        return taken;
    }

    private static (uint First, uint Decoded, uint Declared)? Recover(RecoveryTracker tracker, long now)
    {
        var plaintext = new byte[MediaLimits.MaxPlaintext];
        if (!tracker.TryWriteRecover(now, plaintext, out int length))
        {
            Assert.Equal(0, length);
            return null;
        }
        Assert.Equal(MediaRejection.None, MediaParser.Parse(plaintext.AsSpan(0, length), out MediaMessage recover));
        Assert.Equal(MediaType.Recover, recover.Type);
        return (recover.FirstUndecodable, recover.NewestDecoded, recover.NewestDeclared);
    }
}
