using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Doment.Core.Transport;

namespace Doment.Core.Tests;

public sealed class UdpTrafficClassContract : TrafficClassContract
{
    protected override TrafficClassStatus Expected =>
        OperatingSystem.IsWindows() ? TrafficClassStatus.Unsupported : TrafficClassStatus.Marked;

    protected override IDatagramSocket CreateSocket() => UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0));

    protected override IDatagramSocket CreatePeer() => UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0));
}

public sealed class UdpDatagramSocketTests
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(5);

    [Fact]
    public void LoopbackRoundTrip()
    {
        using var bound = UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0));
        using var unbound = UdpDatagramSocket.Open(null);
        var payload = new byte[1200];
        new Random(1200).NextBytes(payload);
        var buffer = new byte[1500];
        var from = new SocketAddress(AddressFamily.InterNetwork);

        unbound.Send(payload, bound.LocalAddress);
        Assert.True(bound.TryReceive(buffer, from, Generous, out int length));
        Assert.Equal(payload, buffer[..length]);
        Assert.Equal(Port(unbound.LocalAddress), Port(from));

        payload[0] ^= 0xFF;
        bound.Send(payload, from);
        var back = new SocketAddress(AddressFamily.InterNetwork);
        Assert.True(unbound.TryReceive(buffer, back, Generous, out length));
        Assert.Equal(payload, buffer[..length]);
        Assert.Equal(bound.LocalAddress, back);
        Assert.NotEqual(0, Port(unbound.LocalAddress));
    }

    [Fact]
    public void NothingSentTimesOut()
    {
        using var socket = UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0));
        var watch = Stopwatch.StartNew();

        bool received = socket.TryReceive(
            new byte[1500],
            new SocketAddress(AddressFamily.InterNetwork),
            TimeSpan.FromMilliseconds(100),
            out _
        );

        long elapsed = watch.ElapsedMilliseconds;
        Assert.False(received);
        Assert.InRange(elapsed, 100, 600);
    }

    [Fact]
    public void DisposeFromAnotherThreadEndsTheReceive()
    {
        var socket = UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0));
        var disposer = new Thread(() =>
        {
            Thread.Sleep(50);
            socket.Dispose();
        });
        var watch = Stopwatch.StartNew();
        disposer.Start();

        bool received = socket.TryReceive(new byte[1500], new SocketAddress(AddressFamily.InterNetwork), Generous, out _);

        long elapsed = watch.ElapsedMilliseconds;
        disposer.Join();
        Assert.False(received);
        Assert.True(elapsed < 1000, $"receive returned {elapsed} ms after the start");
        Assert.False(socket.TryReceive(new byte[1500], new SocketAddress(AddressFamily.InterNetwork), Generous, out _));
    }

    [Fact]
    public void CallerErrorsOnSendAreNotSwallowed()
    {
        using var socket = UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0));
        SocketAddress v6 = new IPEndPoint(IPAddress.IPv6Loopback, 9).Serialize();

        var e = Assert.Throws<SocketException>(() => socket.Send(new byte[8], v6));
        Assert.Equal(SocketError.AddressFamilyNotSupported, e.SocketErrorCode);
    }

    [Theory]
    [InlineData("127.0.0.1", 0)]
    [InlineData("255.255.255.255", 9300)]
    public void PeerControlledDestinationsAreLost(string address, int port)
    {
        using var socket = UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0));

        socket.Send(new byte[8], new IPEndPoint(IPAddress.Parse(address), port).Serialize());
    }

    [Fact]
    public void SteadyStateDoesNotAllocate()
    {
        using var a = UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0));
        using var b = UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0));
        SocketAddress to = b.LocalAddress;
        var from = new SocketAddress(AddressFamily.InterNetwork);
        var payload = new byte[1200];
        var buffer = new byte[1500];

        for (int i = 0; i < 100; i++)
        {
            Exchange(a, b, payload, buffer, to, from);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            Exchange(a, b, payload, buffer, to, from);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void MarksDscp34()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the option is read back on Linux");
        using var socket = UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0));
        Assert.Equal(0, TypeOfService(socket));

        Assert.Equal(TrafficClassStatus.Marked, socket.SetTrafficClass(34));

        Assert.Equal(0x88, TypeOfService(socket));
    }

    [Fact]
    public void MarkingAClosedSocketFails()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows sets nothing");
        var socket = UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0));
        socket.Dispose();

        Assert.Equal(TrafficClassStatus.Failed, socket.SetTrafficClass(34));
    }

    // The option as the operating system holds it, not as the class reports it.
    private static int TypeOfService(UdpDatagramSocket socket)
    {
        FieldInfo field = typeof(UdpDatagramSocket).GetField("_socket", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var inner = (Socket)field.GetValue(socket)!;
        return (int)inner.GetSocketOption(SocketOptionLevel.IP, SocketOptionName.TypeOfService)!;
    }

    private static int Port(SocketAddress address) => ((IPEndPoint)new IPEndPoint(IPAddress.Any, 0).Create(address)).Port;

    private static void Exchange(
        UdpDatagramSocket a,
        UdpDatagramSocket b,
        byte[] payload,
        byte[] buffer,
        SocketAddress to,
        SocketAddress from
    )
    {
        a.Send(payload, to);
        if (!b.TryReceive(buffer, from, Generous, out int length) || length != payload.Length)
        {
            Assert.Fail("the loopback datagram did not arrive");
        }
    }
}
