using System.Buffers.Binary;

namespace Doment.Protocol.Media;

public enum FramerStatus
{
    Ok,
    Malformed,
}

// Cuts a TCP byte stream into records, each prefixed with a u16 length (spec section 8). A prefix of 0 or above
// 1,200 latches Malformed: the connection closes (spec section 12), so nothing later is consumed.
public sealed class LengthPrefixFramer
{
    private const int PrefixBytes = 2;

    private readonly byte[] _buffer;
    private int _length;
    private int _checked;
    private bool _malformed;

    public LengthPrefixFramer(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, PrefixBytes + MediaLimits.MaxDatagram);
        _buffer = new byte[capacity];
    }

    public static int WritePrefix(Span<byte> d, int length)
    {
        if (length is < 1 or > MediaLimits.MaxDatagram)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "a record is 1 to 1,200 bytes");
        }
        if (d.Length < PrefixBytes)
        {
            throw new ArgumentException("the destination holds fewer than 2 bytes", nameof(d));
        }
        BinaryPrimitives.WriteUInt16BigEndian(d, (ushort)length);
        return PrefixBytes;
    }

    // Copies what fits into the buffer; a full buffer consumes nothing until TryTake makes room.
    public FramerStatus Push(ReadOnlySpan<byte> bytes, out int consumed)
    {
        consumed = 0;
        if (_malformed)
        {
            return FramerStatus.Malformed;
        }
        consumed = Math.Min(bytes.Length, _buffer.Length - _length);
        bytes[..consumed].CopyTo(_buffer.AsSpan(_length));
        _length += consumed;
        while (_length - _checked >= PrefixBytes)
        {
            int record = BinaryPrimitives.ReadUInt16BigEndian(_buffer.AsSpan(_checked));
            if (record is 0 or > MediaLimits.MaxDatagram)
            {
                _malformed = true;
                return FramerStatus.Malformed;
            }
            if (_length - _checked < PrefixBytes + record)
            {
                break;
            }
            _checked += PrefixBytes + record;
        }
        return FramerStatus.Ok;
    }

    public bool TryTake(Span<byte> record, out int length)
    {
        length = 0;
        if (_malformed || _length < PrefixBytes)
        {
            return false;
        }
        int next = BinaryPrimitives.ReadUInt16BigEndian(_buffer);
        if (_length < PrefixBytes + next)
        {
            return false;
        }
        if (record.Length < next)
        {
            throw new ArgumentException($"the record is {next} bytes", nameof(record));
        }
        _buffer.AsSpan(PrefixBytes, next).CopyTo(record);
        length = next;
        int taken = PrefixBytes + next;
        _buffer.AsSpan(taken, _length - taken).CopyTo(_buffer);
        _length -= taken;
        _checked -= taken;
        return true;
    }
}
