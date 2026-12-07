using Doment.Core.Transport.ErrorCorrection;
using Doment.Protocol.Media;

namespace Doment.Core.Transport;

public readonly record struct ClientTransportSettings(StreamParameters Accepted, long Frequency, int MaxFrameBytes);

// The client's side of one media stream (spec sections 2 to 4): Media and Timing in, decodable frames out in frame
// order, Recover and Feedback plaintexts out. Single-threaded; every time is a tick count of the caller's clock.
public sealed class ClientTransport
{
    private const int Window = MediaLimits.FrameWindow;

    private readonly FrameAssembler _assembler;
    private readonly FeedbackBuilder _feedback;
    private readonly RecoveryTracker _tracker;

    // Per window slot: the frame handed out (its number + 1) and whether it needed parity.
    private readonly uint[] _handedOut = new uint[Window];
    private readonly bool[] _usedParity = new bool[Window];
    private bool _keyTaken;

    public ClientTransport(ClientTransportSettings settings)
    {
        _assembler = new FrameAssembler(new ReedSolomon(), settings.MaxFrameBytes, settings.Frequency);
        _feedback = new FeedbackBuilder(settings.Frequency);
        _tracker = new RecoveryTracker(settings.Frequency);
    }

    public long ReferenceLost => _tracker.ReferenceLost;

    public long LostInNetwork { get; private set; }

    // Decoded frames that needed at least one parity shard.
    public long FecRecoveredFrames { get; private set; }

    // Key frames handed out after the first one.
    public long KeyFrames { get; private set; }

    public long RecoveryFrames { get; private set; }

    public long MediaInconsistent { get; private set; }

    public long MediaStale { get; private set; }

    // The earliest time Advance or TryNextOutgoing has something to do: long.MinValue for a Feedback that waits for
    // nothing, long.MaxValue for none.
    public long NextDue => Math.Min(Math.Min(_assembler.NextDue, _tracker.NextDue(_assembler.LossTimerTicks)), _feedback.NextDue);

    public void OnMedia(in MediaMessage media, ulong packetNumber, long now)
    {
        _feedback.Arrived(packetNumber, now);
        AssembleStatus status = _assembler.Add(media, packetNumber, now);
        if (status == AssembleStatus.Inconsistent)
        {
            MediaInconsistent++;
        }
        else if (status == AssembleStatus.Stale)
        {
            MediaStale++;
        }
        Settle(now);
    }

    public void OnTiming(in MediaMessage timing, long now)
    {
        _assembler.OnTiming(timing.Frame, now);
        Settle(now);
    }

    // The host's send history holds every packet it sealed, so every sealed packet that is not a Media packet (a
    // Timing too) is reported here for Feedback to name; one left out reads as lost.
    public void Arrived(ulong packetNumber, long now) => _feedback.Arrived(packetNumber, now);

    public void Advance(long now) => Settle(now);

    // The stream is over and the shell takes no more packets: a frame still incomplete is lost in the network, and
    // the frames that waited for it are undecodable.
    public void EndOfStream(long now)
    {
        _assembler.EndOfStream();
        Settle(now);
    }

    // The frame's bytes stay valid until Release. The next frame is on offer once this one was passed to Decoded or
    // DecodeFailed.
    public bool TryTakeFrame(out AssembledFrame frame)
    {
        if (!_tracker.TryTakeDecodable(out uint number) || !_assembler.TryRead(number, out frame))
        {
            frame = default;
            return false;
        }
        _handedOut[number % Window] = number + 1;
        _usedParity[number % Window] = frame.UsedParity;
        if (frame.Key)
        {
            if (_keyTaken)
            {
                KeyFrames++;
            }
            _keyTaken = true;
        }
        else if (frame.Recovery)
        {
            RecoveryFrames++;
        }
        return true;
    }

    public void Release(uint frame) => _assembler.Release(frame);

    public void Decoded(uint frame)
    {
        _tracker.Decoded(frame);
        _feedback.SetNewestDecoded(_tracker.NewestDecoded);
        if (_handedOut[frame % Window] == frame + 1 && _usedParity[frame % Window])
        {
            _usedParity[frame % Window] = false;
            FecRecoveredFrames++;
        }
        FreeUndecodable();
    }

    // A frame handed out that the decoder refused: the frames referencing it cannot be decoded either.
    public void DecodeFailed(uint frame, long now)
    {
        _tracker.Lost(frame, now);
        FreeUndecodable();
    }

    public bool TryNextOutgoing(long now, Span<byte> plaintext, out int length) =>
        _tracker.TryWriteRecover(now, plaintext, out length) || _feedback.TryWrite(now, plaintext, out length);

    private void Settle(long now)
    {
        _assembler.Advance(now);
        long lossTimer = _assembler.LossTimerTicks;
        _feedback.SetLossTimer(lossTimer);
        while (_assembler.TryTakeLost(out uint lost))
        {
            // A frame already handed out lost only its buffer, to a ninth frame.
            if (_handedOut[lost % Window] != lost + 1)
            {
                LostInNetwork++;
                _tracker.Lost(lost, now);
            }
        }
        while (_assembler.TryTakeComplete(out AssembledFrame frame))
        {
            _tracker.Complete(frame.Frame, frame.Key, frame.Reference, frame.FirstPacketAt, now);
        }
        _tracker.Advance(lossTimer, now);
        FreeUndecodable();
    }

    private void FreeUndecodable()
    {
        while (_tracker.TryTakeUndecodable(out uint frame))
        {
            _assembler.Release(frame);
        }
    }
}
