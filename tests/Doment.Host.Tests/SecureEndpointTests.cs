using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using Doment.Core;
using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Core.Transport;
using Doment.Protocol.Media;
using Doment.Protocol.Secure;
using Doment.Protocol.Skeleton;
using Doment.Simulation;

namespace Doment.Host.Tests;

public enum Mischief
{
    ChangedByte,
    Replay,
    OtherAddress,
    UnknownConnection,
    ClearKeepalive,
    Type27,
    All,
}

[Collection(HostGroup.Name)]
public sealed class SecureEndpointTests
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(500);
    private static readonly IPEndPoint ClientA = new(IPAddress.Parse("10.0.0.2"), 40000);
    private static readonly IPEndPoint ClientB = new(IPAddress.Parse("10.0.0.3"), 40000);
    private static readonly SocketAddress HostAddress = HostHarness.HostAddress.Serialize();
    private static readonly StreamParameters Short = new(30, 60, 64, 64);

    [Fact]
    public void StreamsOverTheHandshake()
    {
        var network = new SimulatedDatagramNetwork();
        using EcdsaDeviceKey hostKey = EcdsaDeviceKey.Generate();
        var devices = new SimulatedPairedDevices();
        using var client = new SecureRawClient(network.Open(ClientA), HostAddress, hostKey.PublicKey);
        devices.Put(client.Entry);
        var hostSent = new List<byte[]>();
        network.Drop(
            HostHarness.HostAddress,
            ClientA,
            (datagram, _) =>
            {
                lock (hostSent)
                {
                    hostSent.Add(datagram.ToArray());
                }

                return false;
            }
        );
        using var host = new HostHarness(HostHarness.Simulated(), network: network, security: Security(hostKey, devices));

        Assert.Equal(HostHelloResult.Accepted, client.Handshake(Generous));
        Streamed streamed = Stream(client, 0x0a0b0c0d, Short);

        string id = client.ConnectionId.ToString("x8", CultureInfo.InvariantCulture);
        string device = client.Key.Id.Display;
        TimedLine sessionClose = host.Log.WaitLine(
            l => l.StartsWith("session 0a0b0c0d close ", StringComparison.Ordinal),
            Generous
        );
        TimedLine connectionClose = host.Log.WaitLine(
            l => l.StartsWith($"connection {id} close ", StringComparison.Ordinal),
            Generous
        );
        uint sent = streamed.FramesSent;
        Assert.InRange(sent, 27u, 30u);
        Assert.Equal(EndReason.Done, streamed.End);
        Assert.Equal(1, streamed.Accepts);
        Assert.Equal((int)sent, streamed.Fragments.Count);
        Assert.All(streamed.Fragments.Values, count => Assert.Equal(14, count));
        Assert.Equal(
            $"session 0a0b0c0d close peer 10.0.0.2:40000 frames {sent} ringDrops 0 encodeFailed 0 recreated 0 rejected 0 end bye worker done",
            sessionClose.Text
        );
        int opened = client.Sent.Count(IsSealed);
        Assert.Equal(
            $"connection {id} close peer 10.0.0.2:40000 device {device} opened {opened} failedOpen 0 replayed 0 wrongPeer 0 denied 0 end bye",
            connectionClose.Text
        );
        List<string> lines = host.Log.Texts();
        Assert.Contains($"connection {id} open peer 10.0.0.2:40000 device {device}", lines);
        Assert.True(lines.IndexOf(sessionClose.Text) < lines.IndexOf(connectionClose.Text));
        lock (hostSent)
        {
            Assert.NotEmpty(hostSent);
            Assert.All(hostSent, d => Assert.True(IsType(d, SecureType.HostHello) || IsSealed(d)));
        }
    }

    [Theory]
    [InlineData(Mischief.ChangedByte)]
    [InlineData(Mischief.Replay)]
    [InlineData(Mischief.OtherAddress)]
    [InlineData(Mischief.UnknownConnection)]
    [InlineData(Mischief.ClearKeepalive)]
    [InlineData(Mischief.Type27)]
    [InlineData(Mischief.All)]
    public void DropsAndCounts(Mischief mischief)
    {
        var network = new SimulatedDatagramNetwork();
        using EcdsaDeviceKey hostKey = EcdsaDeviceKey.Generate();
        var devices = new SimulatedPairedDevices();
        using var client = new SecureRawClient(network.Open(ClientA), HostAddress, hostKey.PublicKey);
        using IDatagramSocket other = network.Open(ClientB);
        devices.Put(client.Entry);
        using var host = new HostHarness(HostHarness.Simulated(), network: network, security: Security(hostKey, devices));
        Assert.Equal(HostHelloResult.Accepted, client.Handshake(Generous));

        Streamed streamed = Stream(
            client,
            0x0a0b0c0d,
            new StreamParameters(60, 60, 64, 64),
            midSession: c => Inject(c, other, mischief)
        );

        bool all = mischief == Mischief.All;
        int Count(Mischief one) => all || mischief == one ? 1 : 0;
        Assert.Equal(EndReason.Done, streamed.End);
        Assert.Equal((int)streamed.FramesSent, streamed.Fragments.Count);
        TimedLine close = host.Log.WaitLine(
            l => l.StartsWith($"connection {client.ConnectionId:x8} close ", StringComparison.Ordinal),
            Generous
        );
        Assert.EndsWith(
            $" failedOpen {Count(Mischief.ChangedByte)} replayed {Count(Mischief.Replay)} wrongPeer {Count(Mischief.OtherAddress)} denied 0 end bye",
            close.Text,
            StringComparison.Ordinal
        );

        Assert.True(host.Stop(Generous));
        List<string> lines = host.Log.Texts();
        int stop = lines.FindIndex(l => l.StartsWith("endpoint stop ", StringComparison.Ordinal));
        Assert.Equal(
            $"endpoint stop clear {Count(Mischief.ClearKeepalive)} unknownConnection {Count(Mischief.UnknownConnection)} handshakesDropped 0",
            lines[stop]
        );
        string[] expected = Count(Mischief.Type27) == 1 ? ["rejected type 1"] : [];
        Assert.Equal(expected, lines.Skip(stop + 1));
    }

    [Fact]
    public void RefusesUnpairedAndRepeats()
    {
        var network = new SimulatedDatagramNetwork();
        using EcdsaDeviceKey hostKey = EcdsaDeviceKey.Generate();
        using var stranger = new SecureRawClient(network.Open(ClientA), HostAddress, hostKey.PublicKey);
        using var host = new HostHarness(
            HostHarness.Simulated(),
            network: network,
            security: Security(hostKey, new SimulatedPairedDevices())
        );

        byte[] hello = stranger.SendClientHello();
        byte[] hostHello = ReceiveRaw(stranger);
        stranger.SendRaw(hello);
        Assert.Equal(hostHello, ReceiveRaw(stranger));

        Assert.Equal(HostHelloResult.Accepted, stranger.Finish(hostHello));
        byte[] refused = ReceiveRaw(stranger);
        Assert.True(stranger.OpenRefused(refused, out byte reason));
        Assert.Equal(1, reason);
        host.Log.WaitLine(
            l => l == $"handshake refused peer 10.0.0.2:40000 device {stranger.Key.Id.Display} reason not-paired",
            Generous
        );

        stranger.SendRaw(stranger.ClientFinish!);
        Assert.Equal(refused, ReceiveRaw(stranger));

        var buffer = new byte[SkeletonLimits.MaxDatagram];
        stranger.Send(buffer.AsSpan(0, SkeletonWriter.WriteHello(buffer, 1, Short)));
        Assert.False(stranger.TryReceiveRaw(Quiet, out _));
        Assert.Equal(0, host.LinksCreated);
        Assert.DoesNotContain(host.Log.Texts(), l => l.StartsWith("connection ", StringComparison.Ordinal));
    }

    [Fact]
    public void DeniedVideoRunsNoHandler()
    {
        var network = new SimulatedDatagramNetwork();
        using EcdsaDeviceKey hostKey = EcdsaDeviceKey.Generate();
        var devices = new SimulatedPairedDevices();
        using var client = new SecureRawClient(network.Open(ClientA), HostAddress, hostKey.PublicKey);
        devices.Put(client.Entry);
        using var host = new HostHarness(
            HostHarness.Simulated(),
            network: network,
            security: Security(hostKey, devices, (_, channel) => channel != Channel.Video)
        );
        Assert.Equal(HostHelloResult.Accepted, client.Handshake(Generous));

        var buffer = new byte[SkeletonLimits.MaxDatagram];
        client.Send(buffer.AsSpan(0, SkeletonWriter.WriteHello(buffer, 0x0a0b0c0d, Short)));

        var plaintext = new byte[SecureLimits.MaxDatagram];
        Assert.True(client.TryReceive(plaintext, Generous, out int length));
        Assert.Equal(SecureRejection.None, SecureParser.Parse(plaintext.AsSpan(0, length), out SecureMessage denied));
        Assert.Equal(SecureType.Denied, denied.Type);
        Assert.Equal((byte)Channel.Video, denied.Channel);
        Assert.False(client.TryReceive(plaintext, Quiet, out _));
        Assert.Equal(0, host.LinksCreated);

        Assert.True(host.Stop(Generous));
        Assert.Contains(
            host.Log.Texts(),
            l =>
                l.StartsWith($"connection {client.ConnectionId:x8} close ", StringComparison.Ordinal)
                && l.EndsWith(" denied 1 end stopped", StringComparison.Ordinal)
        );
        Assert.DoesNotContain(host.Log.Texts(), l => l.StartsWith("session ", StringComparison.Ordinal));
    }

    [Fact]
    public void ReplayedSessionOpensNothing()
    {
        var network = new SimulatedDatagramNetwork();
        using EcdsaDeviceKey hostKey = EcdsaDeviceKey.Generate();
        var devices = new SimulatedPairedDevices();
        using var client = new SecureRawClient(network.Open(ClientA), HostAddress, hostKey.PublicKey);
        devices.Put(client.Entry);
        using var host = new HostHarness(HostHarness.Simulated(), network: network, security: Security(hostKey, devices));
        Assert.Equal(HostHelloResult.Accepted, client.Handshake(Generous));
        Stream(client, 0x0a0b0c0d, new StreamParameters(60, 60, 64, 64), bye: false);

        // The host repeats End and waits for Bye: the connection is live.
        byte[][] captured = [.. client.Sent];
        foreach (byte[] datagram in captured)
        {
            client.SendRaw(datagram);
        }

        var buffer = new byte[SkeletonLimits.MaxDatagram];
        client.Send(buffer.AsSpan(0, SkeletonWriter.WriteBye(buffer, 0x0a0b0c0d)));
        TimedLine close = host.Log.WaitLine(
            l => l.StartsWith($"connection {client.ConnectionId:x8} close ", StringComparison.Ordinal),
            Generous
        );
        Assert.Contains($" replayed {captured.Count(IsSealed)} ", close.Text, StringComparison.Ordinal);
        Assert.EndsWith(" end bye", close.Text, StringComparison.Ordinal);
        while (client.TryReceiveRaw(Quiet, out _)) { }

        foreach (byte[] datagram in client.Sent.ToArray())
        {
            client.SendRaw(datagram);
        }

        var plaintext = new byte[SecureLimits.MaxDatagram];
        Assert.False(client.TryReceive(plaintext, TimeSpan.FromSeconds(1), out _));
        Assert.Equal(1, host.LinksCreated);
        List<string> lines = host.Log.Texts();
        Assert.Single(
            lines,
            l => l.StartsWith("connection ", StringComparison.Ordinal) && l.Contains(" open ", StringComparison.Ordinal)
        );
        Assert.Single(
            lines,
            l => l.StartsWith("session ", StringComparison.Ordinal) && l.Contains(" open ", StringComparison.Ordinal)
        );
    }

    [Fact]
    public void IdleConnectionCloses()
    {
        var network = new SimulatedDatagramNetwork();
        using EcdsaDeviceKey hostKey = EcdsaDeviceKey.Generate();
        var devices = new SimulatedPairedDevices();
        using var client = new SecureRawClient(network.Open(ClientA), HostAddress, hostKey.PublicKey);
        devices.Put(client.Entry);
        using var host = new HostHarness(HostHarness.Simulated(), network: network, security: Security(hostKey, devices));
        Assert.Equal(HostHelloResult.Accepted, client.Handshake(Generous));

        string id = client.ConnectionId.ToString("x8", CultureInfo.InvariantCulture);
        TimedLine open = host.Log.WaitLine(l => l.StartsWith($"connection {id} open ", StringComparison.Ordinal), Generous);
        TimedLine close = host.Log.WaitLine(l => l.StartsWith($"connection {id} close ", StringComparison.Ordinal), Generous);

        Assert.EndsWith(
            " opened 0 failedOpen 0 replayed 0 wrongPeer 0 denied 0 end client-lost",
            close.Text,
            StringComparison.Ordinal
        );
        Assert.InRange((double)(close.At - open.At) / Stopwatch.Frequency, 2.9, 4.0);
    }

    [Fact]
    public void UnansweredClientHelloLeavesALine()
    {
        var clock = new ManualClock();
        var network = new SimulatedDatagramNetwork();
        var store = new SimulatedKeyStore();
        store.Open(out IDeviceKey? hostKey);
        var devices = new SimulatedPairedDevices();
        using var client = new SecureRawClient(network.Open(ClientA), HostAddress, hostKey!.PublicKey);
        devices.Put(client.Entry);
        using var host = new HostHarness(
            HostHarness.Simulated(),
            network: network,
            security: Security(hostKey, devices),
            clock: clock
        );

        var hello = new byte[SecureLimits.PaddedBytes];
        byte[] notAPoint = new byte[SecureLimits.EphemeralKeyBytes];
        notAPoint[0] = 4;
        int length = SecureWriter.WriteClientHello(
            hello,
            [HostHandshake.SuiteP256],
            new byte[SecureLimits.RandomBytes],
            notAPoint,
            default
        );
        client.SendRaw(hello.AsSpan(0, length));
        host.Log.WaitLine(l => l == "handshake failed peer 10.0.0.2:40000 device - reason open-failed", Generous);
        Assert.False(client.TryReceiveRaw(Quiet, out _));

        // A second on, past the one-line-per-second limit of the failed kind.
        clock.WaitUntil(clock.Now + clock.Frequency, CancellationToken.None);
        store.SignStatus = KeyStoreStatus.Failed;
        Assert.Equal(HostHelloResult.NotOpened, client.Handshake(Quiet));
        host.Log.WaitLine(l => l == "handshake failed peer 10.0.0.2:40000 device - reason sign-failed", Generous);
    }

    [Fact]
    public void CapAndHandshakeLines()
    {
        var clock = new ManualClock();
        var network = new SimulatedDatagramNetwork();
        using EcdsaDeviceKey hostKey = EcdsaDeviceKey.Generate();
        var devices = new SimulatedPairedDevices();
        var clients = new List<SecureRawClient>();
        for (int i = 0; i < 65; i++)
        {
            clients.Add(new SecureRawClient(network.Open(Address(1, i)), HostAddress, hostKey.PublicKey));
            devices.Put(clients[^1].Entry);
        }

        using var silent = new SecureRawClient(network.Open(Address(2, 1)), HostAddress, hostKey.PublicKey);
        using var wrongKey = new WrongHostHelloKey();
        using var forger = new SecureRawClient(network.Open(Address(3, 1)), HostAddress, hostKey.PublicKey, wrongKey);
        devices.Put(forger.Entry);
        using var host = new HostHarness(
            HostHarness.Simulated(),
            network: network,
            security: Security(hostKey, devices),
            clock: clock
        );
        try
        {
            Assert.Equal(HostHelloResult.Accepted, forger.Handshake(Generous));
            host.Log.WaitLine(
                l => l == $"handshake failed peer 10.0.3.1:40000 device {forger.Key.Id.Display} reason bad-signature",
                Generous
            );
            Assert.False(forger.TryReceiveRaw(Quiet, out _));

            // A second on, so that the 64 handshakes below fit the 64-per-second start limit.
            clock.WaitUntil(clock.Now + clock.Frequency, CancellationToken.None);
            for (int i = 0; i < 64; i++)
            {
                Assert.Equal(HostHelloResult.Accepted, clients[i].Handshake(Generous));
                host.Log.WaitLine(
                    l => l.StartsWith($"connection {clients[i].ConnectionId:x8} open ", StringComparison.Ordinal),
                    Generous
                );
            }

            clock.WaitUntil(clock.Now + clock.Frequency, CancellationToken.None);
            Assert.Equal(HostHelloResult.Accepted, clients[64].Handshake(Generous));
            Assert.False(clients[64].TryReceiveRaw(Quiet, out _));

            silent.SendClientHello();
            ReceiveRaw(silent);
            clock.WaitUntil(clock.Now + (5 * clock.Frequency), CancellationToken.None);
            host.Log.WaitLine(l => l == "handshake expired peer 10.0.2.1:40000 device - reason timeout", Generous);

            Assert.True(host.Stop(Generous));
            List<string> lines = host.Log.Texts();
            Assert.Contains("endpoint stop clear 0 unknownConnection 0 handshakesDropped 1", lines);
            Assert.Equal(
                64,
                lines.Count(l =>
                    l.StartsWith("connection ", StringComparison.Ordinal) && l.Contains(" open ", StringComparison.Ordinal)
                )
            );
            Assert.DoesNotContain(lines, l => l.Contains($"connection {clients[64].ConnectionId:x8} ", StringComparison.Ordinal));
        }
        finally
        {
            foreach (SecureRawClient client in clients)
            {
                client.Dispose();
            }
        }
    }

    [Fact]
    public void SecureThreadsDoNotAllocate()
    {
        var socket = UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0));
        SocketAddress hostAddress = socket.LocalAddress;
        using EcdsaDeviceKey hostKey = EcdsaDeviceKey.Generate();
        var devices = new SimulatedPairedDevices();
        using var client = new SecureRawClient(
            UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0)),
            hostAddress,
            hostKey.PublicKey
        );
        devices.Put(client.Entry);
        using var host = new HostHarness(HostHarness.Simulated(), socket, security: Security(hostKey, devices));
        Assert.Equal(HostHelloResult.Accepted, client.Handshake(Generous));

        Stream(client, 7, new StreamParameters(1500, 120, 64, 64), timeout: TimeSpan.FromSeconds(60));

        Assert.Equal(0, host.Endpoint.SenderSteadyAllocatedBytes);
        Assert.Equal(0, host.Endpoint.ReceiveSteadyAllocatedBytes);
    }

    private static HostSecurity Security(
        IDeviceKey key,
        SimulatedPairedDevices devices,
        Func<DeviceId, Channel, bool>? capabilities = null
    ) => new(key, DeviceName.FromText("host"), devices, capabilities);

    private static IPEndPoint Address(int subnet, int host) => new(new IPAddress([10, 0, (byte)subnet, (byte)host]), 40000);

    private static byte[] ReceiveRaw(SecureRawClient client)
    {
        Assert.True(client.TryReceiveRaw(Generous, out byte[]? datagram));
        return datagram!;
    }

    private static void Inject(SecureRawClient client, IDatagramSocket other, Mischief mischief)
    {
        var buffer = new byte[SkeletonLimits.MaxDatagram];
        int keepalive = SkeletonWriter.WriteKeepalive(buffer, 0x0a0b0c0d);
        byte[] last = client.Sent.Last(IsSealed);
        bool all = mischief == Mischief.All;
        if (all || mischief == Mischief.ChangedByte)
        {
            // A new packet number, so that the replay window does not drop it before it fails to open.
            byte[] changed = client.Seal(buffer.AsSpan(0, keepalive));
            changed[^1] ^= 0x01;
            client.SendRaw(changed);
        }

        if (all || mischief == Mischief.Replay)
        {
            client.SendRaw(last);
        }

        if (all || mischief == Mischief.OtherAddress)
        {
            other.Send(last, HostAddress);
        }

        if (all || mischief == Mischief.UnknownConnection)
        {
            byte[] unknown = client.Seal(buffer.AsSpan(0, keepalive));
            BinaryPrimitives.WriteUInt32BigEndian(unknown.AsSpan(SecureLimits.HeaderBytes), 0x0BADF00D);
            client.SendRaw(unknown);
        }

        if (all || mischief == Mischief.ClearKeepalive)
        {
            client.SendRaw(buffer.AsSpan(0, keepalive));
        }

        if (all || mischief == Mischief.Type27)
        {
            client.SendRaw([0x44, 0x4D, 1, 27, 0, 0, 0, 0]);
        }
    }

    // Sends a sealed Hello, then reads what the host seals until the first End, sending a Keepalive every 500 ms.
    private static Streamed Stream(
        SecureRawClient client,
        uint session,
        StreamParameters parameters,
        Action<SecureRawClient>? midSession = null,
        bool bye = true,
        TimeSpan? timeout = null
    )
    {
        var buffer = new byte[SkeletonLimits.MaxDatagram];
        var plaintext = new byte[SecureLimits.MaxDatagram];
        client.Send(buffer.AsSpan(0, SkeletonWriter.WriteHello(buffer, session, parameters)));
        int accepts = 0;
        var fragments = new Dictionary<uint, int>();
        long keepaliveAt = Stopwatch.GetTimestamp();
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < (timeout ?? TimeSpan.FromSeconds(20)))
        {
            if (Stopwatch.GetElapsedTime(keepaliveAt) >= TimeSpan.FromMilliseconds(500))
            {
                client.Send(buffer.AsSpan(0, SkeletonWriter.WriteKeepalive(buffer, session)));
                keepaliveAt = Stopwatch.GetTimestamp();
            }

            if (
                !client.TryReceive(plaintext, TimeSpan.FromMilliseconds(100), out int length)
                || SkeletonParser.Parse(plaintext.AsSpan(0, length), out SkeletonMessage message) != Rejection.None
            )
            {
                continue;
            }

            switch (message.Type)
            {
                case MessageType.Accept:
                    accepts++;
                    break;

                case MessageType.Fragment:
                    fragments[message.FrameNumber] = fragments.GetValueOrDefault(message.FrameNumber) + 1;
                    if (fragments.Count == 5 && midSession is not null)
                    {
                        midSession(client);
                        midSession = null;
                    }

                    break;

                case MessageType.End:
                    uint framesSent = message.FramesSent;
                    EndReason end = message.End;
                    if (bye)
                    {
                        client.Send(buffer.AsSpan(0, SkeletonWriter.WriteBye(buffer, session)));
                    }

                    return new Streamed(accepts, fragments, framesSent, end);

                default:
                    break;
            }
        }

        Assert.Fail("no End within the stream's time");
        return null!;
    }

    private static bool IsType(ReadOnlySpan<byte> datagram, SecureType type) =>
        SecureParser.Parse(datagram, out SecureMessage message) == SecureRejection.None && message.Type == type;

    private static bool IsSealed(byte[] datagram) => IsType(datagram, SecureType.Sealed);

    private sealed record Streamed(int Accepts, Dictionary<uint, int> Fragments, uint FramesSent, EndReason End);

    // A paired client's key that signs a HostHello other than the one it received: one byte of the host random
    // differs, so the client's signature covers another HostHello.
    private sealed class WrongHostHelloKey : IDeviceKey
    {
        private const int ContextBytes = 24;
        private const int ClientHelloBytes = SecureLimits.PaddedBytes;
        private const int HostRandomAt = SecureLimits.HeaderBytes + SecureLimits.ConnectionIdBytes + 1;

        private readonly EcdsaDeviceKey _key = EcdsaDeviceKey.Generate();

        public DeviceId Id => _key.Id;

        public ReadOnlyMemory<byte> PublicKey => _key.PublicKey;

        public KeyStoreStatus Sign(ReadOnlySpan<byte> content, Span<byte> signature)
        {
            byte[] other = content.ToArray();
            other[ContextBytes + ClientHelloBytes + HostRandomAt] ^= 0x01;
            return _key.Sign(other, signature);
        }

        public void Dispose() => _key.Dispose();
    }
}
