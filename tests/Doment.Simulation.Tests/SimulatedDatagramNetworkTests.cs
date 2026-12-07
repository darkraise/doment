using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Doment.Core;
using Doment.Core.Tests;
using Doment.Core.Transport;
using Doment.Protocol.Media;

namespace Doment.Simulation.Tests;

public abstract class SimulatedTrafficClassContract(TrafficClassStatus marking) : TrafficClassContract
{
    private readonly SimulatedDatagramNetwork _network = new() { Marking = marking };

    protected override TrafficClassStatus Expected => marking;

    protected override IDatagramSocket CreateSocket() => _network.Open(new IPEndPoint(IPAddress.Parse("10.0.0.2"), 40000));

    protected override IDatagramSocket CreatePeer() => _network.Open(new IPEndPoint(IPAddress.Parse("10.0.0.1"), 9300));
}

public sealed class SimulatedMarkedContract() : SimulatedTrafficClassContract(TrafficClassStatus.Marked);

public sealed class SimulatedUnsupportedContract() : SimulatedTrafficClassContract(TrafficClassStatus.Unsupported);

public sealed class SimulatedFailedContract() : SimulatedTrafficClassContract(TrafficClassStatus.Failed);

public sealed class SimulatedDatagramNetworkTests
{
    private static readonly IPEndPoint A = new(IPAddress.Parse("10.0.0.2"), 40000);
    private static readonly IPEndPoint B = new(IPAddress.Parse("10.0.0.1"), 9300);
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(50);

    [Fact]
    public void DeliversAndDrops()
    {
        var network = new SimulatedDatagramNetwork();
        using var a = network.Open(A);
        using var b = network.Open(B);
        network.Drop(A, B, (_, ordinal) => ordinal is 0 or 1);
        var buffer = new byte[1500];
        var from = new SocketAddress(AddressFamily.InterNetwork);

        for (byte i = 0; i < 5; i++)
        {
            a.Send([i, 0xAA], b.LocalAddress);
            b.Send([i, 0xBB], a.LocalAddress);
        }

        for (byte i = 2; i < 5; i++)
        {
            Assert.True(b.TryReceive(buffer, from, Short, out int length));
            Assert.Equal(new byte[] { i, 0xAA }, buffer[..length]);
            Assert.Equal(A.Serialize(), from);
        }

        for (byte i = 0; i < 5; i++)
        {
            Assert.True(a.TryReceive(buffer, from, Short, out int length));
            Assert.Equal(new byte[] { i, 0xBB }, buffer[..length]);
            Assert.Equal(B.Serialize(), from);
        }

        var watch = Stopwatch.StartNew();
        Assert.False(b.TryReceive(buffer, from, Short, out _));
        Assert.True(watch.ElapsedMilliseconds >= 45, $"timed out after {watch.ElapsedMilliseconds} ms");
        Assert.False(a.TryReceive(buffer, from, TimeSpan.Zero, out _));
    }

    [Fact]
    public void MarkingDefaultsToMarkedAndFollowsTheNetwork()
    {
        var network = new SimulatedDatagramNetwork();
        using var a = network.Open(A);
        Assert.Equal(TrafficClassStatus.Marked, network.Marking);
        Assert.Equal(TrafficClassStatus.Marked, a.SetTrafficClass(34));

        network.Marking = TrafficClassStatus.Failed;

        Assert.Equal(TrafficClassStatus.Failed, a.SetTrafficClass(34));
    }

    [Fact]
    public void DatagramToAClosedAddressIsDroppedSilently()
    {
        var network = new SimulatedDatagramNetwork();
        using var a = network.Open(A);
        var b = network.Open(B);
        SocketAddress to = b.LocalAddress;
        b.Dispose();

        a.Send([1, 2, 3], to);

        using var reopened = network.Open(B);
        Assert.False(reopened.TryReceive(new byte[16], new SocketAddress(AddressFamily.InterNetwork), Short, out _));
        Assert.False(b.TryReceive(new byte[16], new SocketAddress(AddressFamily.InterNetwork), Short, out _));
    }

    [Fact]
    public void ManyDatagramsAreAllDelivered()
    {
        var network = new SimulatedDatagramNetwork();
        using var a = network.Open(A);
        using var b = network.Open(B);
        var datagram = new byte[1200];

        for (int i = 0; i < 10_000; i++)
        {
            datagram[0] = (byte)i;
            a.Send(datagram, b.LocalAddress);
        }

        var buffer = new byte[1500];
        var from = new SocketAddress(AddressFamily.InterNetwork);
        for (int i = 0; i < 10_000; i++)
        {
            Assert.True(b.TryReceive(buffer, from, Short, out int length));
            Assert.Equal(1200, length);
            Assert.Equal((byte)i, buffer[0]);
        }
    }

    [Fact]
    public void LinkDelaysAndDrops()
    {
        var clock = new ManualClock();
        var network = new SimulatedDatagramNetwork(clock);
        using var a = network.Open(A);
        using var b = network.Open(B);
        var profile = new LinkProfile(TimeSpan.FromMilliseconds(10), TimeSpan.Zero, JitterMode.Independent, 0, 0, 0.10, null);
        network.Link(A, B, new LinkModel(profile, 3, clock.Frequency));
        network.Drop(A, B, (_, ordinal) => ordinal == 0);
        var reference = new LinkModel(profile, 3, clock.Frequency);
        var buffer = new byte[1500];
        var from = new SocketAddress(AddressFamily.InterNetwork);
        long tenMs = clock.Frequency / 100;
        int dropped = 0;

        for (int i = 0; i < 1000; i++)
        {
            long sentAt = clock.Now;
            a.Send([(byte)i, (byte)(i >> 8)], b.LocalAddress);
            b.Send([(byte)i], a.LocalAddress);

            Assert.True(a.TryReceive(buffer, from, TimeSpan.Zero, out _));
            Assert.Equal(sentAt, clock.Now);

            // The rule drops the first datagram before the link sees it, so the link's draws start at the second.
            if (i == 0 || !reference.Offer(2, sentAt, out long due))
            {
                dropped++;
                Assert.False(b.TryReceive(buffer, from, TimeSpan.Zero, out _));
                Assert.Equal(sentAt, clock.Now);
                continue;
            }

            Assert.Equal(sentAt + tenMs, due);
            Assert.False(b.TryReceive(buffer, from, TimeSpan.FromMilliseconds(4), out _));
            Assert.Equal(sentAt + (4 * tenMs / 10), clock.Now);
            Assert.True(b.TryReceive(buffer, from, TimeSpan.FromMilliseconds(50), out int length));
            Assert.Equal(due, clock.Now);
            Assert.Equal(new byte[] { (byte)i, (byte)(i >> 8) }, buffer[..length]);
        }

        Assert.InRange(dropped, 70, 130);
    }

    [Fact]
    public void LinkFromAProfileIsSeededByTheNetwork()
    {
        var profile = new LinkProfile(TimeSpan.Zero, TimeSpan.Zero, JitterMode.Independent, 0, 0, 0.5, null);

        Assert.Equal(Delivered(7), Delivered(7));
        Assert.NotEqual(Delivered(7), Delivered(8));

        string Delivered(ulong seed)
        {
            var network = new SimulatedDatagramNetwork(new ManualClock(), seed);
            using var a = network.Open(A);
            using var b = network.Open(B);
            network.Link(A, B, profile);
            var buffer = new byte[16];
            var from = new SocketAddress(AddressFamily.InterNetwork);
            var delivered = new char[64];
            for (int i = 0; i < delivered.Length; i++)
            {
                a.Send([1], b.LocalAddress);
                delivered[i] = b.TryReceive(buffer, from, TimeSpan.Zero, out _) ? '1' : '0';
            }

            return new string(delivered);
        }
    }

    [Fact]
    public void RefusesUdpAndSignals()
    {
        var network = new SimulatedDatagramNetwork();
        var streams = new SimulatedStreamNetwork(SystemClock.Instance, network);
        using var a = network.Open(A);
        using var b = network.Open(B);
        using IStreamListener listener = streams.Listen(B);
        IReadinessWait readiness = network.Readiness(b);
        var buffer = new byte[MediaLimits.MaxDatagram];
        var from = new SocketAddress(AddressFamily.InterNetwork);

        network.RefuseUdp(true);
        a.Send([1], b.LocalAddress);
        b.Send([1], a.LocalAddress);
        Assert.False(b.TryReceive(buffer, from, Short, out _));
        Assert.False(a.TryReceive(buffer, from, TimeSpan.Zero, out _));
        network.RefuseUdp(false);

        var watch = Stopwatch.StartNew();
        Assert.False(readiness.Wait(Short, CancellationToken.None));
        Assert.True(watch.ElapsedMilliseconds >= 45, $"timed out after {watch.ElapsedMilliseconds} ms");

        AssertWakes(readiness, () => a.Send([2], b.LocalAddress));
        Assert.True(readiness.Wait(TimeSpan.Zero, CancellationToken.None));
        Assert.True(b.TryReceive(buffer, from, TimeSpan.Zero, out _));
        Assert.False(readiness.Wait(Short, CancellationToken.None));

        IStreamConnection? client = null;
        AssertWakes(readiness, () => client = streams.Connect(A, B));
        Assert.True(listener.TryAccept(out IStreamConnection? accepted));
        Assert.False(readiness.Wait(Short, CancellationToken.None));

        AssertWakes(readiness, () => Assert.Equal(StreamSend.Queued, client!.Send([3, 4], reserved: false)));
        Assert.Equal(StreamReceive.Record, accepted!.TryReceive(buffer, out int length));
        Assert.Equal(new byte[] { 3, 4 }, buffer[..length]);
        Assert.False(readiness.Wait(Short, CancellationToken.None));

        AssertWakes(readiness, () => client!.Dispose());
        Assert.Equal(StreamReceive.Closed, accepted.TryReceive(buffer, out _));
        accepted.Dispose();
        Assert.False(readiness.Wait(Short, CancellationToken.None));

        using var stop = new CancellationTokenSource();
        bool stopped = true;
        var waiting = new Thread(() => stopped = readiness.Wait(TimeSpan.FromSeconds(30), stop.Token));
        waiting.Start();
        stop.Cancel();
        Assert.True(waiting.Join(TimeSpan.FromSeconds(10)), "the wait did not stop");
        Assert.False(stopped);
    }

    [Fact]
    public void ReadinessWakesTheConnectingSide()
    {
        var network = new SimulatedDatagramNetwork();
        var streams = new SimulatedStreamNetwork(SystemClock.Instance, network);
        using var a = network.Open(A);
        using IStreamListener listener = streams.Listen(B);
        IReadinessWait readiness = network.Readiness(a);
        var buffer = new byte[MediaLimits.MaxDatagram];

        using IStreamConnection client = streams.Connect(A, B)!;
        Assert.True(listener.TryAccept(out IStreamConnection? accepted));
        Assert.Equal(StreamSend.Queued, client.Send([1], reserved: false));
        Assert.False(readiness.Wait(Short, CancellationToken.None));

        AssertWakes(readiness, () => Assert.Equal(StreamSend.Queued, accepted!.Send([5, 6], reserved: false)));
        Assert.True(readiness.Wait(TimeSpan.Zero, CancellationToken.None));
        Assert.Equal(StreamReceive.Record, client.TryReceive(buffer, out int length));
        Assert.Equal(new byte[] { 5, 6 }, buffer[..length]);
        Assert.False(readiness.Wait(Short, CancellationToken.None));

        AssertWakes(readiness, () => accepted!.Dispose());
        Assert.Equal(StreamReceive.Closed, client.TryReceive(buffer, out _));
        client.Dispose();
        Assert.False(readiness.Wait(Short, CancellationToken.None));
    }

    [Fact]
    public void ReadinessWaitsOnTheClockForARecordToTheConnectingSide()
    {
        var clock = new ManualClock();
        var network = new SimulatedDatagramNetwork(clock);
        var streams = new SimulatedStreamNetwork(clock, network);
        using var a = network.Open(A);
        using IStreamListener listener = streams.Listen(B);
        streams.Pipe(B, A, 8, 65_536);
        using IStreamConnection client = streams.Connect(A, B)!;
        Assert.True(listener.TryAccept(out IStreamConnection? accepted));
        using IStreamConnection host = accepted!;
        IReadinessWait readiness = network.Readiness(a);

        // Eight bytes and their prefix at 1,000 bytes per second.
        Assert.Equal(StreamSend.Queued, host.Send(new byte[8], reserved: false));

        Assert.False(readiness.Wait(TimeSpan.FromMilliseconds(3), CancellationToken.None));
        Assert.Equal(3 * clock.Frequency / 1000, clock.Now);
        Assert.Equal(StreamReceive.None, client.TryReceive(new byte[MediaLimits.MaxDatagram], out _));
        Assert.True(readiness.Wait(TimeSpan.FromMilliseconds(50), CancellationToken.None));
        Assert.Equal(clock.Frequency / 100, clock.Now);
        Assert.Equal(StreamReceive.Record, client.TryReceive(new byte[MediaLimits.MaxDatagram], out int length));
        Assert.Equal(8, length);
    }

    [Fact]
    public void ReadinessWaitsOnTheClockForADatagramInFlight()
    {
        var clock = new ManualClock();
        var network = new SimulatedDatagramNetwork(clock);
        using var a = network.Open(A);
        using var b = network.Open(B);
        var profile = new LinkProfile(TimeSpan.FromMilliseconds(10), TimeSpan.Zero, JitterMode.Independent, 0, 0, 0, null);
        network.Link(A, B, new LinkModel(profile, 1, clock.Frequency));
        IReadinessWait readiness = network.Readiness(b);

        a.Send([1], b.LocalAddress);

        Assert.False(readiness.Wait(TimeSpan.FromMilliseconds(3), CancellationToken.None));
        Assert.Equal(3 * clock.Frequency / 1000, clock.Now);
        Assert.True(readiness.Wait(TimeSpan.FromMilliseconds(50), CancellationToken.None));
        Assert.Equal(clock.Frequency / 100, clock.Now);
    }

    [Fact]
    public void ReadinessWaitsOnTheClockForARecordInFlight()
    {
        var clock = new ManualClock();
        var network = new SimulatedDatagramNetwork(clock);
        var streams = new SimulatedStreamNetwork(clock, network);
        using var b = network.Open(B);
        using IStreamListener listener = streams.Listen(B);
        streams.Pipe(A, B, 8, 65_536);
        streams.Schedule(A, B, clock.Frequency / 200, 16);
        using IStreamConnection client = streams.Connect(A, B)!;
        Assert.True(listener.TryAccept(out IStreamConnection? accepted));
        using IStreamConnection host = accepted!;
        IReadinessWait readiness = network.Readiness(b);

        // Eight bytes and their prefix: five bytes in 5 ms at 1,000 bytes per second, the rest at twice that.
        Assert.Equal(StreamSend.Queued, client.Send(new byte[8], reserved: false));

        Assert.False(readiness.Wait(TimeSpan.FromMilliseconds(3), CancellationToken.None));
        Assert.Equal(3 * clock.Frequency / 1000, clock.Now);
        Assert.Equal(StreamReceive.None, host.TryReceive(new byte[MediaLimits.MaxDatagram], out _));
        Assert.True(readiness.Wait(TimeSpan.FromMilliseconds(50), CancellationToken.None));
        Assert.Equal(75 * clock.Frequency / 10_000, clock.Now);
        Assert.Equal(StreamReceive.Record, host.TryReceive(new byte[MediaLimits.MaxDatagram], out int length));
        Assert.Equal(8, length);
    }

    [Fact]
    public void ReadinessTakesOnlyThisNetworksSockets()
    {
        var network = new SimulatedDatagramNetwork();
        using var foreign = new SimulatedDatagramNetwork().Open(A);

        Assert.Throws<ArgumentException>(() => network.Readiness(foreign));
    }

    // The wait is still blocked a moment after it starts, and returns true once the event has happened.
    private static void AssertWakes(IReadinessWait readiness, Action happen)
    {
        bool woke = false;
        var wait = new Thread(() => woke = readiness.Wait(TimeSpan.FromSeconds(30), CancellationToken.None));
        wait.Start();
        Assert.False(wait.Join(Short));
        happen();
        Assert.True(wait.Join(TimeSpan.FromSeconds(10)), "the wait did not return");
        Assert.True(woke);
    }
}
