using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Doment.Core.Tests;
using Doment.Core.Transport;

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
}
