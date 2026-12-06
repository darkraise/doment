using Doment.Protocol.Media;

namespace Doment.Core.Transport;

public sealed class RecoveryTracker
{
    private const int Window = MediaLimits.FrameWindow;
    private const uint NoFrame = 0xFFFF_FFFF;

    private readonly Slot[] _slots = new Slot[Window];
    private readonly uint[] _dropped = new uint[Window];
    private readonly long _recoverInterval;

    private bool _any;
    private uint _newest;
    private long _latest;

    private int _decodable;
    private bool _anyDecodable;
    private uint _newestDecodable;
    private bool _anyTaken;
    private uint _newestTaken;

    private int _droppedHead;
    private int _droppedCount;

    private bool _recovering;
    private uint _firstUndecodable;
    private bool _anyDeclared;
    private uint _newestDeclared;
    private long _recoverDue;

    public RecoveryTracker(long frequency)
    {
        _recoverInterval = frequency / 50;
    }

    public uint? NewestDecoded { get; private set; }

    public long ReferenceLost { get; private set; }

    public void Complete(uint frame, bool key, uint reference, long firstPacketAt, long now)
    {
        _latest = now;
        if (!Admit(frame))
        {
            return;
        }
        ref Slot slot = ref _slots[frame % Window];
        if (slot.Frame == frame && slot.State != State.None)
        {
            return;
        }
        Evict(ref slot);
        slot = new Slot
        {
            Frame = frame,
            Key = key,
            Reference = reference,
            FirstPacketAt = firstPacketAt,
            State = State.Held,
        };
        Resolve(long.MaxValue, now);
    }

    // Also the way a caller reports a frame it took and could not decode.
    public void Lost(uint frame, long now)
    {
        _latest = now;
        if (!Admit(frame))
        {
            return;
        }
        ref Slot slot = ref _slots[frame % Window];
        if (slot.Frame == frame && slot.State != State.None)
        {
            if (slot.State is State.Decoded or State.Lost or State.Undecodable)
            {
                return;
            }
            if (slot.State == State.Decodable)
            {
                _decodable--;
            }
        }
        else
        {
            Evict(ref slot);
            slot = new Slot { Frame = frame };
        }
        slot.State = State.Lost;
        Declare(frame, now);
        Resolve(long.MaxValue, now);
    }

    public void Advance(long lossTimerTicks, long now)
    {
        _latest = now;
        Resolve(lossTimerTicks, now);
    }

    // The earliest time Advance or TryWriteRecover has something to do: the next Recover of an episode, or the loss
    // timer of a held frame whose reference has not arrived. long.MaxValue for neither.
    public long NextDue(long lossTimerTicks)
    {
        long due = _recovering ? _recoverDue : long.MaxValue;
        if (!_any)
        {
            return due;
        }
        for (uint frame = Oldest; ; frame++)
        {
            ref Slot slot = ref _slots[frame % Window];
            if (slot.Frame == frame && slot.State == State.Held && ReferenceState(slot) == State.None)
            {
                due = Math.Min(due, slot.FirstPacketAt + lossTimerTicks);
            }
            if (frame == _newest)
            {
                return due;
            }
        }
    }

    public bool TryTakeDecodable(out uint frame)
    {
        if (_decodable > 0)
        {
            for (uint candidate = Oldest; ; candidate++)
            {
                ref Slot slot = ref _slots[candidate % Window];
                if (slot.Frame == candidate && slot.State == State.Decodable)
                {
                    slot.State = State.Taken;
                    _decodable--;
                    _anyTaken = true;
                    _newestTaken = candidate;
                    frame = candidate;
                    return true;
                }
                if (candidate == _newest)
                {
                    break;
                }
            }
        }
        frame = 0;
        return false;
    }

    // Complete frames that will never be handed out, so the caller can free their buffers.
    public bool TryTakeUndecodable(out uint frame)
    {
        if (_droppedCount == 0)
        {
            frame = 0;
            return false;
        }
        frame = _dropped[_droppedHead];
        _droppedHead = (_droppedHead + 1) % Window;
        _droppedCount--;
        return true;
    }

    public void Decoded(uint frame)
    {
        if (NewestDecoded is not { } newest || frame > newest)
        {
            NewestDecoded = frame;
        }
        if (!InWindow(frame))
        {
            return;
        }
        ref Slot slot = ref _slots[frame % Window];
        if (slot.Frame == frame && slot.State != State.None)
        {
            if (slot.State == State.Decodable)
            {
                _decodable--;
            }
            slot.State = State.Decoded;
            Resolve(long.MaxValue, _latest);
        }
    }

    public bool TryWriteRecover(long now, Span<byte> plaintext, out int length)
    {
        if (!_recovering || now < _recoverDue)
        {
            length = 0;
            return false;
        }
        length = MediaWriter.WriteRecover(plaintext, _firstUndecodable, NewestDecoded ?? NoFrame, _newestDeclared);
        _recoverDue = now + _recoverInterval;
        return true;
    }

    private uint Oldest => _newest >= Window - 1 ? _newest - (Window - 1) : 0;

    private bool InWindow(uint frame) => _any && frame <= _newest && _newest - frame < Window;

    private bool Admit(uint frame)
    {
        if (!_any || frame > _newest)
        {
            _any = true;
            _newest = frame;
        }
        return _newest - frame < Window;
    }

    private void Evict(ref Slot slot)
    {
        if (slot.State is State.Held or State.Decodable)
        {
            if (slot.State == State.Decodable)
            {
                _decodable--;
            }
            Drop(slot.Frame);
        }
    }

    // Frames are settled oldest first, so a frame's reference has its final state for this pass before the frame
    // is looked at.
    private void Resolve(long lossTimerTicks, long now)
    {
        if (!_any)
        {
            return;
        }
        for (uint frame = Oldest; ; frame++)
        {
            ref Slot slot = ref _slots[frame % Window];
            if (slot.Frame == frame && slot.State == State.Held)
            {
                Settle(ref slot, lossTimerTicks, now);
            }
            if (frame == _newest)
            {
                return;
            }
        }
    }

    private void Settle(ref Slot slot, long lossTimerTicks, long now)
    {
        // A frame older than one already handed out can no longer be shown in frame order.
        if (_anyTaken && slot.Frame < _newestTaken)
        {
            Undecodable(ref slot, now);
            return;
        }
        if (slot.Key)
        {
            Decodable(ref slot);
            return;
        }
        switch (ReferenceState(slot))
        {
            case State.Decoded:
                Decodable(ref slot);
                break;
            case State.Lost or State.Undecodable:
                Undecodable(ref slot, now);
                break;
            case State.None when now - slot.FirstPacketAt >= lossTimerTicks:
                Undecodable(ref slot, now);
                break;
        }
    }

    private State ReferenceState(in Slot slot)
    {
        if (slot.Reference >= slot.Frame || !InWindow(slot.Reference))
        {
            return State.None;
        }
        ref Slot reference = ref _slots[slot.Reference % Window];
        return reference.Frame == slot.Reference ? reference.State : State.None;
    }

    private void Decodable(ref Slot slot)
    {
        slot.State = State.Decodable;
        _decodable++;
        if (!_anyDecodable || slot.Frame > _newestDecodable)
        {
            _anyDecodable = true;
            _newestDecodable = slot.Frame;
        }
        if (_recovering && slot.Frame > _firstUndecodable)
        {
            _recovering = false;
        }
    }

    private void Undecodable(ref Slot slot, long now)
    {
        slot.State = State.Undecodable;
        ReferenceLost++;
        Drop(slot.Frame);
        Declare(slot.Frame, now);
    }

    private void Drop(uint frame)
    {
        if (_droppedCount == Window)
        {
            _droppedHead = (_droppedHead + 1) % Window;
            _droppedCount--;
        }
        _dropped[(_droppedHead + _droppedCount) % Window] = frame;
        _droppedCount++;
    }

    private void Declare(uint frame, long now)
    {
        if (!_anyDeclared || frame > _newestDeclared)
        {
            _anyDeclared = true;
            _newestDeclared = frame;
        }
        // The stream already continues past this frame.
        if (_anyDecodable && frame < _newestDecodable)
        {
            return;
        }
        if (!_recovering)
        {
            _recovering = true;
            _firstUndecodable = frame;
        }
        else if (frame < _firstUndecodable)
        {
            _firstUndecodable = frame;
        }
        _recoverDue = now;
    }

    private enum State : byte
    {
        None,
        Held,
        Decodable,
        Taken,
        Decoded,
        Lost,
        Undecodable,
    }

    private struct Slot
    {
        public uint Frame;
        public uint Reference;
        public long FirstPacketAt;
        public bool Key;
        public State State;
    }
}
