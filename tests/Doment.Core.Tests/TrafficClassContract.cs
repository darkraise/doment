using System.Net;
using System.Net.Sockets;
using Doment.Core.Transport;

namespace Doment.Core.Tests;

// Every datagram socket's marking contract; the UDP socket and the simulated network's sockets derive from it.
public abstract class TrafficClassContract
{
    protected abstract TrafficClassStatus Expected { get; }

    protected abstract IDatagramSocket CreateSocket();

    protected abstract IDatagramSocket CreatePeer();

    [Fact]
    public void MarkingReportsItsStatusAndKeepsTheSocketWorking()
    {
        using IDatagramSocket socket = CreateSocket();
        using IDatagramSocket peer = CreatePeer();
        var payload = new byte[100];
        new Random(34).NextBytes(payload);
        var buffer = new byte[1500];
        var from = new SocketAddress(AddressFamily.InterNetwork);

        Assert.Equal(Expected, socket.SetTrafficClass(34));
        Assert.Equal(Expected, socket.SetTrafficClass(34));

        socket.Send(payload, peer.LocalAddress);
        Assert.True(peer.TryReceive(buffer, from, TimeSpan.FromSeconds(5), out int length));
        Assert.Equal(payload, buffer[..length]);
    }
}
