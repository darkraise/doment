using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Protocol.Secure;
using Doment.Simulation;

namespace Doment.Core.Tests;

public sealed class PairingTests
{
    private const int Buffer = SecureLimits.MaxDatagram;
    private const int PairHeadBytes = SecureLimits.HeaderBytes + SecureLimits.PairingIdBytes;

    private static readonly byte[] ClientName = "laptop"u8.ToArray();
    private static readonly byte[] HostName = "office desk"u8.ToArray();

    [Fact]
    public void PairsWithEqualCodes()
    {
        IDeviceKey clientKey = Key(1);
        IDeviceKey hostKey = Key(2);
        using var client = new PairingInitiator(clientKey, ClientName);
        using var host = new PairingResponder(hostKey, HostName);

        Exchange exchange = Run(client, host);

        Assert.Equal(exchange.ClientCode, exchange.HostCode);
        Assert.InRange(exchange.ClientCode, 0, 999_999);
        Assert.Equal(PairStep.Done, exchange.HostConfirm);
        Assert.Equal(PairStep.Done, exchange.ClientDone);
        AssertPeer(clientKey, "laptop", exchange.HostSaw);
        AssertPeer(hostKey, "office desk", exchange.ClientSaw);
        AssertPeer(clientKey, "laptop", host.Client);
        AssertPeer(hostKey, "office desk", client.Host);
        Assert.Equal("492 817", PairingCode.Format(492817));
        Assert.Equal("000 005", PairingCode.Format(5));
    }

    [Fact]
    public void ManInTheMiddleCodesDiffer()
    {
        for (int seed = 1; seed <= 1000; seed++)
        {
            IDeviceKey clientKey = Key(new SimulatedKeyStore(seed));
            IDeviceKey middleKey = Key(new SimulatedKeyStore(seed + 1000));
            IDeviceKey hostKey = Key(new SimulatedKeyStore(seed + 2000));
            using var client = new PairingInitiator(clientKey, ClientName);
            using var middleTowardClient = new PairingResponder(middleKey, HostName);
            using var middleTowardHost = new PairingInitiator(middleKey, ClientName);
            using var host = new PairingResponder(hostKey, HostName);

            // The middle has to commit toward the client before it sees the client's nonce.
            byte[] commitToClient = Answer(middleTowardClient, Hello(client));
            byte[] commitToMiddle = Answer(host, Hello(middleTowardHost));
            byte[] clientNonce = Nonce(client, commitToClient);
            byte[] middleNonce = Nonce(middleTowardHost, commitToMiddle);
            byte[] revealToMiddle = Reveal(host, middleNonce, out int hostCode);
            byte[] revealToClient = Reveal(middleTowardClient, clientNonce, out int middleCodeTowardClient);
            Assert.Equal(PairStep.Continue, middleTowardHost.OnReveal(revealToMiddle, out int middleCodeTowardHost));
            Assert.Equal(PairStep.Continue, client.OnReveal(revealToClient, out int clientCode));

            Assert.Equal(hostCode, middleCodeTowardHost);
            Assert.Equal(clientCode, middleCodeTowardClient);
            Assert.True(
                clientCode != hostCode,
                $"run {seed}: client and host both show {PairingCode.Format(clientCode)}; nonces and ephemeral keys are OS-random, so this run cannot be replayed by seed; a chance match has probability 10^-6 per run (spec section 5): rerun once, and treat a second match as a bug"
            );
        }
    }

    [Theory]
    [InlineData("reveal-mismatch")]
    [InlineData("other-commit")]
    [InlineData("same-commit")]
    [InlineData("repeated-hello")]
    [InlineData("other-nonce")]
    public void CommitmentAndBinding(string variant)
    {
        using var client = new PairingInitiator(Key(1), ClientName);
        using var host = new PairingResponder(Key(2), HostName);
        byte[] hello = Hello(client);
        byte[] commit = Answer(host, hello);
        switch (variant)
        {
            case "reveal-mismatch":
            {
                Nonce(client, commit);
                var reveal = new byte[Buffer];
                int length = SecureWriter.WritePairReveal(reveal, host.PairingId, new byte[SecureLimits.NonceBytes]);
                Assert.Equal(PairStep.Failed, client.OnReveal(reveal.AsSpan(0, length), out _));
                break;
            }

            case "other-commit":
            {
                Nonce(client, commit);
                using var other = new PairingResponder(Key(3), HostName);
                byte[] otherCommit = Answer(other, hello);
                var nonce = new byte[Buffer];
                Assert.Equal(PairStep.Failed, client.OnCommit(otherCommit, nonce, out int length));
                Assert.Equal(0, length);
                break;
            }

            case "same-commit":
            {
                byte[] first = Nonce(client, commit);
                var again = new byte[Buffer];
                Assert.Equal(PairStep.Repeat, client.OnCommit(commit, again, out int length));
                Assert.Equal(first, again.AsSpan(0, length).ToArray());
                byte[] reveal = Reveal(host, first, out int hostCode);
                Assert.Equal(PairStep.Continue, client.OnReveal(reveal, out int clientCode));
                Assert.Equal(hostCode, clientCode);
                Finish(client, host, out PairStep hostConfirm, out PairStep clientDone, out _, out _);
                Assert.Equal(PairStep.Done, hostConfirm);
                Assert.Equal(PairStep.Done, clientDone);
                break;
            }

            case "repeated-hello":
            {
                var again = new byte[Buffer];
                Assert.Equal(PairStep.Repeat, host.OnHello(hello, again, out int length));
                Assert.Equal(commit, again.AsSpan(0, length).ToArray());
                break;
            }

            case "other-nonce":
            {
                byte[] nonce = Nonce(client, commit);
                Reveal(host, nonce, out _);
                var changed = new byte[Buffer];
                var otherValue = new byte[SecureLimits.NonceBytes];
                otherValue[0] = 0x5A;
                int changedLength = SecureWriter.WritePairNonce(changed, host.PairingId, otherValue);
                var reveal = new byte[Buffer];
                Assert.Equal(PairStep.Failed, host.OnNonce(changed.AsSpan(0, changedLength), reveal, out int length, out _));
                Assert.Equal(0, length);
                break;
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(variant));
        }
    }

    [Theory]
    [InlineData("own-key")]
    [InlineData("confirm-tampered")]
    [InlineData("confirm-other-transcript")]
    [InlineData("ephemeral-off-curve")]
    [InlineData("identity-off-curve")]
    [InlineData("sign-failed")]
    public void RefusesBadPeers(string variant)
    {
        IDeviceKey hostKey = Key(2);
        var clientStore = new SimulatedKeyStore(1);
        IDeviceKey clientKey = variant switch
        {
            "own-key" => hostKey,
            "confirm-other-transcript" => new TamperingKey(Key(clientStore), 30),
            _ => Key(clientStore),
        };
        using var client = new PairingInitiator(clientKey, ClientName);
        using var host = new PairingResponder(hostKey, HostName);
        var commit = new byte[Buffer];
        switch (variant)
        {
            case "own-key":
                Assert.Equal(PairStep.Failed, host.OnHello(Hello(client), commit, out int ownLength));
                Assert.Equal(0, ownLength);
                Assert.Null(host.Client);
                return;
            case "ephemeral-off-curve":
            case "identity-off-curve":
            {
                var hello = new byte[Buffer];
                ReadOnlySpan<byte> identity =
                    variant == "identity-off-curve" ? [.. SecureLimits.SpkiPrefix, .. OffCurvePoint()] : clientKey.PublicKey.Span;
                byte[] ephemeral = variant == "ephemeral-off-curve" ? OffCurvePoint() : PointOf(Key(5));
                int length = SecureWriter.WritePairHello(hello, new byte[16], identity, ephemeral, ClientName);
                Assert.Equal(PairStep.Failed, host.OnHello(hello.AsSpan(0, length), commit, out int offLength));
                Assert.Equal(0, offLength);
                return;
            }
        }

        byte[] nonce = Nonce(client, Answer(host, Hello(client)));
        Assert.Equal(PairStep.Continue, client.OnReveal(Reveal(host, nonce, out _), out _));
        if (variant == "sign-failed")
        {
            clientStore.SignStatus = KeyStoreStatus.Failed;
            var failed = new byte[Buffer];
            Assert.Equal(PairStep.Failed, client.Confirm(failed, out int failedLength));
            Assert.Equal(0, failedLength);
            return;
        }

        var confirm = new byte[Buffer];
        Assert.Equal(PairStep.Continue, client.Confirm(confirm, out int confirmLength));
        if (variant == "confirm-tampered")
        {
            confirm[PairHeadBytes + 10] ^= 0x01;
        }

        Assert.Equal(PairStep.Failed, host.OnConfirm(confirm.AsSpan(0, confirmLength), out PairedPeer? peer));
        Assert.Null(peer);
    }

    [Fact]
    public void ConfirmSealedOnce()
    {
        using var client = new PairingInitiator(Key(1), ClientName);
        using var host = new PairingResponder(Key(2), HostName);
        byte[] nonce = Nonce(client, Answer(host, Hello(client)));
        Assert.Equal(PairStep.Continue, client.OnReveal(Reveal(host, nonce, out _), out _));

        var first = new byte[Buffer];
        var second = new byte[Buffer];
        Assert.Equal(PairStep.Continue, client.Confirm(first, out int firstLength));
        Assert.Equal(PairStep.Repeat, client.Confirm(second, out int secondLength));
        Assert.Equal(PairHeadBytes + SecureLimits.SignatureBytes + SecureLimits.TagBytes, firstLength);
        Assert.Equal(first.AsSpan(0, firstLength).ToArray(), second.AsSpan(0, secondLength).ToArray());
    }

    private static Exchange Run(PairingInitiator client, PairingResponder host)
    {
        byte[] nonce = Nonce(client, Answer(host, Hello(client)));
        byte[] reveal = Reveal(host, nonce, out int hostCode);
        Assert.Equal(PairStep.Continue, client.OnReveal(reveal, out int clientCode));
        Finish(
            client,
            host,
            out PairStep hostConfirm,
            out PairStep clientDone,
            out PairedPeer? hostSaw,
            out PairedPeer? clientSaw
        );
        return new Exchange(clientCode, hostCode, hostConfirm, clientDone, hostSaw, clientSaw);
    }

    private static void Finish(
        PairingInitiator client,
        PairingResponder host,
        out PairStep hostConfirm,
        out PairStep clientDone,
        out PairedPeer? hostSaw,
        out PairedPeer? clientSaw
    )
    {
        var confirm = new byte[Buffer];
        Assert.Equal(PairStep.Continue, client.Confirm(confirm, out int confirmLength));
        hostConfirm = host.OnConfirm(confirm.AsSpan(0, confirmLength), out hostSaw);
        var done = new byte[Buffer];
        int doneLength = host.WriteDone(done);
        clientDone = client.OnDone(done.AsSpan(0, doneLength), out clientSaw);
    }

    private static byte[] Hello(PairingInitiator client)
    {
        var hello = new byte[Buffer];
        int length = client.WriteHello(hello);
        Assert.Equal(SecureLimits.PaddedBytes, length);
        return hello.AsSpan(0, length).ToArray();
    }

    private static byte[] Answer(PairingResponder host, byte[] hello)
    {
        var commit = new byte[Buffer];
        Assert.Equal(PairStep.Continue, host.OnHello(hello, commit, out int length));
        return commit.AsSpan(0, length).ToArray();
    }

    private static byte[] Nonce(PairingInitiator client, byte[] commit)
    {
        var nonce = new byte[Buffer];
        Assert.Equal(PairStep.Continue, client.OnCommit(commit, nonce, out int length));
        return nonce.AsSpan(0, length).ToArray();
    }

    private static byte[] Reveal(PairingResponder host, byte[] nonce, out int code)
    {
        var reveal = new byte[Buffer];
        Assert.Equal(PairStep.Continue, host.OnNonce(nonce, reveal, out int length, out code));
        return reveal.AsSpan(0, length).ToArray();
    }

    private static void AssertPeer(IDeviceKey expected, string name, PairedPeer? peer)
    {
        Assert.NotNull(peer);
        Assert.Equal(expected.Id, peer.Id);
        Assert.Equal(expected.PublicKey.ToArray(), peer.PublicKey);
        Assert.Equal(name, peer.Name);
    }

    private static IDeviceKey Key(int seed) => Key(new SimulatedKeyStore(seed));

    private static IDeviceKey Key(SimulatedKeyStore store)
    {
        store.Open(out IDeviceKey? key);
        return key!;
    }

    private static byte[] PointOf(IDeviceKey key) => key.PublicKey.Span[SecureLimits.SpkiPrefix.Length..].ToArray();

    private static byte[] OffCurvePoint()
    {
        var point = new byte[65];
        point[0] = 0x04;
        point.AsSpan(1).Fill(0x01);
        Assert.False(P256.IsPoint(point));
        return point;
    }

    private sealed record Exchange(
        int ClientCode,
        int HostCode,
        PairStep HostConfirm,
        PairStep ClientDone,
        PairedPeer? HostSaw,
        PairedPeer? ClientSaw
    );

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
}
