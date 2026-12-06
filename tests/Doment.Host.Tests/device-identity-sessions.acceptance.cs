using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Core.Transport;
using Doment.Protocol.Control;
using Doment.Protocol.Media;
using Doment.Protocol.Secure;
using Doment.Protocol.Skeleton;
using Doment.Simulation;

namespace Doment.Host.Tests;

/// <summary>
/// Acceptance tests of the device-identity-sessions spec for the host (A8, A9, A10, A15, A16, A20, A21, A24, A34,
/// A35, A38, A39). The host runs over <c>SimulatedDatagramNetwork</c> against scripted peers; expectations are the
/// literal values of sections 5 to 9 and 11 of the spec.
/// </summary>
[Collection(HostGroup.Name)]
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class DeviceIdentitySessionsHostAcceptance
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(600);
    private static readonly IPEndPoint ClientA = new(IPAddress.Parse("10.0.0.2"), 40000);
    private static readonly IPEndPoint ClientB = new(IPAddress.Parse("10.0.0.3"), 40000);
    private static readonly IPEndPoint ClientC = new(IPAddress.Parse("10.0.0.4"), 40000);
    private static readonly SocketAddress HostAddress = HostHarness.HostAddress.Serialize();

    private static IDeviceKey KeyOf(int seed)
    {
        new SimulatedKeyStore(seed).Open(out IDeviceKey? key);
        return key!;
    }

    private static HostSecurity Security(
        IDeviceKey hostKey,
        IPairedDeviceStore devices,
        Func<DeviceId, Channel, bool>? capabilities = null
    ) => new(hostKey, DeviceName.FromText("host"), devices, capabilities);

    private static PairedEntry Entry(IDeviceKey key, string name = "client") =>
        new(key.Id, name, key.PublicKey.ToArray(), DateTimeOffset.UnixEpoch, null);

    private static SecureType? TypeOf(byte[] datagram) =>
        SecureParser.Parse(datagram, out SecureMessage message) == SecureRejection.None ? message.Type : null;

    private sealed class Window : IPairingObserver
    {
        private readonly Lock _gate = new();
        private readonly List<PairingOutcome> _outcomes = [];
        private readonly List<int> _codes = [];
        private HostRequests? _requests;
        private bool? _answer;
        private volatile bool _waiting;

        public bool IsOpen => _waiting;

        // Answers each PairingRequest at once with accept (true) or decline (false); null leaves it to the test.
        public Window AutoAnswer(HostRequests requests, bool? accept)
        {
            _requests = requests;
            _answer = accept;
            return this;
        }

        public void Waiting(int seconds) => _waiting = true;

        public void Request(PairedPeer peer, int code)
        {
            lock (_gate)
            {
                _codes.Add(code);
            }

            if (_answer is bool accept)
            {
                _requests!.AnswerPairing(this, accept);
            }
        }

        public void Result(PairingOutcome outcome, string? path, string? cause)
        {
            lock (_gate)
            {
                _outcomes.Add(outcome);
            }
        }

        public List<PairingOutcome> Outcomes()
        {
            lock (_gate)
            {
                return [.. _outcomes];
            }
        }

        public List<int> Codes()
        {
            lock (_gate)
            {
                return [.. _codes];
            }
        }

        public PairingOutcome WaitOutcome(TimeSpan timeout)
        {
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < timeout)
            {
                List<PairingOutcome> now = Outcomes();
                if (now.Count > 0)
                {
                    return now[0];
                }

                Thread.Sleep(5);
            }

            Assert.Fail("the pairing window reported no outcome");
            return default;
        }

        public void WaitOpen()
        {
            var watch = Stopwatch.StartNew();
            while (!_waiting)
            {
                Assert.True(watch.Elapsed < Generous, "the pairing window did not open");
                Thread.Sleep(5);
            }
        }
    }

    private static Window OpenWindow(HostHarness host, bool? accept)
    {
        var window = new Window().AutoAnswer(host.Endpoint.Requests, accept);
        host.Endpoint.Requests.OpenPairing(TimeSpan.FromSeconds(120), window);
        window.WaitOpen();
        return window;
    }

    // A pairing client over the simulated network: it sends what the test says and records every datagram.
    private sealed class RawPairer : IDisposable
    {
        private readonly IDatagramSocket _socket;
        private readonly SocketAddress _from;
        private readonly byte[] _buffer = new byte[2048];

        public RawPairer(SimulatedDatagramNetwork network, IPEndPoint address, IDeviceKey key, string name = "laptop")
        {
            _socket = network.Open(address);
            _from = new SocketAddress(_socket.LocalAddress.Family);
            Key = key;
            Initiator = new PairingInitiator(key, DeviceName.FromText(name));
        }

        public IDeviceKey Key { get; }

        public PairingInitiator Initiator { get; }

        public List<byte[]> Sent { get; } = [];

        public List<byte[]> Received { get; } = [];

        public void Send(byte[] datagram)
        {
            Sent.Add(datagram);
            _socket.Send(datagram, HostAddress);
        }

        public byte[] Hello()
        {
            var buffer = new byte[1300];
            int length = Initiator.WriteHello(buffer);
            byte[] hello = buffer.AsSpan(0, length).ToArray();
            Send(hello);
            return hello;
        }

        public byte[]? Next(TimeSpan timeout)
        {
            if (_socket.TryReceive(_buffer, _from, timeout, out int length))
            {
                byte[] datagram = _buffer.AsSpan(0, length).ToArray();
                Received.Add(datagram);
                return datagram;
            }

            return null;
        }

        // Receives until a datagram of the given type arrives, or null after the timeout.
        public byte[]? Expect(SecureType type, TimeSpan timeout)
        {
            var watch = Stopwatch.StartNew();
            while (timeout - watch.Elapsed is { Ticks: > 0 } remaining)
            {
                byte[]? datagram = Next(remaining);
                if (datagram is not null && TypeOf(datagram) == type)
                {
                    return datagram;
                }
            }

            return null;
        }

        public byte[] ToReveal()
        {
            Hello();
            byte[] commit = Expect(SecureType.PairCommit, Generous) ?? throw new TimeoutException("no PairCommit");
            var nonce = new byte[1300];
            Assert.Equal(PairStep.Continue, Initiator.OnCommit(commit, nonce, out int length));
            Send(nonce.AsSpan(0, length).ToArray());
            byte[] reveal = Expect(SecureType.PairReveal, Generous) ?? throw new TimeoutException("no PairReveal");
            Assert.Equal(PairStep.Continue, Initiator.OnReveal(reveal, out _));
            return reveal;
        }

        public byte[] Confirm()
        {
            var confirm = new byte[1300];
            Assert.Equal(PairStep.Continue, Initiator.Confirm(confirm, out int length));
            byte[] bytes = confirm.AsSpan(0, length).ToArray();
            Send(bytes);
            return bytes;
        }

        public void Dispose()
        {
            Initiator.Dispose();
            _socket.Dispose();
        }
    }

    private static byte ReasonOf(byte[] refused)
    {
        Assert.Equal(SecureRejection.None, SecureParser.Parse(refused, out SecureMessage message));
        Assert.Equal(SecureType.PairRefused, message.Type);
        return message.Reason;
    }

    private static void WaitFor(Func<bool> condition, string what)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < Generous, "timed out waiting for " + what);
            Thread.Sleep(5);
        }
    }

    // ---- A8 ----------------------------------------------------------------------------------------------------

    [Fact]
    public void a8_a_replay_of_every_datagram_of_a_captured_completed_pairing_pairs_nothing()
    {
        var network = new SimulatedDatagramNetwork();
        var devices = new SimulatedPairedDevices();
        using var host = new HostHarness(HostHarness.Simulated(), network: network, security: Security(KeyOf(1), devices));
        Window first = OpenWindow(host, true);
        using IDeviceKey clientKey = KeyOf(2);
        using var pairer = new RawPairer(network, ClientA, clientKey);
        pairer.ToReveal();
        pairer.Confirm();
        Assert.NotNull(pairer.Expect(SecureType.PairDone, Generous));
        Assert.Equal(PairingOutcome.Paired, first.WaitOutcome(Generous));
        Assert.Single(devices.Entries);

        RevokeReply? revoked = null;
        host.Endpoint.Requests.Revoke(clientKey.Id.Full, reply => revoked = reply);
        WaitFor(() => revoked is not null, "the revoke reply");
        Assert.Empty(devices.Entries);
        Window second = OpenWindow(host, true);
        byte[][] captured = [.. pairer.Sent];
        Assert.True(captured.Length >= 3);

        using IDatagramSocket fromAnotherAddress = network.Open(ClientB);
        foreach (byte[] datagram in captured)
        {
            fromAnotherAddress.Send(datagram, HostAddress);
        }

        Thread.Sleep(Quiet);
        foreach (byte[] datagram in captured)
        {
            pairer.Send(datagram);
        }

        Thread.Sleep(Quiet);

        Assert.Empty(devices.Entries);
        Assert.DoesNotContain(PairingOutcome.Paired, second.Outcomes());
    }

    // ---- A9 ----------------------------------------------------------------------------------------------------

    [Fact]
    public void a9_a_pair_hello_with_no_window_open_gets_pair_refused_1_and_adds_nothing()
    {
        var network = new SimulatedDatagramNetwork();
        var devices = new SimulatedPairedDevices();
        using var host = new HostHarness(HostHarness.Simulated(), network: network, security: Security(KeyOf(3), devices));
        using IDeviceKey clientKey = KeyOf(4);
        using var pairer = new RawPairer(network, ClientA, clientKey);

        pairer.Hello();

        byte[]? refused = pairer.Expect(SecureType.PairRefused, Generous);
        Assert.NotNull(refused);
        Assert.Equal(1, ReasonOf(refused));
        Assert.Empty(devices.Entries);
    }

    [Theory]
    [InlineData("paired")]
    [InlineData("declined")]
    [InlineData("failed")]
    public void a9_a_second_clients_pair_hello_while_a_window_is_bound_gets_pair_refused_2_and_the_window_closes_after_each_outcome(
        string outcome
    )
    {
        var network = new SimulatedDatagramNetwork();
        var devices = new SimulatedPairedDevices();
        using var host = new HostHarness(HostHarness.Simulated(), network: network, security: Security(KeyOf(5), devices));
        Window window = OpenWindow(host, outcome == "declined" ? null : true);
        using IDeviceKey clientKey = KeyOf(6);
        using IDeviceKey impostor = KeyOf(9);
        using var signer = new SplitKey(clientKey, impostor);
        using IDeviceKey otherKey = KeyOf(7);
        using var first = new RawPairer(network, ClientA, outcome == "failed" ? signer : clientKey);
        using var second = new RawPairer(network, ClientB, otherKey);
        using var third = new RawPairer(network, ClientC, KeyOf(8));

        first.ToReveal();
        second.Hello();
        byte[]? busy = second.Expect(SecureType.PairRefused, Generous);
        Assert.NotNull(busy);
        Assert.Equal(2, ReasonOf(busy));
        Assert.Empty(devices.Entries);

        if (outcome == "declined")
        {
            host.Endpoint.Requests.AnswerPairing(window, false);
            Assert.Equal(PairingOutcome.DeclinedHere, window.WaitOutcome(Generous));
        }
        else
        {
            first.Confirm();
            Assert.Equal(outcome == "paired" ? PairingOutcome.Paired : PairingOutcome.Failed, window.WaitOutcome(Generous));
        }

        third.Hello();
        byte[]? closed = third.Expect(SecureType.PairRefused, Generous);
        Assert.NotNull(closed);
        Assert.Equal(1, ReasonOf(closed));
        Assert.DoesNotContain(devices.Entries, e => e.Id == otherKey.Id);
        Assert.Equal(outcome == "paired" ? 1 : 0, devices.Entries.Count);
    }

    // ---- A10 ---------------------------------------------------------------------------------------------------

    private sealed class SplitKey(IDeviceKey advertised, IDeviceKey signer) : IDeviceKey
    {
        public DeviceId Id => advertised.Id;

        public ReadOnlyMemory<byte> PublicKey => advertised.PublicKey;

        public KeyStoreStatus Sign(ReadOnlySpan<byte> content, Span<byte> signature) => signer.Sign(content, signature);

        public void Dispose() { }
    }

    [Fact]
    public void a10_a_pairing_whose_client_identity_key_equals_the_hosts_own_key_fails_and_adds_nothing()
    {
        var network = new SimulatedDatagramNetwork();
        var devices = new SimulatedPairedDevices();
        using IDeviceKey hostKey = KeyOf(9);
        using var host = new HostHarness(HostHarness.Simulated(), network: network, security: Security(hostKey, devices));
        Window window = OpenWindow(host, true);
        using var pairer = new RawPairer(network, ClientA, hostKey);

        pairer.Hello();

        Assert.Equal(PairingOutcome.Failed, window.WaitOutcome(Generous));
        Assert.Empty(devices.Entries);
        Assert.Null(pairer.Expect(SecureType.PairCommit, Quiet));
    }

    [Fact]
    public void a10_a_pair_confirm_whose_signature_does_not_verify_fails_and_adds_nothing()
    {
        var network = new SimulatedDatagramNetwork();
        var devices = new SimulatedPairedDevices();
        using var host = new HostHarness(HostHarness.Simulated(), network: network, security: Security(KeyOf(10), devices));
        Window window = OpenWindow(host, true);
        using IDeviceKey real = KeyOf(11);
        using IDeviceKey impostor = KeyOf(12);
        using var forged = new SplitKey(real, impostor);
        using var pairer = new RawPairer(network, ClientA, forged);
        pairer.ToReveal();

        pairer.Confirm();

        Assert.Equal(PairingOutcome.Failed, window.WaitOutcome(Generous));
        Assert.Empty(devices.Entries);
        Assert.Null(pairer.Expect(SecureType.PairDone, Quiet));
    }

    // ---- A15, A38 ----------------------------------------------------------------------------------------------

    [Fact]
    public void a15_a_client_unknown_to_the_host_gets_handshake_refused_and_no_frame_and_the_host_logs_it()
    {
        var network = new SimulatedDatagramNetwork();
        var devices = new SimulatedPairedDevices();
        using IDeviceKey hostKey = KeyOf(13);
        IDeviceKey stranger = KeyOf(14);
        using var client = new SecureRawClient(network.Open(ClientA), HostAddress, hostKey.PublicKey, stranger);
        using var host = new HostHarness(HostHarness.Simulated(), network: network, security: Security(hostKey, devices));

        Assert.Equal(HostHelloResult.Accepted, client.Handshake(Generous));

        byte[]? refused = null;
        var watch = Stopwatch.StartNew();
        while (
            refused is null && watch.Elapsed < Generous && client.TryReceiveRaw(Generous - watch.Elapsed, out byte[]? datagram)
        )
        {
            if (TypeOf(datagram!) == SecureType.HandshakeRefused)
            {
                refused = datagram;
            }
        }

        Assert.NotNull(refused);
        Assert.True(client.OpenRefused(refused, out byte reason));
        Assert.Equal(1, reason);
        client.Send("hello"u8);
        Assert.False(client.TryReceiveRaw(Quiet, out byte[]? more), "the host sent a datagram after refusing");
        Assert.Null(more);
        Assert.DoesNotContain(client.Received, d => TypeOf(d) == SecureType.Sealed);
        Assert.Empty(devices.Entries);
        Assert.DoesNotContain(host.Log.Texts(), l => l.StartsWith("connection ", StringComparison.Ordinal));
        string expected = $"handshake refused peer 10.0.0.2:40000 device {stranger.Id.Display} reason not-paired";
        host.Log.WaitLine(l => l == expected, Generous);
        Assert.True(host.Stop(Generous));
        Assert.Matches(
            @"^endpoint stop clear \d+ unknownConnection \d+ handshakesDropped \d+$",
            host.Log.Texts().Last(l => l.StartsWith("endpoint stop ", StringComparison.Ordinal))
        );
    }

    [Fact]
    public void a15_a_revoked_client_gets_handshake_refused_on_its_next_connection()
    {
        var network = new SimulatedDatagramNetwork();
        var devices = new SimulatedPairedDevices();
        using IDeviceKey hostKey = KeyOf(15);
        IDeviceKey clientKey = KeyOf(16);
        devices.Put(Entry(clientKey));
        using var host = new HostHarness(HostHarness.Simulated(), network: network, security: Security(hostKey, devices));
        using (var first = new SecureRawClient(network.Open(ClientA), HostAddress, hostKey.PublicKey, clientKey))
        {
            Assert.Equal(HostHelloResult.Accepted, first.Handshake(Generous));
            host.Log.WaitLine(l => l.StartsWith($"connection {first.ConnectionId:x8} open ", StringComparison.Ordinal), Generous);
        }

        RevokeReply? reply = null;
        host.Endpoint.Requests.Revoke(clientKey.Id.Display, r => reply = r);
        WaitFor(() => reply is not null, "the revoke reply");
        Assert.Equal(RevokeOutcome.Revoked, reply!.Outcome);
        Assert.Empty(devices.Entries);

        using var second = new SecureRawClient(network.Open(ClientB), HostAddress, hostKey.PublicKey, clientKey);
        Assert.Equal(HostHelloResult.Accepted, second.Handshake(Generous));
        byte[]? refused = null;
        var watch = Stopwatch.StartNew();
        while (
            refused is null && watch.Elapsed < Generous && second.TryReceiveRaw(Generous - watch.Elapsed, out byte[]? datagram)
        )
        {
            if (TypeOf(datagram!) == SecureType.HandshakeRefused)
            {
                refused = datagram;
            }
        }

        Assert.NotNull(refused);
        Assert.True(second.OpenRefused(refused, out byte reason));
        Assert.Equal(1, reason);
        Assert.False(second.TryReceiveRaw(Quiet, out _));
    }

    // ---- sessions ----------------------------------------------------------------------------------------------

    private sealed record Streamed(int Accepts, int Frames, uint FramesSent, EndReason End);

    // Sends a sealed Hello, then reads what the host seals until the first End, with a Keepalive every 500 ms; the
    // midSession action runs once after the fifth frame's first fragment.
    private static Streamed Stream(SecureRawClient client, uint session, StreamParameters parameters, Action? midSession = null)
    {
        var buffer = new byte[SkeletonLimits.MaxDatagram];
        var plaintext = new byte[SecureLimits.MaxDatagram];
        client.Send(buffer.AsSpan(0, SkeletonWriter.WriteHello(buffer, session, parameters)));
        int accepts = 0;
        var frames = new HashSet<uint>();
        long keepaliveAt = Stopwatch.GetTimestamp();
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(20))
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
                    frames.Add(message.FrameNumber);
                    if (frames.Count == 5 && midSession is not null)
                    {
                        midSession();
                        midSession = null;
                    }

                    break;
                case MessageType.End:
                    client.Send(buffer.AsSpan(0, SkeletonWriter.WriteBye(buffer, session)));
                    return new Streamed(accepts, frames.Count, message.FramesSent, message.End);
                default:
                    break;
            }
        }

        Assert.Fail("no End within the stream's time");
        return null!;
    }

    private static string CloseLine(HostHarness host, uint connection) =>
        host.Log.WaitLine(l => l.StartsWith($"connection {connection:x8} close ", StringComparison.Ordinal), Generous).Text;

    private static long Counter(string line, string name) =>
        long.Parse(Regex.Match(line, $@" {name} (\d+)").Groups[1].Value, CultureInfo.InvariantCulture);

    // ---- A16 ---------------------------------------------------------------------------------------------------

    [Fact]
    public void a16_each_kind_of_bad_datagram_is_dropped_and_counted_in_its_own_counter_and_the_session_continues()
    {
        var network = new SimulatedDatagramNetwork();
        var devices = new SimulatedPairedDevices();
        using IDeviceKey hostKey = KeyOf(17);
        IDeviceKey clientKey = KeyOf(18);
        devices.Put(Entry(clientKey));
        using var client = new SecureRawClient(network.Open(ClientA), HostAddress, hostKey.PublicKey, clientKey);
        using IDatagramSocket other = network.Open(ClientB);
        using var host = new HostHarness(HostHarness.Simulated(), network: network, security: Security(hostKey, devices));
        Assert.Equal(HostHelloResult.Accepted, client.Handshake(Generous));
        var keepalive = new byte[SkeletonLimits.MaxDatagram];
        int keepaliveLength = SkeletonWriter.WriteKeepalive(keepalive, 0x0a0b0c0d);

        Streamed streamed = Stream(
            client,
            0x0a0b0c0d,
            new StreamParameters(60, 60, 64, 64),
            () =>
            {
                byte[] last = client.Sent.Last(d => TypeOf(d) == SecureType.Sealed);
                byte[] changed = client.Seal(keepalive.AsSpan(0, keepaliveLength));
                changed[^1] ^= 0x01;
                client.SendRaw(changed);
                client.SendRaw(last);
                other.Send(last, HostAddress);
                byte[] unknown = client.Seal(keepalive.AsSpan(0, keepaliveLength));
                BinaryPrimitives.WriteUInt32BigEndian(unknown.AsSpan(4), 0x0BADF00D);
                client.SendRaw(unknown);
                client.SendRaw(keepalive.AsSpan(0, keepaliveLength).ToArray());
            }
        );

        Assert.Equal(EndReason.Done, streamed.End);
        Assert.Equal((int)streamed.FramesSent, streamed.Frames);
        Assert.Equal(1, streamed.Accepts);
        string close = CloseLine(host, client.ConnectionId);
        Assert.Equal(1, Counter(close, "failedOpen"));
        Assert.Equal(1, Counter(close, "replayed"));
        Assert.Equal(1, Counter(close, "wrongPeer"));
        Assert.EndsWith(" end bye", close, StringComparison.Ordinal);
        Assert.True(host.Stop(Generous));
        string stop = host.Log.Texts().Last(l => l.StartsWith("endpoint stop ", StringComparison.Ordinal));
        Assert.Equal(1, Counter(stop, "clear"));
        Assert.Equal(1, Counter(stop, "unknownConnection"));
        Assert.Equal(0, Counter(stop, "handshakesDropped"));
    }

    // ---- A20 ---------------------------------------------------------------------------------------------------

    [Fact]
    public void a20_the_host_resends_byte_identical_host_hello_and_handshake_refused_for_a_repeated_request()
    {
        var network = new SimulatedDatagramNetwork();
        var devices = new SimulatedPairedDevices();
        using IDeviceKey hostKey = KeyOf(19);
        IDeviceKey stranger = KeyOf(20);
        using var client = new SecureRawClient(network.Open(ClientA), HostAddress, hostKey.PublicKey, stranger);
        using var host = new HostHarness(HostHarness.Simulated(), network: network, security: Security(hostKey, devices));

        byte[] hello = client.SendClientHello();
        Assert.True(client.TryReceiveRaw(Generous, out byte[]? first));
        client.SendRaw(hello);
        Assert.True(client.TryReceiveRaw(Generous, out byte[]? second));

        Assert.Equal(SecureType.HostHello, TypeOf(first!));
        Assert.Equal(first, second);

        Assert.Equal(HostHelloResult.Accepted, client.Finish(first!));
        Assert.True(client.TryReceiveRaw(Generous, out byte[]? refused1));
        client.SendRaw(client.ClientFinish!);
        Assert.True(client.TryReceiveRaw(Generous, out byte[]? refused2));
        Assert.Equal(SecureType.HandshakeRefused, TypeOf(refused1!));
        Assert.Equal(refused1, refused2);
    }

    [Fact]
    public void a20_the_host_resends_byte_identical_pair_commit_pair_reveal_and_pair_done_for_a_repeated_request()
    {
        var network = new SimulatedDatagramNetwork();
        var devices = new SimulatedPairedDevices();
        using var host = new HostHarness(HostHarness.Simulated(), network: network, security: Security(KeyOf(21), devices));
        Window window = OpenWindow(host, true);
        using IDeviceKey clientKey = KeyOf(22);
        using var pairer = new RawPairer(network, ClientA, clientKey);

        byte[] hello = pairer.Hello();
        byte[] commit1 = pairer.Expect(SecureType.PairCommit, Generous)!;
        pairer.Send(hello);
        byte[] commit2 = pairer.Expect(SecureType.PairCommit, Generous)!;
        Assert.Equal(commit1, commit2);

        var nonce = new byte[1300];
        Assert.Equal(PairStep.Continue, pairer.Initiator.OnCommit(commit1, nonce, out int nonceLength));
        byte[] nonceBytes = nonce.AsSpan(0, nonceLength).ToArray();
        pairer.Send(nonceBytes);
        byte[] reveal1 = pairer.Expect(SecureType.PairReveal, Generous)!;
        pairer.Send(nonceBytes);
        byte[] reveal2 = pairer.Expect(SecureType.PairReveal, Generous)!;
        Assert.Equal(reveal1, reveal2);

        Assert.Equal(PairStep.Continue, pairer.Initiator.OnReveal(reveal1, out _));
        byte[] confirm = pairer.Confirm();
        byte[] done1 = pairer.Expect(SecureType.PairDone, Generous)!;
        Assert.Equal(PairingOutcome.Paired, window.WaitOutcome(Generous));
        pairer.Send(confirm);
        byte[] done2 = pairer.Expect(SecureType.PairDone, Generous)!;
        Assert.Equal(done1, done2);
        Assert.Single(devices.Entries);
    }

    // ---- A21 ---------------------------------------------------------------------------------------------------

    private static IPEndPoint Address(int subnet, int host, int port = 40000) =>
        new(new IPAddress([10, 0, (byte)subnet, (byte)host]), port);

    private static void Advance(ManualClock clock, double seconds) =>
        clock.WaitUntil(clock.Now + (long)(seconds * clock.Frequency), CancellationToken.None);

    [Fact]
    public void a21_more_than_64_client_hellos_within_one_second_start_at_most_64_handshakes_and_count_the_rest_as_dropped()
    {
        var clock = new ManualClock();
        var network = new SimulatedDatagramNetwork();
        var devices = new SimulatedPairedDevices();
        using IDeviceKey hostKey = KeyOf(23);
        var clients = new List<SecureRawClient>();
        try
        {
            for (int i = 0; i < 70; i++)
            {
                IDeviceKey key = KeyOf(100 + i);
                devices.Put(Entry(key));
                clients.Add(new SecureRawClient(network.Open(Address(1, i + 1)), HostAddress, hostKey.PublicKey, key));
            }

            using var host = new HostHarness(
                HostHarness.Simulated(),
                network: network,
                security: Security(hostKey, devices),
                clock: clock
            );
            Advance(clock, 1);
            int answered = 0;
            foreach (SecureRawClient client in clients)
            {
                client.SendClientHello();
                if (
                    client.TryReceiveRaw(TimeSpan.FromMilliseconds(400), out byte[]? datagram)
                    && TypeOf(datagram!) == SecureType.HostHello
                )
                {
                    answered++;
                    Assert.Equal(HostHelloResult.Accepted, client.Finish(datagram!));
                    host.Log.WaitLine(
                        l => l.StartsWith($"connection {client.ConnectionId:x8} open ", StringComparison.Ordinal),
                        Generous
                    );
                }
            }

            Assert.Equal(64, answered);
            Assert.True(host.Stop(Generous));
            string stop = host.Log.Texts().Last(l => l.StartsWith("endpoint stop ", StringComparison.Ordinal));
            Assert.Equal(6, Counter(stop, "handshakesDropped"));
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
    public void a21_with_16_pending_a_client_hello_without_a_token_gets_retry_and_a_valid_token_completes_the_handshake()
    {
        var clock = new ManualClock();
        var network = new SimulatedDatagramNetwork();
        var devices = new SimulatedPairedDevices();
        using IDeviceKey hostKey = KeyOf(24);
        var pending = new List<SecureRawClient>();
        try
        {
            for (int i = 0; i < 16; i++)
            {
                pending.Add(new SecureRawClient(network.Open(Address(2, i + 1)), HostAddress, hostKey.PublicKey, KeyOf(200 + i)));
            }

            IDeviceKey wantedKey = KeyOf(300);
            devices.Put(Entry(wantedKey));
            using var wanted = new SecureRawClient(network.Open(Address(3, 1)), HostAddress, hostKey.PublicKey, wantedKey);
            IDeviceKey otherKey = KeyOf(301);
            devices.Put(Entry(otherKey));
            using var other = new SecureRawClient(network.Open(Address(3, 2)), HostAddress, hostKey.PublicKey, otherKey);
            using var host = new HostHarness(
                HostHarness.Simulated(),
                network: network,
                security: Security(hostKey, devices),
                clock: clock
            );
            Advance(clock, 1);
            foreach (SecureRawClient client in pending)
            {
                client.SendClientHello();
                Assert.True(client.TryReceiveRaw(Generous, out byte[]? hostHello));
                Assert.Equal(SecureType.HostHello, TypeOf(hostHello!));
            }

            wanted.SendClientHello();
            Assert.True(wanted.TryReceiveRaw(Generous, out byte[]? retry));
            Assert.Equal(SecureType.Retry, TypeOf(retry!));
            Assert.Equal(SecureRejection.None, SecureParser.Parse(retry!, out SecureMessage retryMessage));
            byte[] token = retryMessage.Token.ToArray();
            Assert.Equal(32, token.Length);

            other.SendClientHello(token);
            Assert.True(other.TryReceiveRaw(Generous, out byte[]? refusedToken));
            Assert.NotEqual(SecureType.HostHello, TypeOf(refusedToken!));
            Assert.False(
                other.TryReceiveRaw(Quiet, out byte[]? nothing),
                "a token for another address got an answer other than a new Retry"
            );
            Assert.Null(nothing);

            wanted.SendClientHello(token);
            Assert.True(wanted.TryReceiveRaw(Generous, out byte[]? accepted));
            Assert.Equal(SecureType.HostHello, TypeOf(accepted!));
            Assert.Equal(HostHelloResult.Accepted, wanted.Finish(accepted!));
            host.Log.WaitLine(
                l => l.StartsWith($"connection {wanted.ConnectionId:x8} open ", StringComparison.Ordinal),
                Generous
            );

            // Keep 16 handshakes pending while the clock moves on 27.5 s, then present the old token.
            byte[] oldToken = token;
            var waves = new List<SecureRawClient>();
            try
            {
                for (int wave = 0; wave < 5; wave++)
                {
                    Advance(clock, 5.5);
                    Thread.Sleep(100);
                    for (int i = 0; i < 16; i++)
                    {
                        var client = new SecureRawClient(
                            network.Open(Address(10 + wave, i + 1)),
                            HostAddress,
                            hostKey.PublicKey,
                            KeyOf(400 + (wave * 16) + i)
                        );
                        waves.Add(client);
                        client.SendClientHello();
                        Assert.True(client.TryReceiveRaw(Generous, out byte[]? reply));
                        Assert.Equal(SecureType.HostHello, TypeOf(reply!));
                    }
                }

                IDeviceKey staleKey = KeyOf(303);
                devices.Put(Entry(staleKey));
                using var stale = new SecureRawClient(network.Open(Address(4, 1)), HostAddress, hostKey.PublicKey, staleKey);
                stale.SendClientHello(oldToken);
                Assert.True(stale.TryReceiveRaw(Generous, out byte[]? answer));
                Assert.Equal(SecureType.Retry, TypeOf(answer!));
            }
            finally
            {
                foreach (SecureRawClient client in waves)
                {
                    client.Dispose();
                }
            }
        }
        finally
        {
            foreach (SecureRawClient client in pending)
            {
                client.Dispose();
            }
        }
    }

    [Fact]
    public void a21_a_fifth_pending_client_hello_from_one_address_is_dropped()
    {
        var network = new SimulatedDatagramNetwork();
        var devices = new SimulatedPairedDevices();
        using IDeviceKey hostKey = KeyOf(25);
        IDatagramSocket shared = network.Open(ClientA);
        var clients = new List<SecureRawClient>();
        try
        {
            for (int i = 0; i < 5; i++)
            {
                clients.Add(new SecureRawClient(shared, HostAddress, hostKey.PublicKey, KeyOf(500 + i), ownsSocket: false));
            }

            using var host = new HostHarness(HostHarness.Simulated(), network: network, security: Security(hostKey, devices));
            int answered = 0;
            foreach (SecureRawClient client in clients)
            {
                client.SendClientHello();
                if (client.TryReceiveRaw(Quiet, out byte[]? datagram) && TypeOf(datagram!) == SecureType.HostHello)
                {
                    answered++;
                }
            }

            Assert.Equal(4, answered);
            Assert.True(host.Stop(Generous));
            string stop = host.Log.Texts().Last(l => l.StartsWith("endpoint stop ", StringComparison.Ordinal));
            Assert.Equal(1, Counter(stop, "handshakesDropped"));
        }
        finally
        {
            foreach (SecureRawClient client in clients)
            {
                client.Dispose();
            }

            shared.Dispose();
        }
    }

    // ---- A24 ---------------------------------------------------------------------------------------------------

    public static TheoryData<Channel> Channels => [.. Enum.GetValues<Channel>()];

    [Fact]
    public void a24_entry_points_hold_every_type_a_client_sends_exactly_once()
    {
        Assert.Equal(
            new[] { MessageType.Hello, MessageType.Keepalive, MessageType.Probe, MessageType.Bye }.Order(),
            MessageRouter.EntryPoints.Keys.Order()
        );
        Assert.Equal(Channel.Video, MessageRouter.EntryPoints[MessageType.Hello]);
        Assert.Equal(Channel.Control, MessageRouter.EntryPoints[MessageType.Keepalive]);
        Assert.Equal(Channel.Control, MessageRouter.EntryPoints[MessageType.Probe]);
        Assert.Equal(Channel.Control, MessageRouter.EntryPoints[MessageType.Bye]);
        foreach (MessageType type in Enum.GetValues<MessageType>())
        {
            int places = (MessageRouter.EntryPoints.ContainsKey(type) ? 1 : 0) + MessageRouter.HostSent.Count(t => t == type);
            Assert.True(places == 1, $"{type} is in {places} of EntryPoints and HostSent");
        }

        Assert.Equal(new[] { Channel.Control, Channel.Video }, MessageRouter.EntryPoints.Values.Distinct().Order());
        foreach (
            Channel unused in new[]
            {
                Channel.Audio,
                Channel.Input,
                Channel.Clipboard,
                Channel.Files,
                Channel.Terminal,
                Channel.Power,
            }
        )
        {
            Assert.DoesNotContain(unused, MessageRouter.EntryPoints.Values);
        }
    }

    [Theory]
    [MemberData(nameof(Channels))]
    public void a24_a_decision_point_refusing_only_one_channel_refuses_every_entry_point_of_it_without_running_its_handler(
        Channel refused
    )
    {
        DeviceId device = DeviceId.FromHash(new byte[32]);
        var policy = new PolicyDecisionPoint((_, channel) => channel != refused, [device]);
        var router = new MessageRouter(policy);
        var ran = new List<MessageType>();
        foreach (MessageType type in MessageRouter.EntryPoints.Keys)
        {
            router.Register(type, (in SkeletonMessage message, HostConnection _) => ran.Add(message.Type));
        }

        using var connection = new HostConnection(device);
        foreach ((MessageType type, Channel mapped) in MessageRouter.EntryPoints)
        {
            ran.Clear();

            RouteOutcome outcome = router.Route(new SkeletonMessage { Type = type }, connection, out Channel channel);

            Assert.Equal(mapped, channel);
            if (mapped == refused)
            {
                Assert.NotEqual(RouteOutcome.Handled, outcome);
                Assert.Empty(ran);
            }
            else
            {
                Assert.Equal(RouteOutcome.Handled, outcome);
                Assert.Equal([type], ran);
            }
        }

        if (!MessageRouter.EntryPoints.Values.Contains(refused))
        {
            Assert.Equal(Decision.Denied, policy.Authorize(device, refused));
        }
    }

    // ---- A34 ---------------------------------------------------------------------------------------------------

    [Fact]
    public void a34_a_handshake_refused_dropped_once_is_sent_again_for_the_clients_repeated_client_finish()
    {
        var network = new SimulatedDatagramNetwork();
        var devices = new SimulatedPairedDevices();
        using IDeviceKey hostKey = KeyOf(26);
        IDeviceKey stranger = KeyOf(27);
        int dropped = 0;
        network.Drop(
            HostHarness.HostAddress,
            ClientA,
            (datagram, _) =>
                SecureParser.Parse(datagram, out SecureMessage m) == SecureRejection.None
                && m.Type == SecureType.HandshakeRefused
                && Interlocked.Increment(ref dropped) == 1
        );
        using var client = new SecureRawClient(network.Open(ClientA), HostAddress, hostKey.PublicKey, stranger);
        using var host = new HostHarness(HostHarness.Simulated(), network: network, security: Security(hostKey, devices));
        Assert.Equal(HostHelloResult.Accepted, client.Handshake(Generous));
        host.Log.WaitLine(l => l.StartsWith("handshake refused ", StringComparison.Ordinal), Generous);
        Assert.False(client.TryReceiveRaw(Quiet, out _));
        Assert.Equal(1, Volatile.Read(ref dropped));

        client.SendRaw(client.ClientFinish!);

        Assert.True(client.TryReceiveRaw(Generous, out byte[]? refused));
        Assert.Equal(SecureType.HandshakeRefused, TypeOf(refused!));
        Assert.True(client.OpenRefused(refused!, out byte reason));
        Assert.Equal(1, reason);
    }

    [Fact]
    public void a34_a_pair_done_dropped_after_the_window_closed_is_sent_again_for_the_clients_repeated_pair_confirm()
    {
        var network = new SimulatedDatagramNetwork();
        var devices = new SimulatedPairedDevices();
        int dropped = 0;
        network.Drop(
            HostHarness.HostAddress,
            ClientA,
            (datagram, _) =>
                SecureParser.Parse(datagram, out SecureMessage m) == SecureRejection.None
                && m.Type == SecureType.PairDone
                && Interlocked.Increment(ref dropped) == 1
        );
        using var host = new HostHarness(HostHarness.Simulated(), network: network, security: Security(KeyOf(28), devices));
        Window window = OpenWindow(host, true);
        using IDeviceKey clientKey = KeyOf(29);
        using var pairer = new RawPairer(network, ClientA, clientKey);
        pairer.ToReveal();

        byte[] confirm = pairer.Confirm();

        Assert.Equal(PairingOutcome.Paired, window.WaitOutcome(Generous));
        Assert.Null(pairer.Expect(SecureType.PairDone, Quiet));
        Assert.Single(devices.Entries);
        pairer.Send(confirm);
        byte[]? done = pairer.Expect(SecureType.PairDone, Generous);
        Assert.NotNull(done);
        Assert.Equal(PairStep.Done, pairer.Initiator.OnDone(done, out PairedPeer? host2));
        Assert.NotNull(host2);
        Assert.Single(devices.Entries);
        Assert.Equal(clientKey.Id, devices.Entries[0].Id);
    }

    // ---- A35 ---------------------------------------------------------------------------------------------------

    private static PairedListFile UnwritableList(string directory, params IDeviceKey[] paired)
    {
        KeyStoreResult opened = PairedListFile.Open(
            directory,
            "paired-devices.json",
            "agent.lock",
            null,
            out PairedListFile? list
        );
        Assert.Equal(KeyStoreStatus.Ok, opened.Status);
        foreach (IDeviceKey key in paired)
        {
            Assert.Equal(KeyStoreStatus.Ok, list!.Put(Entry(key)).Status);
        }

        string path = Path.Combine(directory, "paired-devices.json");
        File.Delete(path);
        Directory.CreateDirectory(path);
        return list!;
    }

    [Fact]
    public void a35_with_a_directory_in_place_of_the_list_a_pairing_ends_with_pair_refused_4_and_adds_nothing()
    {
        string root = Directory.CreateTempSubdirectory("doment-a35-").FullName;
        try
        {
            using IDeviceKey existing = KeyOf(30);
            PairedListFile list = UnwritableList(root, existing);
            var network = new SimulatedDatagramNetwork();
            using var host = new HostHarness(HostHarness.Simulated(), network: network, security: Security(KeyOf(31), list));
            Window window = OpenWindow(host, true);
            using IDeviceKey clientKey = KeyOf(32);
            using var pairer = new RawPairer(network, ClientA, clientKey);
            pairer.ToReveal();

            pairer.Confirm();

            byte[]? refused = pairer.Expect(SecureType.PairRefused, Generous);
            Assert.NotNull(refused);
            Assert.Equal(4, ReasonOf(refused));
            Assert.Equal(PairingOutcome.ListNotWritten, window.WaitOutcome(Generous));
            Assert.Equal([existing.Id], list.Entries.Select(e => e.Id));
            Assert.Null(pairer.Expect(SecureType.PairDone, Quiet));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void a35_with_a_directory_in_place_of_the_list_a_revoke_still_ends_the_sessions_refuses_the_next_handshake_and_names_the_file()
    {
        string root = Directory.CreateTempSubdirectory("doment-a35-").FullName;
        try
        {
            using IDeviceKey hostKey = KeyOf(33);
            IDeviceKey clientKey = KeyOf(34);
            PairedListFile list = UnwritableList(root, clientKey);
            var network = new SimulatedDatagramNetwork();
            using var host = new HostHarness(HostHarness.Simulated(), network: network, security: Security(hostKey, list));
            using var client = new SecureRawClient(network.Open(ClientA), HostAddress, hostKey.PublicKey, clientKey);
            Assert.Equal(HostHelloResult.Accepted, client.Handshake(Generous));
            host.Log.WaitLine(
                l => l.StartsWith($"connection {client.ConnectionId:x8} open ", StringComparison.Ordinal),
                Generous
            );
            var hello = new byte[SkeletonLimits.MaxDatagram];
            client.Send(hello.AsSpan(0, SkeletonWriter.WriteHello(hello, 5, new StreamParameters(600, 60, 64, 64))));
            var plaintext = new byte[SecureLimits.MaxDatagram];
            while (true)
            {
                Assert.True(client.TryReceive(plaintext, Generous, out int length));
                if (
                    SkeletonParser.Parse(plaintext.AsSpan(0, length), out SkeletonMessage message) == Rejection.None
                    && message.Type == MessageType.Accept
                )
                {
                    break;
                }
            }

            RevokeReply? reply = null;
            host.Endpoint.Requests.Revoke(clientKey.Id.Full, r => reply = r);
            WaitFor(() => reply is not null, "the revoke reply");

            Assert.Equal(RevokeOutcome.ListNotWritten, reply!.Outcome);
            Assert.Equal(1, reply.Sessions);
            Assert.EndsWith("paired-devices.json", reply.Path, StringComparison.Ordinal);
            Assert.False(string.IsNullOrEmpty(reply.Cause));
            string close = CloseLine(host, client.ConnectionId);
            Assert.EndsWith(" end revoked", close, StringComparison.Ordinal);

            using var again = new SecureRawClient(network.Open(ClientB), HostAddress, hostKey.PublicKey, clientKey);
            Assert.Equal(HostHelloResult.Accepted, again.Handshake(Generous));
            byte[]? refused = null;
            var watch = Stopwatch.StartNew();
            while (
                refused is null && watch.Elapsed < Generous && again.TryReceiveRaw(Generous - watch.Elapsed, out byte[]? datagram)
            )
            {
                if (TypeOf(datagram!) == SecureType.HandshakeRefused)
                {
                    refused = datagram;
                }
            }

            Assert.NotNull(refused);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // ---- A39 ---------------------------------------------------------------------------------------------------

    [Fact]
    public void a39_replaying_every_datagram_of_a_captured_session_opens_nothing_while_live_or_after_it_closed()
    {
        var network = new SimulatedDatagramNetwork();
        var devices = new SimulatedPairedDevices();
        using IDeviceKey hostKey = KeyOf(35);
        IDeviceKey clientKey = KeyOf(36);
        devices.Put(Entry(clientKey));
        using var client = new SecureRawClient(network.Open(ClientA), HostAddress, hostKey.PublicKey, clientKey);
        using IDatagramSocket other = network.Open(ClientB);
        using var host = new HostHarness(HostHarness.Simulated(), network: network, security: Security(hostKey, devices));
        Assert.Equal(HostHelloResult.Accepted, client.Handshake(Generous));

        Streamed streamed = Stream(
            client,
            0x0a0b0c0d,
            new StreamParameters(60, 60, 64, 64),
            () =>
            {
                foreach (byte[] datagram in client.Sent.ToArray())
                {
                    client.SendRaw(datagram);
                    other.Send(datagram, HostAddress);
                }
            }
        );

        Assert.Equal(EndReason.Done, streamed.End);
        CloseLine(host, client.ConnectionId);
        Assert.Equal(1, host.LinksCreated);
        Assert.Single(
            host.Log.Texts(),
            l => l.StartsWith("connection ", StringComparison.Ordinal) && l.Contains(" open ", StringComparison.Ordinal)
        );
        Assert.Single(
            host.Log.Texts(),
            l => l.StartsWith("session ", StringComparison.Ordinal) && l.Contains(" open ", StringComparison.Ordinal)
        );

        byte[][] captured = [.. client.Sent];
        while (client.TryReceiveRaw(TimeSpan.FromMilliseconds(100), out _)) { }

        client.Received.Clear();
        foreach (byte[] datagram in captured)
        {
            client.SendRaw(datagram);
            other.Send(datagram, HostAddress);
        }

        var otherBuffer = new byte[2048];
        var otherFrom = new System.Net.SocketAddress(System.Net.Sockets.AddressFamily.InterNetwork);
        var heardByOther = new List<byte[]>();
        while (other.TryReceive(otherBuffer, otherFrom, Quiet, out int length))
        {
            heardByOther.Add(otherBuffer.AsSpan(0, length).ToArray());
        }

        while (client.TryReceiveRaw(Quiet, out _)) { }

        Assert.DoesNotContain(client.Received, d => TypeOf(d) == SecureType.Sealed);
        Assert.DoesNotContain(heardByOther, d => TypeOf(d) == SecureType.Sealed);
        Assert.Equal(1, host.LinksCreated);
        Assert.Single(
            host.Log.Texts(),
            l => l.StartsWith("connection ", StringComparison.Ordinal) && l.Contains(" open ", StringComparison.Ordinal)
        );
        Assert.Single(
            host.Log.Texts(),
            l => l.StartsWith("session ", StringComparison.Ordinal) && l.Contains(" open ", StringComparison.Ordinal)
        );
    }

    // ---- A19 ---------------------------------------------------------------------------------------------------

    [Fact]
    public void a19_the_hosts_sender_and_receive_threads_allocate_nothing_at_steady_state_with_sealing_in_place()
    {
        var socket = UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0));
        SocketAddress hostAddress = socket.LocalAddress;
        using IDeviceKey hostKey = KeyOf(37);
        IDeviceKey clientKey = KeyOf(38);
        var devices = new SimulatedPairedDevices();
        devices.Put(Entry(clientKey));
        using var client = new SecureRawClient(
            UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0)),
            hostAddress,
            hostKey.PublicKey,
            clientKey
        );
        using var host = new HostHarness(HostHarness.Simulated(), socket, security: Security(hostKey, devices));
        Assert.Equal(HostHelloResult.Accepted, client.Handshake(Generous));

        Streamed streamed = Stream(client, 7, new StreamParameters(1500, 120, 64, 64));

        Assert.Equal(EndReason.Done, streamed.End);
        Assert.Equal(0L, host.Endpoint.SenderSteadyAllocatedBytes);
        Assert.Equal(0L, host.Endpoint.ReceiveSteadyAllocatedBytes);
    }
}
