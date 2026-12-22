using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Protocol.Secure;
using Doment.Simulation;

namespace Doment.Core.Tests;

public sealed class HandshakeTests
{
    private const int Buffer = SecureLimits.MaxDatagram;
    private const int ClientContextBytes = 24;
    private const int ClientHelloBytes = 1200;

    [Fact]
    public void CompletesWithMatchingKeys()
    {
        IDeviceKey hostKey = Key(1);
        IDeviceKey clientKey = Key(2);
        using var client = new ClientHandshake(clientKey, hostKey.PublicKey);
        byte[] hello = WriteHello(client, default);
        Assert.Equal(ClientHelloBytes, hello.Length);

        var hostHello = new byte[Buffer];
        Assert.Equal(
            HandshakeStatus.Ok,
            HostHandshake.Start(hostKey, hello, 77, hostHello, out int hostHelloLength, out HostHandshake? pending)
        );
        using HostHandshake host = pending!;
        Assert.Equal(277, hostHelloLength);

        var finish = new byte[Buffer];
        Assert.Equal(
            HostHelloResult.Accepted,
            client.OnHostHello(hostHello.AsSpan(0, hostHelloLength), finish, out int finishLength, out DeviceId received)
        );
        Assert.Equal(hostKey.Id, received);
        Assert.Equal(HandshakeStatus.Ok, host.Finish(finish.AsSpan(0, finishLength), out DeviceId clientId));
        Assert.Equal(clientKey.Id, clientId);

        using SessionKeys clientKeys = client.Keys;
        using SessionKeys hostKeys = host.TakeKeys();
        Assert.Equal(77u, clientKeys.ConnectionId);
        Assert.Equal(77u, hostKeys.ConnectionId);
        Assert.Equal(hostKey.Id, clientKeys.Peer);
        Assert.Equal(clientKey.Id, hostKeys.Peer);
        Assert.Equal(hostKey.PublicKey.ToArray(), clientKeys.PeerKey);
        Assert.Equal(clientKey.PublicKey.ToArray(), hostKeys.PeerKey);

        byte[] up = Seal(clientKeys.Send, 77, "to the host"u8);
        byte[] down = Seal(hostKeys.Send, 77, "to the client"u8);
        var plaintext = new byte[Buffer];
        Assert.Equal(OpenStatus.Failed, clientKeys.Receive.Open(up, plaintext, out _));
        Assert.Equal(OpenStatus.Failed, hostKeys.Receive.Open(down, plaintext, out _));
        Assert.Equal("to the host"u8.ToArray(), Open(hostKeys.Receive, up));
        Assert.Equal("to the client"u8.ToArray(), Open(clientKeys.Receive, down));
    }

    [Theory]
    [InlineData("untrusted")]
    [InlineData("tampered")]
    [InlineData("bad-signature")]
    [InlineData("duplicate")]
    public void ClientRefusesUntrustedHost(string variant)
    {
        IDeviceKey hostKey = Key(1);
        IDeviceKey clientKey = Key(2);
        IDeviceKey pinned = variant == "untrusted" ? Key(3) : hostKey;
        IDeviceKey signer = variant == "bad-signature" ? new TamperingKey(hostKey, 22 + 600) : hostKey;
        using var client = new ClientHandshake(clientKey, pinned.PublicKey);
        byte[] hello = WriteHello(client, default);
        byte[] hostHello = StartHost(signer, hello, 5, out HostHandshake host);
        using (host)
        {
            if (variant == "tampered")
            {
                hostHello[150] ^= 0x01;
            }

            var finish = new byte[Buffer];
            HostHelloResult result = client.OnHostHello(hostHello, finish, out int finishLength, out DeviceId received);
            switch (variant)
            {
                case "untrusted":
                    Assert.Equal(HostHelloResult.Untrusted, result);
                    Assert.Equal(hostKey.Id, received);
                    break;
                case "tampered":
                    Assert.Equal(HostHelloResult.NotOpened, result);
                    break;
                case "bad-signature":
                    Assert.Equal(HostHelloResult.BadSignature, result);
                    break;
                default:
                    Assert.Equal(HostHelloResult.Accepted, result);
                    using (client.Keys)
                    {
                        byte[] second = StartHost(hostKey, hello, 6, out HostHandshake other);
                        using (other)
                        {
                            Assert.Equal(HostHelloResult.Duplicate, client.OnHostHello(second, finish, out _, out _));
                        }
                    }

                    break;
            }

            if (result != HostHelloResult.Accepted)
            {
                Assert.Equal(0, finishLength);
            }
        }
    }

    [Theory]
    [InlineData("no-common-suite")]
    [InlineData("ephemeral-off-curve")]
    [InlineData("finish-tampered")]
    [InlineData("identity-off-curve")]
    [InlineData("bad-signature")]
    [InlineData("sign-failed")]
    public void HostRefusesBadClients(string variant)
    {
        IDeviceKey hostKey = Key(1);
        var hostHello = new byte[Buffer];
        if (variant is "no-common-suite" or "ephemeral-off-curve")
        {
            var hello = new byte[Buffer];
            byte[] point = OffCurvePoint();
            if (variant == "no-common-suite")
            {
                using var other = new ClientHandshake(Key(2), hostKey.PublicKey);
                byte[] valid = WriteHello(other, default);
                point = valid.AsSpan(4 + 1 + 1 + 32, 65).ToArray();
            }

            byte[] suites = variant == "no-common-suite" ? [9] : [HostHandshake.SuiteP256];
            int length = SecureWriter.WriteClientHello(hello, suites, new byte[32], point, default);
            HandshakeStatus expected = variant == "no-common-suite" ? HandshakeStatus.NoCommonSuite : HandshakeStatus.InvalidKey;
            Assert.Equal(expected, HostHandshake.Start(hostKey, hello.AsSpan(0, length), 3, hostHello, out _, out var none));
            Assert.Null(none);
            return;
        }

        var clientStore = new SimulatedKeyStore(2);
        IDeviceKey clientKey = Key(clientStore);
        IDeviceKey identity = variant switch
        {
            "identity-off-curve" => new FixedKey([.. SecureLimits.SpkiPrefix, .. OffCurvePoint()], clientKey),
            "bad-signature" => new TamperingKey(clientKey, ClientContextBytes + ClientHelloBytes + 50),
            _ => clientKey,
        };
        if (variant == "sign-failed")
        {
            clientStore.SignStatus = KeyStoreStatus.Failed;
        }

        using var client = new ClientHandshake(identity, hostKey.PublicKey);
        byte[] clientHello = WriteHello(client, default);
        byte[] sent = StartHost(hostKey, clientHello, 4, out HostHandshake host);
        using (host)
        {
            var finish = new byte[Buffer];
            HostHelloResult result = client.OnHostHello(sent, finish, out int finishLength, out _);
            if (variant == "sign-failed")
            {
                Assert.Equal(HostHelloResult.SignFailed, result);
                Assert.Equal(0, finishLength);
                return;
            }

            Assert.Equal(HostHelloResult.Accepted, result);
            using SessionKeys unused = client.Keys;
            if (variant == "finish-tampered")
            {
                finish[100] ^= 0x01;
            }

            HandshakeStatus expected = variant switch
            {
                "finish-tampered" => HandshakeStatus.OpenFailed,
                "identity-off-curve" => HandshakeStatus.InvalidKey,
                _ => HandshakeStatus.BadSignature,
            };
            Assert.Equal(expected, host.Finish(finish.AsSpan(0, finishLength), out DeviceId clientId));
            Assert.Equal(default, clientId);
        }
    }

    [Fact]
    public void RefusalOpensOnlyForTheClient()
    {
        IDeviceKey hostKey = Key(1);
        using var client = new ClientHandshake(Key(2), hostKey.PublicKey);
        byte[] hello = WriteHello(client, default);
        byte[] hostHello = StartHost(hostKey, hello, 9, out HostHandshake host);
        using (host)
        {
            var finish = new byte[Buffer];
            Assert.Equal(HostHelloResult.Accepted, client.OnHostHello(hostHello, finish, out int finishLength, out _));
            using SessionKeys unused = client.Keys;
            Assert.Equal(HandshakeStatus.Ok, host.Finish(finish.AsSpan(0, finishLength), out _));

            var refused = new byte[Buffer];
            int length = host.WriteRefused(1, refused);
            Assert.Equal(25, length);
            Assert.True(client.OpenRefused(refused.AsSpan(0, length), out byte reason));
            Assert.Equal(1, reason);

            for (int i = 4; i < length; i++)
            {
                byte[] changed = refused.AsSpan(0, length).ToArray();
                changed[i] ^= 0x01;
                Assert.False(client.OpenRefused(changed, out _));
            }
        }
    }

    // The refusal key has one nonce, so a second refusal would use it twice.
    [Fact]
    public void RefusalIsWrittenOnce()
    {
        IDeviceKey hostKey = Key(1);
        using var client = new ClientHandshake(Key(2), hostKey.PublicKey);
        byte[] hello = WriteHello(client, default);
        var refused = new byte[Buffer];

        StartHost(hostKey, hello, 9, out HostHandshake host);
        using (host)
        {
            Assert.Equal(25, host.WriteRefused(1, refused));
            Array.Clear(refused);
            Assert.Throws<InvalidOperationException>(() => host.WriteRefused(2, refused));
        }

        StartHost(hostKey, hello, 10, out HostHandshake disposed);
        disposed.Dispose();
        Assert.Throws<ObjectDisposedException>(() => disposed.WriteRefused(1, refused));

        Assert.All(refused, b => Assert.Equal(0, b));
    }

    [Fact]
    public void TokenVariantsShareKeys()
    {
        IDeviceKey hostKey = Key(1);
        IDeviceKey clientKey = Key(2);
        var token = new byte[32];
        Array.Fill(token, (byte)7);
        bool[] answers = [false, true];
        foreach (bool answerTheToken in answers)
        {
            using var client = new ClientHandshake(clientKey, hostKey.PublicKey);
            byte[] plain = WriteHello(client, default);
            byte[] withToken = WriteHello(client, token);
            Assert.Equal(plain.AsSpan(4, 1 + 1 + 32 + 65).ToArray(), withToken.AsSpan(4, 1 + 1 + 32 + 65).ToArray());
            Assert.NotEqual(plain, withToken);

            byte[] hostHello = StartHost(hostKey, answerTheToken ? withToken : plain, 11, out HostHandshake host);
            using (host)
            {
                var finish = new byte[Buffer];
                Assert.Equal(HostHelloResult.Accepted, client.OnHostHello(hostHello, finish, out int finishLength, out _));
                using SessionKeys clientKeys = client.Keys;
                Assert.Equal(HandshakeStatus.Ok, host.Finish(finish.AsSpan(0, finishLength), out _));
                using SessionKeys hostKeys = host.TakeKeys();
                Assert.Equal("hello"u8.ToArray(), Open(hostKeys.Receive, Seal(clientKeys.Send, 11, "hello"u8)));
            }
        }
    }

    private static IDeviceKey Key(int seed) => Key(new SimulatedKeyStore(seed));

    private static IDeviceKey Key(SimulatedKeyStore store)
    {
        store.Open(out IDeviceKey? key);
        return key!;
    }

    private static byte[] WriteHello(ClientHandshake client, ReadOnlySpan<byte> token)
    {
        var hello = new byte[Buffer];
        int length = client.WriteClientHello(hello, token);
        return hello.AsSpan(0, length).ToArray();
    }

    private static byte[] StartHost(IDeviceKey hostKey, byte[] clientHello, uint connectionId, out HostHandshake host)
    {
        var hostHello = new byte[Buffer];
        Assert.Equal(
            HandshakeStatus.Ok,
            HostHandshake.Start(hostKey, clientHello, connectionId, hostHello, out int length, out HostHandshake? pending)
        );
        host = pending!;
        return hostHello.AsSpan(0, length).ToArray();
    }

    private static byte[] Seal(RecordDirection direction, uint connectionId, ReadOnlySpan<byte> plaintext)
    {
        using RecordSealer sealer = direction.NewSealer();
        var datagram = new byte[Buffer];
        int length = sealer.Seal(connectionId, plaintext, datagram);
        return datagram.AsSpan(0, length).ToArray();
    }

    private static byte[] Open(RecordOpener opener, byte[] datagram)
    {
        var plaintext = new byte[Buffer];
        Assert.Equal(OpenStatus.Opened, opener.Open(datagram, plaintext, out int length));
        return plaintext.AsSpan(0, length).ToArray();
    }

    private static byte[] OffCurvePoint()
    {
        var point = new byte[65];
        point[0] = 0x04;
        point.AsSpan(1).Fill(0x01);
        Assert.False(P256.IsPoint(point));
        return point;
    }

    // Signs content with one byte changed, so the signature covers a transcript the peer never saw.
    private sealed class TamperingKey(IDeviceKey inner, int changedByte) : IDeviceKey
    {
        public DeviceId Id => inner.Id;

        public ReadOnlyMemory<byte> PublicKey => inner.PublicKey;

        public KeyStoreStatus Sign(ReadOnlySpan<byte> content, Span<byte> signature)
        {
            byte[] changed = content.ToArray();
            changed[changedByte] ^= 0x01;
            return inner.Sign(changed, signature);
        }

        public void Dispose() { }
    }

    private sealed class FixedKey(byte[] publicKey, IDeviceKey signer) : IDeviceKey
    {
        public DeviceId Id => DeviceId.FromPublicKey(publicKey);

        public ReadOnlyMemory<byte> PublicKey => publicKey;

        public KeyStoreStatus Sign(ReadOnlySpan<byte> content, Span<byte> signature) => signer.Sign(content, signature);

        public void Dispose() { }
    }
}
