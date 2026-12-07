using System.Net;
using Doment.Core.Transport;
using Doment.Protocol.Media;

namespace Doment.Simulation.Tests;

public sealed class SimulatedStreamNetworkTests
{
    private const int Record = MediaLimits.MaxDatagram;
    private const int Whole = Record + StreamTransport.PrefixBytes;
    private static readonly IPEndPoint A = new(IPAddress.Parse("10.0.0.2"), 40000);
    private static readonly IPEndPoint B = new(IPAddress.Parse("10.0.0.1"), 9300);

    private readonly ManualClock _clock = new();

    [Fact]
    public void PipesInOrderAtRate()
    {
        var streams = new SimulatedStreamNetwork(_clock);
        using IStreamListener listener = streams.Listen(B);
        streams.Pipe(A, B, 10_000, 65_536);
        streams.Schedule(A, B, _clock.Frequency, 30_000);
        using IStreamConnection client = streams.Connect(A, B)!;
        Assert.True(listener.TryAccept(out IStreamConnection? accepted));
        using IStreamConnection host = accepted!;
        client.SetBufferBytes(2 * 1024 * 1024);
        var record = new byte[Record];
        var received = new byte[Record];

        for (int i = 1; i <= 1000; i++)
        {
            Stamp(record, i);
            Assert.Equal(StreamSend.Queued, client.Send(record, reserved: false));
            Assert.Equal(Math.Max(0, (i * Whole) - 65_536), client.QueuedBytes);
        }

        // 10,000 kbit/s is 1.25 bytes per microsecond, the clock's tick.
        for (int i = 1; i <= 1000; i++)
        {
            long due = Ceiling(i * Whole * 4L, 5);
            MoveTo(due - 1);
            Assert.Equal(StreamReceive.None, host.TryReceive(received, out _));
            MoveTo(due);
            Assert.Equal(StreamReceive.Record, host.TryReceive(received, out int length));
            Assert.Equal(Record, length);
            Assert.Equal(i, Stamped(received));
        }

        Assert.Equal(0, client.QueuedBytes);
        Assert.Equal(StreamReceive.None, host.TryReceive(received, out _));

        // Sent 10 ms before the rate triples: 12,500 bytes go at the first rate and the rest at 3.75 bytes per tick.
        long start = _clock.Frequency - (_clock.Frequency / 100);
        MoveTo(start);
        for (int i = 1; i <= 100; i++)
        {
            Stamp(record, i);
            Assert.Equal(StreamSend.Queued, client.Send(record, reserved: false));
        }

        for (int i = 1; i <= 100; i++)
        {
            long bytes = i * Whole;
            long due = bytes <= 12_500 ? start + Ceiling(bytes * 4, 5) : _clock.Frequency + Ceiling((bytes - 12_500) * 4, 15);
            MoveTo(due - 1);
            Assert.Equal(StreamReceive.None, host.TryReceive(received, out _));
            MoveTo(due);
            Assert.Equal(StreamReceive.Record, host.TryReceive(received, out _));
            Assert.Equal(i, Stamped(received));
        }

        Assert.Equal(TrafficClassStatus.Marked, listener.SetTrafficClass(34));
        streams.Marking = TrafficClassStatus.Failed;
        Assert.Equal(TrafficClassStatus.Failed, listener.SetTrafficClass(34));
        Assert.Equal(TrafficClassStatus.Failed, client.SetTrafficClass(34));
        Assert.Equal(TrafficClassStatus.Failed, host.SetTrafficClass(34));
    }

    [Fact]
    public void FullKeepsTheReservedRoom()
    {
        var streams = new SimulatedStreamNetwork(_clock);
        using IStreamListener listener = streams.Listen(B);
        streams.Pipe(A, B, 10_000, 4_096);
        using IStreamConnection client = streams.Connect(A, B)!;
        Assert.True(listener.TryAccept(out IStreamConnection? accepted));
        using IStreamConnection host = accepted!;
        var record = new byte[Record];
        int sent = 0;

        // The clock stands still, so nothing leaves: the kernel holds 4,096 bytes and the rest is queued.
        Assert.Equal(17, Fill(reserved: false));
        Assert.Equal((17 * Whole) - 4_096, client.QueuedBytes);
        Assert.True(client.QueuedBytes + Whole > StreamTransport.InitialBufferBytes - StreamTransport.ReservedBytes);

        Assert.Equal(13, Fill(reserved: true));
        Assert.Equal((30 * Whole) - 4_096, client.QueuedBytes);
        Assert.True(client.QueuedBytes + Whole > StreamTransport.InitialBufferBytes);

        Assert.Throws<ArgumentOutOfRangeException>(() => client.SetBufferBytes(StreamTransport.MinimumBufferBytes - 1));
        client.SetBufferBytes(65_536);
        Assert.Equal(StreamSend.Queued, Send(reserved: false));

        client.SetBufferBytes(StreamTransport.MinimumBufferBytes);
        Assert.Equal(StreamSend.Full, Send(reserved: true));
        MoveTo(_clock.Frequency);
        Assert.Equal(0, client.QueuedBytes);
        Assert.Equal(StreamSend.Queued, Send(reserved: false));
        MoveTo(2 * _clock.Frequency);

        var received = new byte[Record];
        for (int i = 1; i <= sent; i++)
        {
            Assert.Equal(StreamReceive.Record, host.TryReceive(received, out int length));
            Assert.Equal(Record, length);
            Assert.Equal(i, Stamped(received));
        }

        Assert.Equal(StreamReceive.None, host.TryReceive(received, out _));
        Assert.Throws<ArgumentException>(() => client.Send([], reserved: true));
        Assert.Throws<ArgumentException>(() => client.Send(new byte[Record + 1], reserved: true));

        StreamSend Send(bool reserved)
        {
            Stamp(record, sent + 1);
            StreamSend status = client.Send(record, reserved);
            if (status == StreamSend.Queued)
            {
                sent++;
            }

            return status;
        }

        int Fill(bool reserved)
        {
            int count = 0;
            while (Send(reserved) == StreamSend.Queued)
            {
                count++;
            }

            int queued = client.QueuedBytes;
            Assert.Equal(StreamSend.Full, Send(reserved));
            Assert.Equal(queued, client.QueuedBytes);
            return count;
        }
    }

    [Fact]
    public void ClosingDeliversWhatTheKernelHeld()
    {
        var streams = new SimulatedStreamNetwork(_clock);
        using IStreamListener listener = streams.Listen(B);
        streams.Pipe(A, B, 10_000, 4_096);
        IStreamConnection client = streams.Connect(A, B)!;
        Assert.True(listener.TryAccept(out IStreamConnection? accepted));
        using IStreamConnection host = accepted!;
        var record = new byte[Record];
        var received = new byte[Record];
        for (int i = 1; i <= 10; i++)
        {
            Stamp(record, i);
            Assert.Equal(StreamSend.Queued, client.Send(record, reserved: false));
        }

        Stamp(record, 1);
        Assert.Equal(StreamSend.Queued, host.Send(record, reserved: false));
        Stamp(record, 2);
        Assert.Equal(StreamSend.Queued, host.Send(record, reserved: false));

        client.Dispose();
        client.Dispose();

        Assert.Equal(StreamSend.Closed, client.Send(record, reserved: true));
        Assert.Equal(StreamReceive.Closed, client.TryReceive(received, out _));
        Assert.Equal(0, client.QueuedBytes);
        Assert.Equal(StreamSend.Closed, host.Send(record, reserved: true));

        // Three records lay whole in the 4,096 bytes the kernel held; the end of the stream follows those bytes.
        Assert.Equal(StreamReceive.None, host.TryReceive(received, out _));
        for (int i = 1; i <= 3; i++)
        {
            MoveTo(Ceiling(i * Whole * 4L, 5));
            Assert.Equal(StreamReceive.Record, host.TryReceive(received, out _));
            Assert.Equal(i, Stamped(received));
        }

        MoveTo(Ceiling(4_096 * 4L, 5) - 1);
        Assert.Equal(StreamReceive.None, host.TryReceive(received, out _));
        MoveTo(Ceiling(4_096 * 4L, 5));
        Assert.Equal(StreamReceive.Closed, host.TryReceive(received, out _));
    }

    [Fact]
    public void AnUnlimitedPipeDeliversEverythingSentBeforeTheClose()
    {
        var streams = new SimulatedStreamNetwork(_clock);
        using IStreamListener listener = streams.Listen(B);
        using IStreamConnection client = streams.Connect(A, B)!;
        var record = new byte[Record];
        var received = new byte[Record];
        for (int i = 1; i <= 200; i++)
        {
            Stamp(record, i);
            Assert.Equal(StreamSend.Queued, client.Send(record.AsSpan(0, 2 + (i % 7)), reserved: false));
            Assert.Equal(0, client.QueuedBytes);
        }

        Assert.True(listener.TryAccept(out IStreamConnection? accepted));
        using IStreamConnection host = accepted!;
        for (int i = 1; i <= 200; i++)
        {
            Assert.Equal(StreamReceive.Record, host.TryReceive(received, out int sent));
            Assert.Equal(2 + (i % 7), sent);
            Assert.Equal(i, received[0] | (received[1] << 8));
        }

        Assert.Equal(StreamReceive.None, host.TryReceive(received, out _));
        Assert.Equal(StreamSend.Queued, host.Send([9], reserved: true));
        host.Dispose();

        Assert.Equal(StreamReceive.Record, client.TryReceive(received, out int length));
        Assert.Equal(new byte[] { 9 }, received[..length]);
        Assert.Equal(StreamReceive.Closed, client.TryReceive(received, out _));
        Assert.Equal(StreamSend.Closed, client.Send(record, reserved: false));
        Assert.Equal(0, _clock.Now);
    }

    [Fact]
    public void ConnectWithoutAListenerIsRefused()
    {
        var streams = new SimulatedStreamNetwork(_clock);
        Assert.Null(streams.Connect(A, B));

        IStreamListener listener = streams.Listen(B);
        Assert.Throws<InvalidOperationException>(() => streams.Listen(B));
        Assert.Equal(B.Serialize(), listener.LocalAddress);
        Assert.False(listener.TryAccept(out IStreamConnection? none));
        Assert.Null(none);

        using IStreamConnection first = streams.Connect(A, B)!;
        using IStreamConnection second = streams.Connect(new IPEndPoint(A.Address, 40001), B)!;
        Assert.Equal(B.Serialize(), first.Peer);
        Assert.True(listener.TryAccept(out IStreamConnection? accepted));
        using IStreamConnection host = accepted!;
        Assert.Equal(A.Serialize(), host.Peer);

        listener.Dispose();

        var received = new byte[Record];
        Assert.Null(streams.Connect(A, B));
        Assert.False(listener.TryAccept(out _));
        Assert.Equal(StreamReceive.Closed, second.TryReceive(received, out _));
        Assert.Equal(StreamSend.Queued, first.Send([1], reserved: false));
        Assert.Equal(StreamReceive.Record, host.TryReceive(received, out _));
        using IStreamListener again = streams.Listen(B);
    }

    private static long Ceiling(long numerator, long denominator) => (numerator + denominator - 1) / denominator;

    private static void Stamp(byte[] record, int number)
    {
        record[0] = (byte)number;
        record[1] = (byte)(number >> 8);
        record[^1] = (byte)number;
    }

    private static int Stamped(byte[] record)
    {
        Assert.Equal(record[0], record[^1]);
        return record[0] | (record[1] << 8);
    }

    private void MoveTo(long ticks) => Assert.True(_clock.WaitUntil(ticks, CancellationToken.None));
}
