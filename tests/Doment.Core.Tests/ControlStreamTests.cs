using Doment.Core.Transport;
using Doment.Protocol.Media;

namespace Doment.Core.Tests;

public sealed class ControlStreamTests
{
    private const long Frequency = 1_000_000_000;
    private const long Ms = Frequency / 1000;

    [Fact]
    public void DeliversInOrderOnce()
    {
        const int Records = 200;
        var a = new ControlStream(Frequency);
        var b = new ControlStream(Frequency);
        var atA = new List<uint>();
        var atB = new List<uint>();
        int queuedA = 0;
        int queuedB = 0;
        int sentA = 0;
        int sentB = 0;

        long now = 0;
        for (
            ;
            now <= 60_000 * Ms && !(atA.Count == Records && atB.Count == Records && a.AllAcknowledged && b.AllAcknowledged);
            now += Ms
        )
        {
            while (queuedA < Records && a.Enqueue(RecordKind.StreamRequest, Body((uint)queuedA)))
            {
                queuedA++;
            }
            while (queuedB < Records && b.Enqueue(RecordKind.StreamAccept, Body((uint)queuedB)))
            {
                queuedB++;
            }
            // Every third datagram is dropped one way and every fifth the other; the rest arrive in reverse order
            // within groups of 4.
            Exchange(a, b, now, 3, ref sentA);
            Exchange(b, a, now, 5, ref sentB);
            Take(a, RecordKind.StreamAccept, atA);
            Take(b, RecordKind.StreamRequest, atB);
            Assert.False(a.TimedOut(now));
            Assert.False(b.TimedOut(now));
        }

        Assert.Equal(Enumerable.Range(0, Records).Select(i => (uint)i), atA);
        Assert.Equal(Enumerable.Range(0, Records).Select(i => (uint)i), atB);
        Assert.True(a.AllAcknowledged);
        Assert.True(b.AllAcknowledged);
        Assert.True(sentA > Records);
    }

    [Fact]
    public void WindowAndAcks()
    {
        var a = new ControlStream(Frequency);
        var b = new ControlStream(Frequency);
        Assert.True(a.AllAcknowledged);
        Assert.Equal(long.MaxValue, a.NextDue);
        for (uint i = 0; i < 64; i++)
        {
            Assert.True(a.Enqueue(RecordKind.StreamRequest, Body(i)));
        }
        Assert.False(a.Enqueue(RecordKind.StreamRequest, Body(64)));
        Assert.Equal(long.MinValue, a.NextDue);

        var datagrams = new List<byte[]>();
        while (Write(a, 0) is { } datagram)
        {
            datagrams.Add(datagram);
        }
        Assert.Equal(64, datagrams.Count);
        for (int i = 0; i < 64; i++)
        {
            Assert.Equal(((uint)i + 1, 0u), Head(datagrams[i]));
        }
        Assert.False(a.Enqueue(RecordKind.StreamRequest, Body(64)));
        Assert.Equal(50 * Ms, a.NextDue);

        // The receiver acks within 20 ms, with a datagram of sequence 0 when it has no record to send.
        Deliver(b, datagrams[0], 0);
        Assert.Null(Write(b, 0));
        Assert.InRange(b.NextDue, 1, 20 * Ms);
        byte[] ack = Assert.IsType<byte[]>(Write(b, b.NextDue));
        Assert.Equal((0u, 1u), Head(ack));
        Assert.Equal(12, ack.Length);
        Assert.Equal(long.MaxValue, b.NextDue);
        Assert.Null(Write(b, 1000 * Ms));

        // An ack-only datagram opens the window and is itself never acknowledged.
        Deliver(a, ack, 20 * Ms);
        Assert.False(a.AllAcknowledged);
        Assert.True(a.Enqueue(RecordKind.StreamRequest, Body(64)));
        Assert.False(a.Enqueue(RecordKind.StreamRequest, Body(65)));
        Assert.Equal((65u, 0u), Head(Assert.IsType<byte[]>(Write(a, 20 * Ms))));
        Assert.Null(Write(a, 49 * Ms));

        // A pending ack rides on the next data datagram instead of going alone.
        Deliver(b, datagrams[1], 30 * Ms);
        Assert.True(b.Enqueue(RecordKind.Bye, []));
        Assert.Equal((1u, 2u), Head(Assert.IsType<byte[]>(Write(b, 30 * Ms))));
        Assert.Null(Write(b, 60 * Ms));

        // With 1 the next expected, 66 is 65 ahead and dropped; 65 is 64 ahead and buffered.
        var c = new ControlStream(Frequency);
        var taken = new List<uint>();
        Deliver(c, Datagram(66, 0, 66), 0);
        Deliver(c, Datagram(65, 0, 65), 0);
        Take(c, RecordKind.StreamRequest, taken);
        Assert.Empty(taken);
        for (uint sequence = 64; sequence >= 1; sequence--)
        {
            Deliver(c, Datagram(sequence, 0, sequence), 0);
        }
        Take(c, RecordKind.StreamRequest, taken);
        Assert.Equal(Enumerable.Range(1, 65).Select(i => (uint)i), taken);
        Assert.Equal((0u, 65u), Head(Assert.IsType<byte[]>(Write(c, c.NextDue))));
        // A datagram already delivered is acknowledged again and not delivered twice.
        Deliver(c, Datagram(65, 0, 65), 100 * Ms);
        Deliver(c, Datagram(66, 0, 66), 100 * Ms);
        Take(c, RecordKind.StreamRequest, taken);
        Assert.Equal(66, taken.Count);
        Assert.Equal(66u, taken[^1]);
        Assert.Equal((0u, 66u), Head(Assert.IsType<byte[]>(Write(c, 120 * Ms))));

        // A datagram whose records do not parse is rejected and not acknowledged.
        var d = new ControlStream(Frequency);
        byte[] bad = Datagram(1, 0, 1);
        Assert.Equal(MediaRejection.None, MediaParser.Parse(bad, out MediaMessage parsed));
        var broken = new MediaMessage
        {
            Type = MediaType.Control,
            Sequence = parsed.Sequence,
            Ack = parsed.Ack,
            Records = parsed.Records[..^1],
        };
        Assert.Equal(ControlStatus.Rejected, d.OnControl(broken, 0));
        Assert.Equal(long.MaxValue, d.NextDue);
        Assert.False(d.TryTakeRecord(new byte[64], out _, out _));
    }

    [Fact]
    public void Retransmits()
    {
        var stream = new ControlStream(Frequency);
        Assert.False(stream.TimedOut(100_000 * Ms));
        stream.OnRoundTrip(10 * Ms);
        Assert.True(stream.Enqueue(RecordKind.Bye, []));

        var sends = new List<long>();
        for (long t = 0; t <= 6000 * Ms; t += Ms)
        {
            Assert.True(t == 0 || stream.NextDue >= t);
            while (Write(stream, t) is { } datagram)
            {
                Assert.Equal((1u, 0u), Head(datagram));
                sends.Add(t / Ms);
            }
        }

        // 50, 100, 200, 400 and 800 ms, then the 1 s cap.
        Assert.Equal(new long[] { 0, 50, 150, 350, 750, 1550, 2550, 3550, 4550, 5550 }, sends);
        Assert.False(stream.TimedOut(10_000 * Ms - 1));
        Assert.True(stream.TimedOut(10_000 * Ms));
        Assert.False(stream.AllAcknowledged);

        // Twice the smoothed round trip once that is above 50 ms.
        var slow = new ControlStream(Frequency);
        slow.OnRoundTrip(100 * Ms);
        Assert.True(slow.Enqueue(RecordKind.Bye, []));
        Assert.NotNull(Write(slow, 0));
        Assert.Equal(200 * Ms, slow.NextDue);
        Assert.Null(Write(slow, 200 * Ms - 1));
        Assert.NotNull(Write(slow, 200 * Ms));

        // Acknowledged, it is not resent and does not time out.
        Deliver(slow, Datagram(0, 1, 0), 250 * Ms);
        Assert.True(slow.AllAcknowledged);
        Assert.Equal(long.MaxValue, slow.NextDue);
        Assert.Null(Write(slow, 5000 * Ms));
        Assert.False(slow.TimedOut(60_000 * Ms));
    }

    private static void Exchange(ControlStream from, ControlStream to, long now, int dropEvery, ref int sent)
    {
        var group = new List<byte[]>();
        while (Write(from, now) is { } datagram)
        {
            if (++sent % dropEvery != 0)
            {
                group.Add(datagram);
            }
            if (group.Count == 4)
            {
                Flush(to, group, now);
            }
        }
        Flush(to, group, now);
    }

    private static void Flush(ControlStream to, List<byte[]> group, long now)
    {
        for (int i = group.Count - 1; i >= 0; i--)
        {
            Deliver(to, group[i], now);
        }
        group.Clear();
    }

    private static void Deliver(ControlStream to, byte[] datagram, long now)
    {
        Assert.Equal(MediaRejection.None, MediaParser.Parse(datagram, out MediaMessage control));
        Assert.Equal(ControlStatus.Ok, to.OnControl(control, now));
    }

    private static void Take(ControlStream stream, RecordKind expected, List<uint> frames)
    {
        var record = new byte[MediaLimits.MaxPlaintext];
        while (stream.TryTakeRecord(record, out RecordKind kind, out int length))
        {
            Assert.Equal(expected, kind);
            var reader = new RecordReader(record.AsSpan(0, length));
            Assert.Equal(MediaRejection.None, reader.Next(out ControlRecord parsed, out bool done));
            Assert.False(done);
            Assert.Equal(expected, parsed.Kind);
            frames.Add(parsed.Parameters.Frames);
        }
    }

    private static byte[]? Write(ControlStream stream, long now)
    {
        var plaintext = new byte[MediaLimits.MaxPlaintext];
        return stream.TryWrite(now, plaintext, out int length) ? plaintext[..length] : null;
    }

    private static (uint Sequence, uint Ack) Head(byte[] datagram)
    {
        Assert.Equal(MediaRejection.None, MediaParser.Parse(datagram, out MediaMessage control));
        Assert.Equal(MediaType.Control, control.Type);
        return (control.Sequence, control.Ack);
    }

    // A StreamRequest body whose frame count identifies the record.
    private static byte[] Body(uint frames) => Datagram(1, 0, frames)[15..];

    private static byte[] Datagram(uint sequence, uint ack, uint frames)
    {
        var datagram = new byte[64];
        int length = MediaWriter.WriteControlHead(datagram, sequence, ack);
        if (sequence != 0)
        {
            length += MediaWriter.WriteRecord(
                datagram.AsSpan(length),
                RecordKind.StreamRequest,
                new StreamParameters(frames, 120, 1920, 1080)
            );
        }
        return datagram[..length];
    }
}
