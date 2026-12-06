using Doment.Core.Seams;
using Doment.Core.Transport;
using Doment.Protocol.Media;

namespace Doment.Core.Tests;

public sealed class RecoveryResponderTests
{
    private const long Frequency = 1_000_000_000;
    private const long Ms = Frequency / 1000;
    private const long Interval = Frequency / 120;
    private const uint None = 0xFFFF_FFFF;

    [Fact]
    public void RecoveryOrKey()
    {
        // Frames 0 to 52 were encoded, so the 16 newest are 37 to 52; the opening key frame's window ends at 500 ms.
        long now = 52 * Interval;
        foreach (
            (uint decoded, uint? recoverFrom) in new (uint, uint?)[] { (45, 45), (37, 37), (36, null), (30, null), (None, null) }
        )
        {
            RecoveryResponder responder = EncodedThrough(52);
            Assert.False(responder.TryTakeRequest(now, 3, out _));
            Recover(responder, 50, decoded, 50, now);
            Assert.True(responder.TryTakeRequest(600 * Ms, 3, out EncoderRequest request));
            Assert.Equal(new EncoderRequest(3, null, null, recoverFrom, recoverFrom is null), request);
            Assert.False(responder.TryTakeRequest(600 * Ms, 4, out _));
        }

        RecoveryResponder immediate = EncodedThrough(52);
        Recover(immediate, 50, 45, 50, now);
        Assert.True(immediate.TryTakeRequest(now, 1, out _));

        // A frame the encoder skipped is not one of its frames, however recent its number.
        var skipped = new RecoveryResponder(Frequency);
        Encode(skipped, 0, 44);
        Encode(skipped, 46, 52);
        Recover(skipped, 50, 45, 50, now);
        Assert.True(skipped.TryTakeRequest(600 * Ms, 1, out EncoderRequest key));
        Assert.Equal(new EncoderRequest(1, null, null, null, true), key);
    }

    [Fact]
    public void AnswersOnce()
    {
        RecoveryResponder responder = EncodedThrough(52);
        long now = 52 * Interval;
        Recover(responder, 50, 45, 50, now);
        Assert.True(responder.TryTakeRequest(now, 7, out EncoderRequest request));
        Assert.Equal(new EncoderRequest(7, null, null, 45, false), request);

        // The answer is requested and no lease shows it: frames the encoder made before reading the request.
        responder.Encoded(53, FrameKind.Delta, 52, 6, 53 * Interval);
        responder.Encoded(54, FrameKind.Delta, 53, 6, 54 * Interval);
        for (int i = 1; i <= 5; i++)
        {
            Recover(responder, 50, 45, (uint)(50 + i), now + i * 20 * Ms);
            Assert.False(responder.TryTakeRequest(now + i * 20 * Ms, 8, out _));
        }

        responder.Encoded(55, FrameKind.Recovery, 45, 7, 55 * Interval);
        Assert.Equal(1, responder.RecoveryFrames);
        now = 56 * Interval;

        // The answer is still arriving while the client has declared nothing at or past it.
        Recover(responder, 50, 45, 54, now);
        Assert.False(responder.TryTakeRequest(now, 8, out _));
        // The client decoded the answer.
        Recover(responder, 50, 55, 56, now);
        Assert.False(responder.TryTakeRequest(now, 8, out _));

        // The answer was lost: the client declared a frame at or past it and has decoded nothing newer.
        Recover(responder, 50, 45, 55, now);
        Assert.True(responder.TryTakeRequest(now, 8, out request));
        Assert.Equal(new EncoderRequest(8, null, null, 45, false), request);
        Recover(responder, 50, 45, 56, now + 20 * Ms);
        Assert.False(responder.TryTakeRequest(now + 20 * Ms, 9, out _));

        // A key frame the encoder made in place of the recovery frame is the answer.
        responder.Encoded(56, FrameKind.Delta, 55, 7, 56 * Interval);
        responder.Encoded(57, FrameKind.Key, 57, 9, 57 * Interval);
        Assert.Equal(1, responder.KeyFrames);
        now = 58 * Interval;
        Recover(responder, 50, 45, 56, now);
        Assert.False(responder.TryTakeRequest(now, 10, out _));

        // A loss after the answer is a new loss.
        Recover(responder, 58, 57, 58, now);
        Assert.True(responder.TryTakeRequest(now, 10, out request));
        Assert.Equal(new EncoderRequest(10, null, null, 57, false), request);
        Assert.Equal(1, responder.RecoveryFrames);
    }

    [Fact]
    public void KeyFrameWindow()
    {
        var opening = new RecoveryResponder(Frequency);
        Encode(opening, 0, 12);
        Recover(opening, 10, None, 10, 100 * Ms);
        Assert.False(opening.TryTakeRequest(500 * Ms - 1, 1, out _));
        Assert.True(opening.TryTakeRequest(500 * Ms, 1, out EncoderRequest first));
        Assert.Equal(new EncoderRequest(1, null, null, null, true), first);
        Assert.Equal(0, opening.KeyFrames);

        RecoveryResponder responder = Waiting(out long keyAt, out long second);
        Assert.Equal(1, responder.KeyFrames);
        Assert.Equal(0, responder.RecoveryFrames);
        Assert.InRange(second - keyAt, 250 * Ms, 300 * Ms);
        Assert.False(responder.TryTakeRequest(second, 2, out _));
        // A decoded frame older than the loss cancels nothing.
        responder.OnNewestDecoded(null, second);
        responder.OnNewestDecoded(167, second);
        Assert.False(responder.TryTakeRequest(keyAt + 500 * Ms - 1, 2, out _));
        Assert.True(responder.TryTakeRequest(keyAt + 500 * Ms, 2, out EncoderRequest later));
        Assert.Equal(new EncoderRequest(2, null, null, null, true), later);
        responder.Encoded(200, FrameKind.Key, 200, 2, keyAt + 510 * Ms);
        Assert.Equal(2, responder.KeyFrames);

        RecoveryResponder cancelled = Waiting(out keyAt, out second);
        cancelled.OnNewestDecoded(168, second + Ms);
        Assert.False(cancelled.TryTakeRequest(keyAt + 500 * Ms, 2, out _));
        Assert.False(cancelled.TryTakeRequest(keyAt + 5000 * Ms, 2, out _));

        // A Recover reporting a decoded frame past the loss cancels the wait too; its own loss is answered by its rule.
        RecoveryResponder moved = Waiting(out keyAt, out second);
        Encode(moved, 171, 175, 1);
        Recover(moved, 175, 170, 175, second + 60 * Ms);
        Assert.True(moved.TryTakeRequest(second + 60 * Ms, 2, out EncoderRequest recovery));
        Assert.Equal(new EncoderRequest(2, null, null, 170, false), recovery);
        moved.Encoded(176, FrameKind.Recovery, 170, 2, 176 * Interval);
        Assert.Equal(1, moved.RecoveryFrames);
        Assert.Equal(1, moved.KeyFrames);
        Assert.False(moved.TryTakeRequest(keyAt + 500 * Ms, 3, out _));
    }

    // A key-frame answer was encoded at `keyAt`; 300 ms after it was requested a second loss needs a key frame too.
    private static RecoveryResponder Waiting(out long keyAt, out long second)
    {
        RecoveryResponder responder = EncodedThrough(132);
        long first = 132 * Interval;
        Recover(responder, 130, None, 130, first);
        Assert.True(responder.TryTakeRequest(first, 1, out EncoderRequest request));
        Assert.True(request.KeyFrame);
        responder.Encoded(133, FrameKind.Delta, 132, 0, 133 * Interval);
        keyAt = 134 * Interval;
        responder.Encoded(134, FrameKind.Key, 134, 1, keyAt);
        Encode(responder, 135, 170, 1);
        second = first + 300 * Ms;
        Recover(responder, 168, 140, 168, second);
        return responder;
    }

    private static RecoveryResponder EncodedThrough(uint newest)
    {
        var responder = new RecoveryResponder(Frequency);
        Encode(responder, 0, newest);
        return responder;
    }

    private static void Encode(RecoveryResponder responder, uint from, uint to, uint requestNumber = 0)
    {
        for (uint frame = from; frame <= to; frame++)
        {
            responder.Encoded(
                frame,
                frame == 0 ? FrameKind.Key : FrameKind.Delta,
                frame == 0 ? 0 : frame - 1,
                requestNumber,
                frame * Interval
            );
        }
    }

    private static void Recover(RecoveryResponder responder, uint first, uint decoded, uint declared, long now)
    {
        var plaintext = new byte[MediaLimits.MaxPlaintext];
        int length = MediaWriter.WriteRecover(plaintext, first, decoded, declared);
        Assert.Equal(MediaRejection.None, MediaParser.Parse(plaintext.AsSpan(0, length), out MediaMessage recover));
        responder.OnRecover(recover, now);
    }
}
