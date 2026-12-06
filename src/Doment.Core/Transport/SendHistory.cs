using System.Buffers.Binary;
using Doment.Protocol.Media;

namespace Doment.Core.Transport;

public readonly record struct PacketFate(ulong PacketNumber, long SentAt, int SealedBytes, bool Lost, long ArrivalNs);

// The connection's one record of every sealed packet it sent (spec section 5), matched against Feedback. The loss
// fraction counts packets by their send time, in 20 ms bins summed over the last second.
public sealed class SendHistory
{
    private const int BinsPerSecond = 50;
    private const int BinSlots = 64;
    private const long DeltaNs = 64_000;

    private readonly ulong[] _numbers;
    private readonly long[] _sentAt;
    private readonly int[] _bytes;
    private readonly bool[] _pending;
    private readonly long _binTicks;
    private readonly long[] _binIndex = new long[BinSlots];
    private readonly int[] _binReported = new int[BinSlots];
    private readonly int[] _binLost = new int[BinSlots];

    public SendHistory(int capacity, long frequency)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(frequency, 1000);
        _numbers = new ulong[capacity];
        _sentAt = new long[capacity];
        _bytes = new int[capacity];
        _pending = new bool[capacity];
        _binTicks = frequency / BinsPerSecond;
        Array.Fill(_binIndex, long.MinValue);
    }

    public void Sent(ulong packetNumber, int sealedBytes, long sentAt)
    {
        int slot = Slot(packetNumber);
        _numbers[slot] = packetNumber;
        _sentAt[slot] = sentAt;
        _bytes[slot] = sealedBytes;
        _pending[slot] = true;
    }

    // One fate per packet the Feedback names that the history still holds, in packet-number order. A packet is matched
    // once, so a repeated range is not counted twice.
    public int Apply(in MediaMessage feedback, Span<PacketFate> fates)
    {
        if (fates.Length < feedback.Count)
        {
            throw new ArgumentException($"a Feedback of {feedback.Count} packets needs as many fates", nameof(fates));
        }
        int filled = 0;
        int delta = 0;
        long arrival = feedback.BaseArrivalNs;
        for (int i = 0; i < feedback.Count; i++)
        {
            bool received = (feedback.Received[i >> 3] & (1 << (i & 7))) != 0;
            if (received)
            {
                arrival += BinaryPrimitives.ReadInt16BigEndian(feedback.Deltas[(2 * delta)..]) * DeltaNs;
                delta++;
            }
            ulong number = feedback.FirstPacket + (ulong)i;
            int slot = Slot(number);
            if (!_pending[slot] || _numbers[slot] != number)
            {
                continue;
            }
            _pending[slot] = false;
            fates[filled++] = new PacketFate(number, _sentAt[slot], _bytes[slot], !received, received ? arrival : 0);
            Count(_sentAt[slot], !received);
        }
        return filled;
    }

    // The fraction of the reported packets sent in the last second that were reported lost; until a second of them
    // exists that is every packet reported so far.
    public double LossFraction(long now)
    {
        long current = now / _binTicks;
        long reported = 0;
        long lost = 0;
        for (int i = 0; i < BinSlots; i++)
        {
            if (_binIndex[i] > current - BinsPerSecond && _binIndex[i] <= current)
            {
                reported += _binReported[i];
                lost += _binLost[i];
            }
        }
        return reported == 0 ? 0 : (double)lost / reported;
    }

    private int Slot(ulong packetNumber) => (int)(packetNumber % (ulong)_numbers.Length);

    private void Count(long sentAt, bool lost)
    {
        long index = sentAt / _binTicks;
        int slot = (int)(index & (BinSlots - 1));
        if (_binIndex[slot] != index)
        {
            _binIndex[slot] = index;
            _binReported[slot] = 0;
            _binLost[slot] = 0;
        }
        _binReported[slot]++;
        if (lost)
        {
            _binLost[slot]++;
        }
    }
}
