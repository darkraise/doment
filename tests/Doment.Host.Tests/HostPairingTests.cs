using System.Diagnostics;
using System.Net;
using Doment.Core;
using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Core.Transport;
using Doment.Protocol.Control;
using Doment.Protocol.Secure;
using Doment.Simulation;

namespace Doment.Host.Tests;

public enum WindowRule
{
    NoWindow,
    SecondClient,
    SecondOpen,
    AfterPaired,
    Expired,
    ClosedByObserver,
    ChangedHello,
}

public enum Refusal
{
    DeclinedHere,
    DeclinedThere,
    BadConfirm,
    NoAnswer,
}

public enum InvalidHello
{
    HostsOwnKey,
    IdentityOffCurve,
    EphemeralOffCurve,
}

[Collection(HostGroup.Name)]
public sealed class HostPairingTests
{
    internal static readonly TimeSpan Generous = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(400);
    internal static readonly IPEndPoint ClientA = new(IPAddress.Parse("10.0.0.2"), 40000);
    internal static readonly IPEndPoint ClientB = new(IPAddress.Parse("10.0.0.3"), 40000);
    internal static readonly IPEndPoint ClientC = new(IPAddress.Parse("10.0.0.4"), 40000);
    internal static readonly SocketAddress HostAddress = HostHarness.HostAddress.Serialize();
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(120);

    [Fact]
    public void PairsInsideTheWindow()
    {
        var network = new SimulatedDatagramNetwork();
        using EcdsaDeviceKey hostKey = EcdsaDeviceKey.Generate();
        var devices = new SimulatedPairedDevices();
        var observer = new RecordingObserver();
        using var client = new PairingRawClient(network.Open(ClientA), HostAddress);
        using var host = new HostHarness(HostHarness.Simulated(), network: network, security: Security(hostKey, devices));

        host.Endpoint.Requests.OpenPairing(Window, observer);
        Assert.Equal(120, observer.Wait<WaitingSeen>(Generous).Seconds);
        int code = client.ToCode();
        RequestSeen request = observer.Wait<RequestSeen>(Generous);
        Assert.Equal(client.Key.Id, request.Peer.Id);
        Assert.Equal("laptop", request.Peer.Name);
        Assert.Equal(code, request.Code);

        byte[] confirm = client.Confirm();
        client.SendRaw(confirm);
        Assert.Null(client.Receive(Quiet));
        Assert.Empty(devices.Entries);
        Assert.Empty(observer.All<ResultSeen>());

        host.Endpoint.Requests.AnswerPairing(observer, accept: true);
        byte[] done = client.Expect(SecureType.PairDone);
        Assert.Equal(PairStep.Done, client.Initiator.OnDone(done, out PairedPeer? paired));
        Assert.Equal(hostKey.Id, paired!.Id);
        Assert.Equal(new ResultSeen(PairingOutcome.Paired, null, null), observer.Wait<ResultSeen>(Generous));
        PairedEntry entry = Assert.Single(devices.Entries);
        Assert.Equal(client.Key.Id, entry.Id);
        Assert.Equal("laptop", entry.Name);
        Assert.Equal(client.Key.PublicKey.ToArray(), entry.PublicKey);
        host.Log.WaitLine(l => l == $"paired {client.Key.Id.Display} laptop", Generous);

        using var session = new SecureRawClient(network.Open(ClientB), HostAddress, hostKey.PublicKey, client.Key);
        Assert.Equal(HostHelloResult.Accepted, session.Handshake(Generous));
        host.Log.WaitLine(l => l.StartsWith($"connection {session.ConnectionId:x8} open ", StringComparison.Ordinal), Generous);
    }

    [Theory]
    [InlineData(WindowRule.NoWindow)]
    [InlineData(WindowRule.SecondClient)]
    [InlineData(WindowRule.SecondOpen)]
    [InlineData(WindowRule.AfterPaired)]
    [InlineData(WindowRule.Expired)]
    [InlineData(WindowRule.ClosedByObserver)]
    [InlineData(WindowRule.ChangedHello)]
    public void WindowRules(WindowRule rule)
    {
        var clock = new ManualClock();
        var network = new SimulatedDatagramNetwork();
        using EcdsaDeviceKey hostKey = EcdsaDeviceKey.Generate();
        var devices = new SimulatedPairedDevices();
        var observer = new RecordingObserver();
        using var client = new PairingRawClient(network.Open(ClientA), HostAddress);
        using var second = new PairingRawClient(network.Open(ClientB), HostAddress);
        using var host = new HostHarness(
            HostHarness.Simulated(),
            network: network,
            security: Security(hostKey, devices),
            clock: rule == WindowRule.Expired ? clock : null
        );
        HostRequests requests = host.Endpoint.Requests;

        switch (rule)
        {
            case WindowRule.NoWindow:
                client.SendHello();
                Assert.Equal(1, client.ExpectRefused());
                break;

            case WindowRule.SecondClient:
                requests.OpenPairing(Window, observer);
                observer.Wait<WaitingSeen>(Generous);
                client.SendHello();
                client.Expect(SecureType.PairCommit);
                second.SendHello();
                Assert.Equal(2, second.ExpectRefused());
                break;

            case WindowRule.SecondOpen:
                requests.OpenPairing(Window, observer);
                observer.Wait<WaitingSeen>(Generous);
                var other = new RecordingObserver();
                requests.OpenPairing(Window, other);
                Assert.Equal(new ResultSeen(PairingOutcome.WindowOpen, null, null), other.Wait<ResultSeen>(Generous));
                Assert.Empty(other.All<WaitingSeen>());
                client.SendHello();
                client.Expect(SecureType.PairCommit);
                break;

            case WindowRule.AfterPaired:
                requests.OpenPairing(Window, observer);
                observer.Wait<WaitingSeen>(Generous);
                client.ToCode();
                observer.Wait<RequestSeen>(Generous);
                requests.AnswerPairing(observer, accept: true);
                client.Confirm();
                client.Expect(SecureType.PairDone);
                Assert.Equal(PairingOutcome.Paired, observer.Wait<ResultSeen>(Generous).Outcome);
                second.SendHello();
                Assert.Equal(1, second.ExpectRefused());
                break;

            case WindowRule.Expired:
                requests.OpenPairing(TimeSpan.FromSeconds(10), observer);
                Assert.Equal(10, observer.Wait<WaitingSeen>(Generous).Seconds);
                clock.WaitUntil(clock.Now + (10 * clock.Frequency), CancellationToken.None);
                Assert.Equal(new ResultSeen(PairingOutcome.Expired, null, null), observer.Wait<ResultSeen>(Generous));
                client.SendHello();
                Assert.Equal(1, client.ExpectRefused());
                break;

            case WindowRule.ClosedByObserver:
                requests.OpenPairing(Window, observer);
                observer.Wait<WaitingSeen>(Generous);
                client.ToCode();
                observer.Wait<RequestSeen>(Generous);
                requests.ClosePairing(observer);
                Assert.Equal(4, client.ExpectRefused());
                Assert.Equal(PairingOutcome.Failed, observer.Wait<ResultSeen>(Generous).Outcome);
                second.SendHello();
                Assert.Equal(1, second.ExpectRefused());
                break;

            case WindowRule.ChangedHello:
                requests.OpenPairing(Window, observer);
                observer.Wait<WaitingSeen>(Generous);
                byte[] hello = client.SendHello();
                byte[] commit = client.Expect(SecureType.PairCommit);
                client.SendRaw(Invalid(hello, InvalidHello.EphemeralOffCurve));
                Assert.Equal(2, client.ExpectRefused());
                client.SendRaw(hello);
                Assert.Equal(commit, client.Expect(SecureType.PairCommit));
                break;
        }

        if (rule != WindowRule.AfterPaired)
        {
            Assert.Empty(devices.Entries);
        }
    }

    [Theory]
    [InlineData(Refusal.DeclinedHere)]
    [InlineData(Refusal.DeclinedThere)]
    [InlineData(Refusal.BadConfirm)]
    [InlineData(Refusal.NoAnswer)]
    public void RefusalsAddNothing(Refusal refusal)
    {
        var clock = new ManualClock();
        var network = new SimulatedDatagramNetwork();
        using EcdsaDeviceKey hostKey = EcdsaDeviceKey.Generate();
        var devices = new SimulatedPairedDevices();
        var observer = new RecordingObserver();
        using var client = new PairingRawClient(network.Open(ClientA), HostAddress);
        using var host = new HostHarness(
            HostHarness.Simulated(),
            network: network,
            security: Security(hostKey, devices),
            clock: refusal == Refusal.NoAnswer ? clock : null
        );
        HostRequests requests = host.Endpoint.Requests;
        requests.OpenPairing(Window, observer);
        observer.Wait<WaitingSeen>(Generous);

        PairingOutcome expected;
        switch (refusal)
        {
            case Refusal.DeclinedHere:
                client.ToCode();
                observer.Wait<RequestSeen>(Generous);
                requests.AnswerPairing(observer, accept: false);
                Assert.Equal(3, client.ExpectRefused());
                expected = PairingOutcome.DeclinedHere;
                break;

            case Refusal.DeclinedThere:
                client.ToCode();
                observer.Wait<RequestSeen>(Generous);
                client.SendRefused(3);
                expected = PairingOutcome.DeclinedThere;
                break;

            case Refusal.BadConfirm:
                client.ToCode();
                observer.Wait<RequestSeen>(Generous);
                requests.AnswerPairing(observer, accept: true);
                var buffer = new byte[SecureLimits.MaxDatagram];
                Assert.Equal(PairStep.Continue, client.Initiator.Confirm(buffer, out int length));
                byte[] confirm = buffer[..length];
                confirm[^1] ^= 0x01;
                client.SendRaw(confirm);
                Assert.Equal(4, client.ExpectRefused());
                expected = PairingOutcome.Failed;
                break;

            default:
                client.ToCode();
                observer.Wait<RequestSeen>(Generous);
                clock.WaitUntil(clock.Now + (60 * clock.Frequency), CancellationToken.None);
                Assert.Equal(4, client.ExpectRefused());
                expected = PairingOutcome.Failed;
                break;
        }

        Assert.Equal(new ResultSeen(expected, null, null), observer.Wait<ResultSeen>(Generous));
        Assert.Empty(devices.Entries);
        Assert.DoesNotContain(host.Log.Texts(), l => l.StartsWith("paired ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(InvalidHello.HostsOwnKey)]
    [InlineData(InvalidHello.IdentityOffCurve)]
    [InlineData(InvalidHello.EphemeralOffCurve)]
    public void InvalidHellosLeaveTheWindowOpen(InvalidHello kind)
    {
        var network = new SimulatedDatagramNetwork();
        using EcdsaDeviceKey hostKey = EcdsaDeviceKey.Generate();
        var devices = new SimulatedPairedDevices();
        var observer = new RecordingObserver();
        using var stranger = new PairingRawClient(
            network.Open(ClientB),
            HostAddress,
            kind == InvalidHello.HostsOwnKey ? hostKey : null
        );
        using var client = new PairingRawClient(network.Open(ClientA), HostAddress);
        using var host = new HostHarness(HostHarness.Simulated(), network: network, security: Security(hostKey, devices));
        HostRequests requests = host.Endpoint.Requests;
        requests.OpenPairing(Window, observer);
        observer.Wait<WaitingSeen>(Generous);

        stranger.SendRaw(Invalid(stranger.Hello(), kind));
        Assert.Equal(4, stranger.ExpectRefused());
        Assert.Empty(observer.All<ResultSeen>());

        client.ToCode();
        Assert.Equal(client.Key.Id, observer.Wait<RequestSeen>(Generous).Peer.Id);
        requests.AnswerPairing(observer, accept: true);
        client.Confirm();
        client.Expect(SecureType.PairDone);
        Assert.Equal(PairingOutcome.Paired, observer.Wait<ResultSeen>(Generous).Outcome);
        Assert.Equal(client.Key.Id, Assert.Single(devices.Entries).Id);
    }

    [Fact]
    public void InvalidHellosAreLimited()
    {
        var clock = new ManualClock();
        var network = new SimulatedDatagramNetwork();
        using EcdsaDeviceKey hostKey = EcdsaDeviceKey.Generate();
        var observer = new RecordingObserver();
        using var stranger = new PairingRawClient(network.Open(ClientA), HostAddress);
        using var marker = new SecureRawClient(network.Open(ClientB), HostAddress, hostKey.PublicKey);
        using var host = new HostHarness(
            HostHarness.Simulated(),
            network: network,
            security: Security(hostKey, new SimulatedPairedDevices()),
            clock: clock
        );
        host.Endpoint.Requests.OpenPairing(Window, observer);
        observer.Wait<WaitingSeen>(Generous);
        byte[] invalid = Invalid(stranger.Hello(), InvalidHello.EphemeralOffCurve);

        Assert.Equal(64, Answered());
        clock.WaitUntil(clock.Now + clock.Frequency, CancellationToken.None);
        Assert.Equal(64, Answered());
        Assert.Empty(observer.All<ResultSeen>());

        // The host answers in arrival order, so once it answers the ClientHello it has handled every PairHello.
        int Answered()
        {
            for (int i = 0; i < 200; i++)
            {
                stranger.SendRaw(invalid);
            }

            marker.SendClientHello();
            Assert.True(marker.TryReceiveRaw(Generous, out _), "no HostHello");
            int refused = 0;
            while (stranger.Receive(Quiet) is { } answer)
            {
                Assert.True(IsType(answer, SecureType.PairRefused));
                refused++;
            }

            return refused;
        }
    }

    [Fact]
    public void ResendsAndReplays()
    {
        var network = new SimulatedDatagramNetwork();
        using EcdsaDeviceKey hostKey = EcdsaDeviceKey.Generate();
        var devices = new SimulatedPairedDevices();
        var observer = new RecordingObserver();
        using var client = new PairingRawClient(network.Open(ClientA), HostAddress);
        using var attacker = new PairingRawClient(network.Open(ClientB), HostAddress);
        int doneSent = 0;
        network.Drop(
            HostHarness.HostAddress,
            ClientA,
            (datagram, _) => IsType(datagram, SecureType.PairDone) && Interlocked.Increment(ref doneSent) == 1
        );
        using var host = new HostHarness(HostHarness.Simulated(), network: network, security: Security(hostKey, devices));
        HostRequests requests = host.Endpoint.Requests;
        requests.OpenPairing(Window, observer);
        observer.Wait<WaitingSeen>(Generous);

        byte[] hello = client.SendHello();
        byte[] commit = client.Expect(SecureType.PairCommit);
        client.SendRaw(hello);
        Assert.Equal(commit, client.Expect(SecureType.PairCommit));
        var nonce = new byte[SecureLimits.MaxDatagram];
        Assert.Equal(PairStep.Continue, client.Initiator.OnCommit(commit, nonce, out int nonceLength));
        client.SendRaw(nonce.AsSpan(0, nonceLength));
        byte[] reveal = client.Expect(SecureType.PairReveal);
        client.SendRaw(nonce.AsSpan(0, nonceLength));
        Assert.Equal(reveal, client.Expect(SecureType.PairReveal));
        Assert.Equal(PairStep.Continue, client.Initiator.OnReveal(reveal, out _));
        observer.Wait<RequestSeen>(Generous);

        requests.AnswerPairing(observer, accept: true);
        byte[] confirm = client.Confirm();
        Assert.Equal(PairingOutcome.Paired, observer.Wait<ResultSeen>(Generous).Outcome);
        Assert.Null(client.Receive(Quiet));
        client.SendRaw(confirm);
        byte[] done = client.Expect(SecureType.PairDone);
        client.SendRaw(confirm);
        Assert.Equal(done, client.Expect(SecureType.PairDone));
        Assert.Equal(PairStep.Done, client.Initiator.OnDone(done, out _));
        PairedEntry entry = Assert.Single(devices.Entries);

        // Every datagram the client sent, replayed from another address into a new window.
        var replayObserver = new RecordingObserver();
        requests.OpenPairing(Window, replayObserver);
        replayObserver.Wait<WaitingSeen>(Generous);
        attacker.SendRaw(hello);
        attacker.Expect(SecureType.PairCommit);
        attacker.SendRaw(nonce.AsSpan(0, nonceLength));
        attacker.Expect(SecureType.PairReveal);
        replayObserver.Wait<RequestSeen>(Generous);
        requests.AnswerPairing(replayObserver, accept: true);
        attacker.SendRaw(confirm);
        Assert.Equal(4, attacker.ExpectRefused());
        Assert.Equal(PairingOutcome.Failed, replayObserver.Wait<ResultSeen>(Generous).Outcome);
        Assert.Same(entry, Assert.Single(devices.Entries));
    }

    [Fact]
    public void UnsyncedListStillPairs()
    {
        var network = new SimulatedDatagramNetwork();
        using EcdsaDeviceKey hostKey = EcdsaDeviceKey.Generate();
        var devices = new SimulatedPairedDevices
        {
            NotDurable = new KeyStoreResult(KeyStoreStatus.Ok, "/state/paired-devices.json", "fsync failed EIO"),
        };
        var observer = new RecordingObserver();
        using var client = new PairingRawClient(network.Open(ClientA), HostAddress);
        using var host = new HostHarness(HostHarness.Simulated(), network: network, security: Security(hostKey, devices));
        host.Endpoint.Requests.OpenPairing(Window, observer);
        observer.Wait<WaitingSeen>(Generous);

        client.ToCode();
        observer.Wait<RequestSeen>(Generous);
        host.Endpoint.Requests.AnswerPairing(observer, accept: true);
        client.Confirm();

        byte[] done = client.Expect(SecureType.PairDone);
        Assert.Equal(PairStep.Done, client.Initiator.OnDone(done, out _));
        Assert.Equal(new ResultSeen(PairingOutcome.Paired, null, null), observer.Wait<ResultSeen>(Generous));
        Assert.Equal(client.Key.Id, Assert.Single(devices.Entries).Id);
        host.Log.WaitLine(l => l == "/state/paired-devices.json: fsync failed EIO", Generous);
        host.Log.WaitLine(l => l == $"paired {client.Key.Id.Display} laptop", Generous);

        using var session = new SecureRawClient(network.Open(ClientB), HostAddress, hostKey.PublicKey, client.Key);
        Assert.Equal(HostHelloResult.Accepted, session.Handshake(Generous));
        host.Log.WaitLine(l => l.StartsWith($"connection {session.ConnectionId:x8} open ", StringComparison.Ordinal), Generous);
    }

    [Fact]
    public void ListNotWritten()
    {
        var network = new SimulatedDatagramNetwork();
        using EcdsaDeviceKey hostKey = EcdsaDeviceKey.Generate();
        var devices = new SimulatedPairedDevices
        {
            FailWrites = new KeyStoreResult(KeyStoreStatus.Failed, "/state/paired-devices.json", "disk full"),
        };
        var observer = new RecordingObserver();
        using var client = new PairingRawClient(network.Open(ClientA), HostAddress);
        using var host = new HostHarness(HostHarness.Simulated(), network: network, security: Security(hostKey, devices));
        host.Endpoint.Requests.OpenPairing(Window, observer);
        observer.Wait<WaitingSeen>(Generous);

        client.ToCode();
        observer.Wait<RequestSeen>(Generous);
        host.Endpoint.Requests.AnswerPairing(observer, accept: true);
        client.Confirm();

        Assert.Equal(4, client.ExpectRefused());
        Assert.Equal(
            new ResultSeen(PairingOutcome.ListNotWritten, "/state/paired-devices.json", "disk full"),
            observer.Wait<ResultSeen>(Generous)
        );
        Assert.Empty(devices.Entries);
        using var session = new SecureRawClient(network.Open(ClientB), HostAddress, hostKey.PublicKey, client.Key);
        Assert.Equal(HostHelloResult.Accepted, session.Handshake(Generous));
        Assert.True(session.TryReceiveRaw(Generous, out byte[]? refused));
        Assert.True(session.OpenRefused(refused!, out byte reason));
        Assert.Equal(1, reason);
    }

    [Fact]
    public void CallbackFailuresKeepTheEndpoint()
    {
        var network = new SimulatedDatagramNetwork();
        using EcdsaDeviceKey hostKey = EcdsaDeviceKey.Generate();
        var devices = new SimulatedPairedDevices();
        using var client = new PairingRawClient(network.Open(ClientA), HostAddress);
        using var host = new HostHarness(HostHarness.Simulated(), network: network, security: Security(hostKey, devices));
        HostRequests requests = host.Endpoint.Requests;

        var throwing = new ThrowingObserver();
        requests.OpenPairing(Window, throwing);
        Assert.True(SpinWait.SpinUntil(() => throwing.Calls == 1, Generous), "the window did not open");
        client.ToCode();
        requests.Revoke(client.Key.Id.Display, _ => throw new InvalidOperationException("control connection closed"));
        requests.ClosePairing(throwing);
        Assert.Equal(4, client.ExpectRefused());

        IReadOnlyList<PairedEntry>? listed = null;
        using var replied = new ManualResetEventSlim();
        requests.ListDevices(entries =>
        {
            listed = entries;
            replied.Set();
        });
        Assert.True(replied.Wait(Generous), "no ListDevices reply");
        Assert.Empty(listed!);
        Assert.Equal(3, throwing.Calls);
        Assert.Equal(4, host.Log.Texts().Count(l => l == $"request callback failed {nameof(InvalidOperationException)}"));
    }

    internal static HostSecurity Security(IDeviceKey key, SimulatedPairedDevices devices) =>
        new(key, DeviceName.FromText("host"), devices);

    // One changed bit in a point's last byte leaves the curve.
    private static byte[] Invalid(byte[] hello, InvalidHello kind)
    {
        byte[] changed = [.. hello];
        int identityEnd = SecureLimits.HeaderBytes + SecureLimits.PairingIdBytes + SecureLimits.IdentityKeyBytes;
        switch (kind)
        {
            case InvalidHello.IdentityOffCurve:
                changed[identityEnd - 1] ^= 0x01;
                break;

            case InvalidHello.EphemeralOffCurve:
                changed[identityEnd + SecureLimits.EphemeralKeyBytes - 1] ^= 0x01;
                break;

            default:
                break;
        }

        return changed;
    }

    internal static bool IsType(ReadOnlySpan<byte> datagram, SecureType type) =>
        SecureParser.Parse(datagram, out SecureMessage message) == SecureRejection.None && message.Type == type;
}

internal sealed record WaitingSeen(int Seconds);

internal sealed record RequestSeen(PairedPeer Peer, int Code);

internal sealed record ResultSeen(PairingOutcome Outcome, string? Path, string? Cause);

// An operator whose every call fails, as a control connection that closed would.
internal sealed class ThrowingObserver : IPairingObserver
{
    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    public void Waiting(int seconds) => Fail();

    public void Request(PairedPeer peer, int code) => Fail();

    public void Result(PairingOutcome outcome, string? path, string? cause) => Fail();

    private void Fail()
    {
        Interlocked.Increment(ref _calls);
        throw new InvalidOperationException("control connection closed");
    }
}

// Records what the host reports to its operator; the host calls it on its receive thread.
internal sealed class RecordingObserver : IPairingObserver
{
    // Monitor.Wait needs an object lock.
    private readonly object _gate = new();
    private readonly List<object> _seen = [];

    public void Waiting(int seconds) => Add(new WaitingSeen(seconds));

    public void Request(PairedPeer peer, int code) => Add(new RequestSeen(peer, code));

    public void Result(PairingOutcome outcome, string? path, string? cause) => Add(new ResultSeen(outcome, path, cause));

    public List<T> All<T>()
    {
        lock (_gate)
        {
            return [.. _seen.OfType<T>()];
        }
    }

    public T Wait<T>(TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        lock (_gate)
        {
            while (true)
            {
                if (_seen.OfType<T>().FirstOrDefault() is { } found)
                {
                    return found;
                }

                TimeSpan remaining = timeout - watch.Elapsed;
                Assert.True(remaining > TimeSpan.Zero, $"no {typeof(T).Name} within {timeout}");
                Monitor.Wait(_gate, remaining);
            }
        }
    }

    private void Add(object seen)
    {
        lock (_gate)
        {
            _seen.Add(seen);
            Monitor.PulseAll(_gate);
        }
    }
}

// A pairing client written from PairingInitiator alone, so that tests can repeat, drop or change its datagrams.
internal sealed class PairingRawClient : IDisposable
{
    private readonly IDatagramSocket _socket;
    private readonly SocketAddress _host;
    private readonly SocketAddress _from;
    private readonly byte[] _buffer = new byte[SecureLimits.MaxDatagram * 2];

    public PairingRawClient(IDatagramSocket socket, SocketAddress host, IDeviceKey? key = null)
    {
        _socket = socket;
        _host = host;
        _from = new SocketAddress(socket.LocalAddress.Family);
        if (key is null)
        {
            new SimulatedKeyStore().Open(out key);
        }

        Key = key!;
        Initiator = new PairingInitiator(Key, DeviceName.FromText("laptop"));
    }

    public IDeviceKey Key { get; }

    public PairingInitiator Initiator { get; }

    public byte[] Hello()
    {
        var hello = new byte[SecureLimits.PaddedBytes];
        Initiator.WriteHello(hello);
        return hello;
    }

    public byte[] SendHello()
    {
        byte[] hello = Hello();
        SendRaw(hello);
        return hello;
    }

    // PairHello, PairCommit, PairNonce and PairReveal; returns the code the client computed.
    public int ToCode()
    {
        SendHello();
        var nonce = new byte[SecureLimits.MaxDatagram];
        Assert.Equal(PairStep.Continue, Initiator.OnCommit(Expect(SecureType.PairCommit), nonce, out int length));
        SendRaw(nonce.AsSpan(0, length));
        Assert.Equal(PairStep.Continue, Initiator.OnReveal(Expect(SecureType.PairReveal), out int code));
        return code;
    }

    public byte[] Confirm()
    {
        var confirm = new byte[SecureLimits.MaxDatagram];
        PairStep step = Initiator.Confirm(confirm, out int length);
        Assert.True(step is PairStep.Continue or PairStep.Repeat);
        byte[] bytes = confirm[..length];
        SendRaw(bytes);
        return bytes;
    }

    public void SendRefused(byte reason)
    {
        var refused = new byte[SecureLimits.MaxDatagram];
        int length = SecureWriter.WritePairRefused(
            refused,
            Hello().AsSpan(SecureLimits.HeaderBytes, SecureLimits.PairingIdBytes),
            reason
        );
        SendRaw(refused.AsSpan(0, length));
    }

    public void SendRaw(ReadOnlySpan<byte> datagram) => _socket.Send(datagram, _host);

    public byte[] Expect(SecureType type)
    {
        byte[]? datagram = Receive(HostPairingTests.Generous);
        Assert.NotNull(datagram);
        Assert.True(HostPairingTests.IsType(datagram, type), $"expected {type}");
        return datagram;
    }

    public byte ExpectRefused()
    {
        byte[] refused = Expect(SecureType.PairRefused);
        SecureParser.Parse(refused, out SecureMessage message);
        return message.Reason;
    }

    public byte[]? Receive(TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (timeout - watch.Elapsed is { Ticks: > 0 } remaining)
        {
            if (_socket.TryReceive(_buffer, _from, remaining, out int length) && _from.Equals(_host))
            {
                return _buffer[..length];
            }
        }

        return null;
    }

    public void Dispose()
    {
        Initiator.Dispose();
        _socket.Dispose();
    }
}
