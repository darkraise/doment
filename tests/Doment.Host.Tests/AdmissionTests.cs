using System.Net;
using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Core.Transport;
using Doment.Protocol.Secure;
using Doment.Simulation;

namespace Doment.Host.Tests;

// The endpoint's clock is a ManualClock the test moves, so every limit is checked inside one held instant.
[Collection(HostGroup.Name)]
public sealed class AdmissionTests
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan Queued = TimeSpan.FromMilliseconds(5);
    private static readonly SocketAddress HostAddress = HostHarness.HostAddress.Serialize();

    [Fact]
    public void RateAndPendingLimits()
    {
        var clock = new ManualClock();
        var network = new SimulatedDatagramNetwork();
        using EcdsaDeviceKey hostKey = EcdsaDeviceKey.Generate();
        List<SecureRawClient> clients = Clients(network, hostKey, subnet: 1, count: 100);
        try
        {
            using var host = Host(network, hostKey, new SimulatedPairedDevices(), clock);
            foreach (SecureRawClient client in clients)
            {
                client.SendClientHello();
            }

            byte[][] answers = [.. clients.Select(ReceiveRaw)];
            Assert.All(answers[..16], a => Assert.Equal(SecureType.HostHello, TypeOf(a)));
            Assert.All(answers[16..], a => Assert.Equal(SecureType.Retry, TypeOf(a)));

            for (int i = 16; i < 100; i++)
            {
                clients[i].SendClientHello(TokenOf(answers[i]));
            }

            // The host handles datagrams in order: once client 0's ClientFinish is answered, every ClientHello
            // before it has been answered or dropped.
            Assert.Equal(HostHelloResult.Accepted, clients[0].Finish(answers[0]));
            Assert.True(clients[0].OpenRefused(ReceiveRaw(clients[0]), out _));
            int[] hostHellos = [.. clients[16..].Select(c => c.TryReceiveRaw(Queued, out byte[]? d) ? 1 : 0)];
            Assert.All(hostHellos[..48], n => Assert.Equal(1, n));
            Assert.All(hostHellos[48..], n => Assert.Equal(0, n));
            Assert.Equal(64, clients.Sum(c => c.Received.Count(d => TypeOf(d) == SecureType.HostHello)));

            Assert.True(host.Stop(Generous));
            List<string> lines = host.Log.Texts();
            Assert.Contains("endpoint stop clear 0 unknownConnection 0 handshakesDropped 36", lines);
            Assert.Single(lines, l => l.StartsWith("handshakes dropped ", StringComparison.Ordinal));
        }
        finally
        {
            Dispose(clients);
        }
    }

    [Fact]
    public void PerAddressLimit()
    {
        var network = new SimulatedDatagramNetwork();
        using EcdsaDeviceKey hostKey = EcdsaDeviceKey.Generate();
        using IDatagramSocket socket = network.Open(Address(1, 1));
        var handshakes = new List<ClientHandshake>();
        using var host = Host(network, hostKey, new SimulatedPairedDevices(), new ManualClock());
        try
        {
            var datagram = new byte[SecureLimits.MaxDatagram];
            for (int i = 0; i < 5; i++)
            {
                new SimulatedKeyStore().Open(out IDeviceKey? key);
                handshakes.Add(new ClientHandshake(key!, hostKey.PublicKey));
                socket.Send(datagram.AsSpan(0, handshakes[^1].WriteClientHello(datagram, default)), HostAddress);
            }

            // Another address's ClientHello, answered after all five.
            using var other = new SecureRawClient(network.Open(Address(2, 1)), HostAddress, hostKey.PublicKey);
            other.SendClientHello();
            Assert.Equal(SecureType.HostHello, TypeOf(ReceiveRaw(other)));

            var from = new SocketAddress(socket.LocalAddress.Family);
            var answers = new List<SecureType>();
            while (socket.TryReceive(datagram, from, Queued, out int length))
            {
                answers.Add(TypeOf(datagram.AsSpan(0, length)));
            }

            Assert.Equal([SecureType.HostHello, SecureType.HostHello, SecureType.HostHello, SecureType.HostHello], answers);
            Assert.True(host.Stop(Generous));
            Assert.Contains("endpoint stop clear 0 unknownConnection 0 handshakesDropped 1", host.Log.Texts());
        }
        finally
        {
            foreach (ClientHandshake handshake in handshakes)
            {
                handshake.Dispose();
            }
        }
    }

    [Fact]
    public void RetryUnderLoad()
    {
        var clock = new ManualClock();
        var network = new SimulatedDatagramNetwork();
        using EcdsaDeviceKey hostKey = EcdsaDeviceKey.Generate();
        var devices = new SimulatedPairedDevices();
        List<SecureRawClient> fillers = Clients(network, hostKey, subnet: 1, count: 16);
        List<SecureRawClient> refill = Clients(network, hostKey, subnet: 2, count: 16);
        using var client = new SecureRawClient(network.Open(Address(3, 1)), HostAddress, hostKey.PublicKey);
        using var other = new SecureRawClient(network.Open(Address(3, 2)), HostAddress, hostKey.PublicKey);
        devices.Put(client.Entry);
        try
        {
            using var host = Host(network, hostKey, devices, clock);
            Pend(fillers);

            client.SendClientHello();
            byte[] retry = ReceiveRaw(client);
            Assert.Equal(SecureType.Retry, TypeOf(retry));
            Assert.False(client.TryReceiveRaw(Quiet, out _));

            client.SendClientHello(TokenOf(retry));
            byte[] hostHello = ReceiveRaw(client);
            Assert.Equal(SecureType.HostHello, TypeOf(hostHello));
            Assert.Equal(HostHelloResult.Accepted, client.Finish(hostHello));
            host.Log.WaitLine(
                l => l.StartsWith($"connection {client.ConnectionId:x8} open ", StringComparison.Ordinal),
                Generous
            );

            other.SendClientHello(TokenOf(retry));
            byte[] otherRetry = ReceiveRaw(other);
            Assert.Equal(SecureType.Retry, TypeOf(otherRetry));

            // Two intervals on, the fillers have expired: 16 new ones bring the load back.
            clock.WaitUntil(clock.Now + (20 * clock.Frequency), CancellationToken.None);
            host.Log.WaitLine(l => l.StartsWith("handshake expired ", StringComparison.Ordinal), Generous);
            Pend(refill);
            other.SendClientHello(TokenOf(otherRetry));
            Assert.Equal(SecureType.Retry, TypeOf(ReceiveRaw(other)));
            Assert.False(other.TryReceiveRaw(Quiet, out _));

            Assert.True(host.Stop(Generous));
            Assert.Contains("endpoint stop clear 0 unknownConnection 0 handshakesDropped 0", host.Log.Texts());
        }
        finally
        {
            Dispose(fillers);
            Dispose(refill);
        }
    }

    [Fact]
    public void HandshakeLinesAreRateLimited()
    {
        var clock = new ManualClock();
        var network = new SimulatedDatagramNetwork();
        using EcdsaDeviceKey hostKey = EcdsaDeviceKey.Generate();
        List<SecureRawClient> clients = Clients(network, hostKey, subnet: 4, count: 11);
        try
        {
            using var host = Host(network, hostKey, new SimulatedPairedDevices(), clock);
            for (int i = 0; i < 10; i++)
            {
                Assert.Equal(HostHelloResult.Accepted, clients[i].Handshake(Generous));
                Assert.True(clients[i].OpenRefused(ReceiveRaw(clients[i]), out _));
            }

            clock.WaitUntil(clock.Now + clock.Frequency, CancellationToken.None);
            Assert.Equal(HostHelloResult.Accepted, clients[10].Handshake(Generous));
            Assert.True(clients[10].OpenRefused(ReceiveRaw(clients[10]), out _));
            host.Log.WaitLine(l => l.EndsWith(" held back)", StringComparison.Ordinal), Generous);

            Assert.Equal(
                [
                    $"handshake refused peer 10.0.4.1:40000 device {clients[0].Key.Id.Display} reason not-paired",
                    $"handshake refused peer 10.0.4.11:40000 device {clients[10].Key.Id.Display} reason not-paired (9 held back)",
                ],
                host.Log.Texts().Where(l => l.StartsWith("handshake refused ", StringComparison.Ordinal))
            );
        }
        finally
        {
            Dispose(clients);
        }
    }

    private static HostHarness Host(
        SimulatedDatagramNetwork network,
        IDeviceKey hostKey,
        SimulatedPairedDevices devices,
        ManualClock clock
    ) =>
        new(
            HostHarness.Simulated(),
            network: network,
            security: new HostSecurity(hostKey, DeviceName.FromText("host"), devices),
            clock: clock
        );

    // Each client sends a ClientHello and receives its HostHello, leaving one more handshake pending.
    private static void Pend(List<SecureRawClient> clients)
    {
        foreach (SecureRawClient client in clients)
        {
            client.SendClientHello();
            Assert.Equal(SecureType.HostHello, TypeOf(ReceiveRaw(client)));
        }
    }

    private static List<SecureRawClient> Clients(
        SimulatedDatagramNetwork network,
        EcdsaDeviceKey hostKey,
        int subnet,
        int count
    ) =>
        [
            .. Enumerable
                .Range(1, count)
                .Select(i => new SecureRawClient(network.Open(Address(subnet, i)), HostAddress, hostKey.PublicKey)),
        ];

    private static void Dispose(List<SecureRawClient> clients)
    {
        foreach (SecureRawClient client in clients)
        {
            client.Dispose();
        }
    }

    private static IPEndPoint Address(int subnet, int host) => new(new IPAddress([10, 0, (byte)subnet, (byte)host]), 40000);

    private static byte[] ReceiveRaw(SecureRawClient client)
    {
        Assert.True(client.TryReceiveRaw(Generous, out byte[]? datagram));
        return datagram!;
    }

    private static SecureType TypeOf(ReadOnlySpan<byte> datagram)
    {
        Assert.Equal(SecureRejection.None, SecureParser.Parse(datagram, out SecureMessage message));
        return message.Type;
    }

    private static byte[] TokenOf(byte[] retry)
    {
        Assert.Equal(SecureRejection.None, SecureParser.Parse(retry, out SecureMessage message));
        Assert.Equal(SecureType.Retry, message.Type);
        return message.Token.ToArray();
    }
}
