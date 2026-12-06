using System.Buffers.Binary;
using Doment.Protocol.Media;

namespace Doment.Core.Transport;

public enum ControlStatus
{
    Ok,
    Rejected,
}

// One side of the reliable ordered control stream (spec section 7): one record per datagram sent, sequence numbers
// from 1, a cumulative ack of the peer's stream, 64 datagrams unacknowledged at most, and up to 64 buffered ahead of
// the next one expected.
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Naming",
    "CA1711:Identifiers should not have incorrect suffix",
    Justification = "The spec's name for the reliable ordered stream of control records; it is not a System.IO.Stream."
)]
public sealed class ControlStream
{
    private const int Window = MediaLimits.ControlWindow;
    private const int ReceiveSlots = Window + 1;
    private const int HeadBytes = 12;
    private const int RecordHeaderBytes = 3;
    private const int ReceiveSlotBytes = MediaLimits.MaxPlaintext - HeadBytes;

    private readonly long _minimumResend;
    private readonly long _maximumResend;
    private readonly long _ackDelay;
    private readonly long _timeout;

    private readonly byte[] _sendBodies = new byte[Window * MediaLimits.MaxRecordBytes];
    private readonly int[] _sendLengths = new int[Window];
    private readonly RecordKind[] _sendKinds = new RecordKind[Window];
    private readonly long[] _firstSent = new long[Window];
    private readonly long[] _lastSent = new long[Window];
    private readonly long[] _resendAfter = new long[Window];
    private uint _acked;
    private uint _sent;
    private uint _enqueued;
    private long _roundTrip;
    private bool _hasRoundTrip;

    // A datagram's records stay in its slot until every one of them is taken.
    private readonly byte[] _received = new byte[ReceiveSlots * ReceiveSlotBytes];
    private readonly int[] _receivedLengths = new int[ReceiveSlots];
    private readonly bool[] _filled = new bool[ReceiveSlots];
    private uint _inOrder;
    private uint _taken;
    private int _takeOffset;
    private bool _ackPending;
    private long _ackDue;

    public ControlStream(long frequency)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(frequency, 1000);
        _minimumResend = frequency * 50 / 1000;
        _maximumResend = frequency;
        // Half of the 20 ms an ack may take, which leaves the rest to the caller's timer.
        _ackDelay = frequency * 10 / 1000;
        _timeout = frequency * 10;
    }

    public bool AllAcknowledged => _acked == _enqueued;

    // The earliest time TryWrite has a datagram: long.MinValue for one never sent, long.MaxValue for none.
    public long NextDue
    {
        get
        {
            if (_sent != _enqueued)
            {
                return long.MinValue;
            }
            long due = _ackPending ? _ackDue : long.MaxValue;
            for (uint sequence = _acked + 1; sequence - _acked <= _sent - _acked; sequence++)
            {
                int slot = (int)(sequence % Window);
                due = Math.Min(due, _lastSent[slot] + _resendAfter[slot]);
            }
            return due;
        }
    }

    // False while 64 datagrams are unacknowledged. The body is the record's bytes after its kind and length.
    public bool Enqueue(RecordKind kind, ReadOnlySpan<byte> body)
    {
        if (body.Length > MediaLimits.MaxRecordBytes)
        {
            throw new ArgumentException($"a record body is at most {MediaLimits.MaxRecordBytes} bytes", nameof(body));
        }
        if (_enqueued - _acked >= Window)
        {
            return false;
        }
        _enqueued++;
        int slot = (int)(_enqueued % Window);
        body.CopyTo(_sendBodies.AsSpan(slot * MediaLimits.MaxRecordBytes));
        _sendLengths[slot] = body.Length;
        _sendKinds[slot] = kind;
        return true;
    }

    public void OnRoundTrip(long ticks)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(ticks);
        _roundTrip = _hasRoundTrip ? (7 * _roundTrip + ticks) / 8 : ticks;
        _hasRoundTrip = true;
    }

    // A datagram whose records do not parse is rejected whole: nothing in it is acknowledged or applied.
    public ControlStatus OnControl(in MediaMessage control, long now)
    {
        var reader = new RecordReader(control.Records);
        while (true)
        {
            if (reader.Next(out _, out bool done) != MediaRejection.None)
            {
                return ControlStatus.Rejected;
            }
            if (done)
            {
                break;
            }
        }
        if (control.Records.Length > ReceiveSlotBytes || (control.Sequence == 0 && !control.Records.IsEmpty))
        {
            return ControlStatus.Rejected;
        }

        // An ack of something not yet sent, or of something already acknowledged, changes nothing.
        if (control.Ack - _acked <= _sent - _acked)
        {
            _acked = control.Ack;
        }
        if (control.Sequence == 0)
        {
            return ControlStatus.Ok;
        }

        if (_inOrder - control.Sequence < int.MaxValue)
        {
            // Already received: the peer may have missed the ack.
            ScheduleAck(now);
            return ControlStatus.Ok;
        }
        uint ahead = control.Sequence - _taken - 1;
        if (ahead > Window)
        {
            return ControlStatus.Ok;
        }
        int slot = (int)(control.Sequence % ReceiveSlots);
        if (!_filled[slot])
        {
            control.Records.CopyTo(_received.AsSpan(slot * ReceiveSlotBytes));
            _receivedLengths[slot] = control.Records.Length;
            _filled[slot] = true;
            while (_inOrder - _taken < ReceiveSlots && _filled[(int)((_inOrder + 1) % ReceiveSlots)])
            {
                _inOrder++;
            }
        }
        ScheduleAck(now);
        return ControlStatus.Ok;
    }

    // The next record in stream order, as on the wire: kind, length and body.
    public bool TryTakeRecord(Span<byte> record, out RecordKind kind, out int length)
    {
        while (_taken != _inOrder)
        {
            int slot = (int)((_taken + 1) % ReceiveSlots);
            ReadOnlySpan<byte> rest = _received.AsSpan(
                slot * ReceiveSlotBytes + _takeOffset,
                _receivedLengths[slot] - _takeOffset
            );
            if (rest.IsEmpty)
            {
                Release(slot);
                continue;
            }
            length = RecordHeaderBytes + BinaryPrimitives.ReadUInt16BigEndian(rest[1..]);
            kind = (RecordKind)rest[0];
            rest[..length].CopyTo(record);
            _takeOffset += length;
            if (_takeOffset == _receivedLengths[slot])
            {
                Release(slot);
            }
            return true;
        }
        kind = default;
        length = 0;
        return false;
    }

    // Data first, the oldest datagram that was never sent or whose resend is due; then a lone ack when one is due.
    // Every datagram carries the current ack.
    public bool TryWrite(long now, Span<byte> plaintext, out int length)
    {
        for (uint sequence = _acked + 1; sequence - _acked <= _enqueued - _acked; sequence++)
        {
            int slot = (int)(sequence % Window);
            bool first = sequence - _acked > _sent - _acked;
            if (!first && now - _lastSent[slot] < _resendAfter[slot])
            {
                continue;
            }
            if (first)
            {
                _sent = sequence;
                _firstSent[slot] = now;
                _resendAfter[slot] = Math.Min(Math.Max(2 * _roundTrip, _minimumResend), _maximumResend);
            }
            else
            {
                _resendAfter[slot] = Math.Min(2 * _resendAfter[slot], _maximumResend);
            }
            _lastSent[slot] = now;

            int body = _sendLengths[slot];
            length = MediaWriter.WriteControlHead(plaintext, sequence, _inOrder);
            plaintext[length] = (byte)_sendKinds[slot];
            BinaryPrimitives.WriteUInt16BigEndian(plaintext[(length + 1)..], (ushort)body);
            _sendBodies.AsSpan(slot * MediaLimits.MaxRecordBytes, body).CopyTo(plaintext[(length + RecordHeaderBytes)..]);
            length += RecordHeaderBytes + body;
            _ackPending = false;
            return true;
        }
        if (_ackPending && now >= _ackDue)
        {
            _ackPending = false;
            length = MediaWriter.WriteControlHead(plaintext, 0, _inOrder);
            return true;
        }
        length = 0;
        return false;
    }

    // True once the oldest unacknowledged datagram was first sent 10 s ago.
    public bool TimedOut(long now) => _sent != _acked && now - _firstSent[(int)((_acked + 1) % Window)] >= _timeout;

    private void ScheduleAck(long now)
    {
        if (!_ackPending)
        {
            _ackPending = true;
            _ackDue = now + _ackDelay;
        }
    }

    private void Release(int slot)
    {
        _filled[slot] = false;
        _takeOffset = 0;
        _taken++;
    }
}
