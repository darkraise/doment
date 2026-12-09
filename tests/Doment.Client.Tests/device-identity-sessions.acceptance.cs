using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using Doment.Core;
using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Core.TestStream;
using Doment.Core.Transport;
using Doment.Host;
using Doment.Protocol.Control;
using Doment.Protocol.Media;
using Doment.Protocol.Secure;
using Doment.Simulation;
using Doment.Worker;

namespace Doment.Client.Tests;

/// <summary>
/// Acceptance tests of the device-identity-sessions spec for the client (A4, A13, A14, A15, A19, A20, A25, A34, A41,
/// A42). A real <c>HostEndpoint</c> or a raw host plays the other side over <c>SimulatedDatagramNetwork</c>;
/// expectations are the literal values of sections 5, 6, 8 and 11 of the spec.
/// </summary>
[Collection(ClientGroup.Name)]
[UnsupportedOSPlatform("windows")]
public sealed class DeviceIdentitySessionsClientAcceptance
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(15);
    private static readonly IPEndPoint HostAddress = new(IPAddress.Parse("10.0.0.1"), 7000);
    private static readonly IPEndPoint ClientAddress = new(IPAddress.Parse("10.0.0.2"), 40000);
    private static readonly StreamParameters Short = new(30, 60, 64, 64);

    private static SimulatedKeyStore StoreOf(int seed) => new(seed);

    private static IDeviceKey Open(SimulatedKeyStore store)
    {
        Assert.Equal(KeyStoreStatus.Ok, store.Open(out IDeviceKey? key).Status);
        return key!;
    }

    private static SecureType? TypeOf(byte[] datagram) =>
        SecureParser.Parse(datagram, out SecureMessage message) == SecureRejection.None ? message.Type : null;

    private sealed class SplitKey(IDeviceKey advertised, IDeviceKey signer) : IDeviceKey
    {
        public DeviceId Id => advertised.Id;

        public ReadOnlyMemory<byte> PublicKey => advertised.PublicKey;

        public KeyStoreStatus Sign(ReadOnlySpan<byte> content, Span<byte> signature) => signer.Sign(content, signature);

        public void Dispose() { }
    }

    private sealed class Observer(HostRequests requests, bool accept) : IPairingObserver
    {
        private readonly Lock _gate = new();
        private readonly List<PairingOutcome> _outcomes = [];

        public volatile bool IsOpen;

        public void Waiting(int seconds) => IsOpen = true;

        public void Request(PairedPeer peer, int code) => requests.AnswerPairing(this, accept);

        public void Result(PairingOutcome outcome, string? path, string? cause)
        {
            lock (_gate)
            {
                _outcomes.Add(outcome);
            }
        }

        public PairingOutcome WaitOutcome()
        {
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < Generous)
            {
                lock (_gate)
                {
                    if (_outcomes.Count > 0)
                    {
                        return _outcomes[0];
                    }
                }

                Thread.Sleep(5);
            }

            Assert.Fail("the pairing window reported no outcome");
            return default;
        }
    }

    // A real HostEndpoint on its own thread, with every datagram either way recorded and optional drop rules.
    private sealed class World : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Thread _thread;
        private readonly Lock _gate = new();
        private readonly List<byte[]> _toHost = [];
        private readonly List<byte[]> _toClient = [];
        private int _links;

        public World(
            bool paired = true,
            Func<DeviceId, Channel, bool>? capabilities = null,
            int hostSeed = 1,
            int clientSeed = 2,
            IPEndPoint? hostAddress = null,
            SimulatedDatagramNetwork? network = null
        )
        {
            Network = network ?? new SimulatedDatagramNetwork();
            HostAddress = hostAddress ?? DeviceIdentitySessionsClientAcceptance.HostAddress;
            HostStore = StoreOf(hostSeed);
            ClientStore = StoreOf(clientSeed);
            HostKey = Open(HostStore);
            ClientKey = Open(ClientStore);
            if (paired)
            {
                Devices.Put(
                    new PairedEntry(ClientKey.Id, "client", ClientKey.PublicKey.ToArray(), DateTimeOffset.UnixEpoch, null)
                );
            }

            Network.Drop(
                ClientAddress,
                HostAddress,
                (datagram, _) =>
                {
                    byte[] copy = datagram.ToArray();
                    lock (_gate)
                    {
                        _toHost.Add(copy);
                    }

                    return DropToHost?.Invoke(copy) ?? false;
                }
            );
            Network.Drop(
                HostAddress,
                ClientAddress,
                (datagram, _) =>
                {
                    byte[] copy = datagram.ToArray();
                    lock (_gate)
                    {
                        _toClient.Add(copy);
                    }

                    return DropToClient?.Invoke(copy) ?? false;
                }
            );
            Endpoint = new HostEndpoint(
                Network.Open(HostAddress),
                () =>
                {
                    Interlocked.Increment(ref _links);
                    var screen = new SimulatedScreen(SystemClock.Instance);
                    return new InProcessWorkerLink(
                        () => new SimulatedCapture(screen),
                        () => new SimulatedEncoder(screen.Clock, TimeSpan.Zero),
                        screen.Clock
                    );
                },
                SystemClock.Instance,
                Log,
                new HostSecurity(HostKey, DeviceName.FromText("host"), Devices, capabilities)
            );
            _thread = new Thread(() => Endpoint.Run(_stop.Token)) { IsBackground = true };
            _thread.Start();
        }

        public SimulatedDatagramNetwork Network { get; }

        public IPEndPoint HostAddress { get; }

        public SimulatedKeyStore HostStore { get; }

        public SimulatedKeyStore ClientStore { get; }

        public IDeviceKey HostKey { get; }

        public IDeviceKey ClientKey { get; }

        public SimulatedPairedDevices Devices { get; } = new();

        public LockedLog Log { get; } = new();

        public HostEndpoint Endpoint { get; }

        public int LinksCreated => Volatile.Read(ref _links);

        public Func<byte[], bool>? DropToHost { get; set; }

        public Func<byte[], bool>? DropToClient { get; set; }

        public List<byte[]> ToHost()
        {
            lock (_gate)
            {
                return [.. _toHost];
            }
        }

        public List<byte[]> ToClient()
        {
            lock (_gate)
            {
                return [.. _toClient];
            }
        }

        public ClientSecurity PinnedClient() => new(ClientKey, HostKey.PublicKey);

        public Observer OpenWindow(bool accept)
        {
            var observer = new Observer(Endpoint.Requests, accept);
            Endpoint.Requests.OpenPairing(TimeSpan.FromSeconds(120), observer);
            var watch = Stopwatch.StartNew();
            while (!observer.IsOpen)
            {
                Assert.True(watch.Elapsed < Generous, "the pairing window did not open");
                Thread.Sleep(5);
            }

            return observer;
        }

        public ClientResult Connect(
            StreamParameters parameters,
            ClientSecurity? security = null,
            IPEndPoint? clientAddress = null,
            CancellationToken interrupt = default
        )
        {
            using IDatagramSocket socket = Network.Open(clientAddress ?? ClientAddress);
            var media = new SimulatedMedia(parameters);
            var session = new ClientSession(
                socket,
                HostAddress,
                parameters,
                new VerifyingSink(SinkChecks.Integrity),
                media.Decoder,
                media.Presenter,
                media.Options,
                SystemClock.Instance,
                TimeSpan.FromSeconds(30),
                security ?? PinnedClient()
            );
            return session.Run(interrupt);
        }

        public PairingClientResult Pair(
            Func<PairedPeer, int, bool> confirm,
            IPEndPoint? clientAddress = null,
            IDeviceKey? key = null,
            CancellationToken interrupt = default
        )
        {
            using IDatagramSocket socket = Network.Open(clientAddress ?? ClientAddress);
            var client = new PairingClient(
                socket,
                HostAddress,
                key ?? ClientKey,
                DeviceName.FromText("client"),
                SystemClock.Instance
            );
            return client.Run(confirm, interrupt);
        }

        public void Dispose()
        {
            _stop.Cancel();
            _thread.Join(TimeSpan.FromSeconds(10));
            _stop.Dispose();
            Log.Dispose();
        }
    }

    private static void WaitLog(World world, Func<string, bool> match, string what)
    {
        var watch = Stopwatch.StartNew();
        while (!world.Log.Lines().Any(match))
        {
            Assert.True(watch.Elapsed < Generous, "no log line for " + what + " in:\n" + string.Join('\n', world.Log.Lines()));
            Thread.Sleep(10);
        }
    }

    // ---- A13 ---------------------------------------------------------------------------------------------------

    [Fact]
    public void a13_every_datagram_after_a_paired_client_connects_is_a_handshake_or_sealed_datagram()
    {
        using var world = new World();

        ClientResult result = world.Connect(Short);

        Assert.Equal(0, result.ExitCode);
        Assert.True(result.Accepted);
        List<byte[]> toHost = world.ToHost();
        List<byte[]> toClient = world.ToClient();
        Assert.Contains(toHost, d => TypeOf(d) == SecureType.ClientHello);
        Assert.Contains(toHost, d => TypeOf(d) == SecureType.ClientFinish);
        Assert.Contains(toClient, d => TypeOf(d) == SecureType.HostHello);
        Assert.Contains(toHost, d => TypeOf(d) == SecureType.Sealed);
        Assert.Contains(toClient, d => TypeOf(d) == SecureType.Sealed);
        SecureType?[] allowed = [SecureType.ClientHello, SecureType.HostHello, SecureType.ClientFinish, SecureType.Sealed];
        foreach (byte[] datagram in toHost.Concat(toClient))
        {
            Assert.Contains(TypeOf(datagram), allowed);
            Assert.NotEqual(MediaRejection.None, MediaParser.Parse(datagram, out _));
        }
    }

    // ---- A14 ---------------------------------------------------------------------------------------------------

    [Fact]
    public void a14_an_unpinned_host_ends_with_exit_7_naming_the_received_key_and_no_datagram_follows_the_host_hello()
    {
        using var world = new World();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        ClientResult result = world.Connect(Short, new ClientSecurity(world.ClientKey, default));

        Assert.Equal(7, result.ExitCode);
        Assert.Equal(world.HostKey.Id.Display, result.UntrustedKey);
        Thread.Sleep(500);
        Assert.NotEmpty(world.ToHost());
        Assert.All(world.ToHost(), d => Assert.Equal(SecureType.ClientHello, TypeOf(d)));
        Assert.Contains(world.ToClient(), d => TypeOf(d) == SecureType.HostHello);
    }

    [Fact]
    public void a14_a_second_host_answering_on_the_first_hosts_address_is_refused_and_pinning_the_second_succeeds()
    {
        using var world = new World(hostSeed: 7);
        using IDeviceKey firstHost = Open(StoreOf(8));

        ClientResult wrong = world.Connect(Short, new ClientSecurity(world.ClientKey, firstHost.PublicKey));

        Assert.Equal(7, wrong.ExitCode);
        Assert.Equal(world.HostKey.Id.Display, wrong.UntrustedKey);
        Thread.Sleep(500);
        Assert.All(world.ToHost(), d => Assert.Equal(SecureType.ClientHello, TypeOf(d)));

        ClientResult right = world.Connect(Short, new ClientSecurity(world.ClientKey, world.HostKey.PublicKey));

        Assert.Equal(0, right.ExitCode);
        Assert.True(right.Accepted);
    }

    [Fact]
    public void a14_a_host_hello_whose_signature_does_not_verify_ends_with_exit_7_and_no_client_finish_is_sent()
    {
        using var scene = new SecureScene(Short);
        using IDeviceKey impostor = Open(StoreOf(9));
        byte[] hello = scene.Host.Expect(SecureType.ClientHello);
        scene.Host.Start(hello, new SplitKey(scene.Host.Key, impostor));

        ClientResult result = scene.Finish();

        Assert.Equal(7, result.ExitCode);
        Assert.Equal(scene.Host.Key.Id.Display, result.UntrustedKey);
        Thread.Sleep(500);
        Assert.Equal(0, scene.Host.Count(SecureType.ClientFinish));
        Assert.Equal(0, scene.Host.Count(SecureType.Sealed));
    }

    // ---- A15 ---------------------------------------------------------------------------------------------------

    [Fact]
    public void a15_a_client_unknown_to_the_host_exits_8_without_receiving_a_frame()
    {
        using var world = new World(paired: false);

        ClientResult result = world.Connect(Short);

        Assert.Equal(8, result.ExitCode);
        Assert.False(result.Accepted);
        Assert.Equal(0, result.Complete);
        Assert.Equal(0, result.Incomplete);
        Assert.Equal(0, world.LinksCreated);
        Assert.Contains(world.ToClient(), d => TypeOf(d) == SecureType.HandshakeRefused);
        Assert.DoesNotContain(world.ToClient(), d => TypeOf(d) == SecureType.Sealed);
    }

    [Fact]
    public void a15_a_revoked_client_exits_8_without_receiving_a_frame()
    {
        using var world = new World();
        RevokeReply? reply = null;
        world.Endpoint.Requests.Revoke(world.ClientKey.Id.Full, r => reply = r);
        var watch = Stopwatch.StartNew();
        while (reply is null)
        {
            Assert.True(watch.Elapsed < Generous);
            Thread.Sleep(5);
        }

        ClientResult result = world.Connect(Short);

        Assert.Equal(8, result.ExitCode);
        Assert.Equal(0, result.Complete);
        Assert.DoesNotContain(world.ToClient(), d => TypeOf(d) == SecureType.Sealed);
    }

    // ---- A20 (client) ------------------------------------------------------------------------------------------

    [Fact]
    public void a20_the_client_resends_a_byte_identical_client_finish()
    {
        using var scene = new SecureScene(Short);
        scene.Host.Start(scene.Host.Expect(SecureType.ClientHello));

        byte[] third = scene.Host.Expect(SecureType.ClientFinish, nth: 4);

        List<byte[]> finishes = [.. scene.Host.Received().Where(d => TypeOf(d) == SecureType.ClientFinish)];
        Assert.True(finishes.Count >= 4);
        Assert.All(finishes, f => Assert.Equal(third, f));
        Assert.Single(finishes.Distinct(new ByteComparer()));
        Assert.True(scene.Host.Count(SecureType.Sealed) >= 2);
    }

    private sealed class ByteComparer : IEqualityComparer<byte[]>
    {
        public bool Equals(byte[]? x, byte[]? y) => x!.AsSpan().SequenceEqual(y);

        public int GetHashCode(byte[] obj) => obj.Length;
    }

    [Fact]
    public void a20_the_client_resends_a_byte_identical_pair_confirm()
    {
        using var world = new World(paired: false);
        int dropped = 0;
        world.DropToClient = d => TypeOf(d) == SecureType.PairDone && Interlocked.Increment(ref dropped) <= 3;
        Observer window = world.OpenWindow(accept: true);

        PairingClientResult result = world.Pair((_, _) => true);

        Assert.Equal(PairingClientOutcome.Paired, result.Outcome);
        Assert.Equal(PairingOutcome.Paired, window.WaitOutcome());
        List<byte[]> confirms = [.. world.ToHost().Where(d => TypeOf(d) == SecureType.PairConfirm)];
        Assert.True(confirms.Count >= 4, $"only {confirms.Count} PairConfirm datagrams were sent");
        Assert.Single(confirms.Distinct(new ByteComparer()));
    }

    // ---- A25 ---------------------------------------------------------------------------------------------------

    [Fact]
    public void a25_a_host_refusing_video_answers_hello_with_denied_runs_no_handler_sends_no_frame_and_the_client_exits_8()
    {
        using var world = new World(capabilities: (_, channel) => channel != Channel.Video);

        ClientResult result = world.Connect(Short);

        Assert.Equal(8, result.ExitCode);
        Assert.False(result.Accepted);
        Assert.Equal(0, result.Complete);
        Assert.Equal(0, result.Incomplete);
        Assert.Equal(0, world.LinksCreated);
        Assert.DoesNotContain(world.Log.Lines(), l => l.StartsWith("session ", StringComparison.Ordinal));
        WaitLog(
            world,
            l => l.Contains(" close ", StringComparison.Ordinal) && l.StartsWith("connection ", StringComparison.Ordinal),
            "the connection close"
        );
        string close = world
            .Log.Lines()
            .First(l => l.StartsWith("connection ", StringComparison.Ordinal) && l.Contains(" close ", StringComparison.Ordinal));
        Assert.Contains(" denied 1 ", close, StringComparison.Ordinal);
    }

    // ---- A34 ---------------------------------------------------------------------------------------------------

    [Fact]
    public void a34_a_handshake_refused_dropped_once_still_ends_the_client_with_exit_8_not_4()
    {
        using var world = new World(paired: false);
        int dropped = 0;
        world.DropToClient = d => TypeOf(d) == SecureType.HandshakeRefused && Interlocked.Increment(ref dropped) == 1;

        ClientResult result = world.Connect(Short);

        Assert.Equal(8, result.ExitCode);
        Assert.True(Volatile.Read(ref dropped) >= 2);
        Assert.Contains(world.ToHost(), d => TypeOf(d) == SecureType.ClientFinish);
    }

    [Fact]
    public void a34_a_pair_done_dropped_after_the_window_closed_is_sent_again_and_both_sides_end_paired()
    {
        using var world = new World(paired: false);
        int dropped = 0;
        world.DropToClient = d => TypeOf(d) == SecureType.PairDone && Interlocked.Increment(ref dropped) == 1;
        Observer window = world.OpenWindow(accept: true);

        PairingClientResult result = world.Pair((_, _) => true);

        Assert.Equal(PairingClientOutcome.Paired, result.Outcome);
        Assert.Equal(world.HostKey.Id, result.Host!.Id);
        Assert.Equal(PairingOutcome.Paired, window.WaitOutcome());
        Assert.Equal([world.ClientKey.Id], world.Devices.Entries.Select(e => e.Id));
        Assert.True(Volatile.Read(ref dropped) >= 1);
        Assert.True(world.ToClient().Count(d => TypeOf(d) == SecureType.PairDone) >= 2);
    }

    // ---- A41 ---------------------------------------------------------------------------------------------------

    private sealed class Scene : IDisposable
    {
        private static readonly IPEndPoint RawHostAddress = new(IPAddress.Parse("10.0.0.9"), 7000);
        private readonly IDatagramSocket _clientSocket;
        private readonly CancellationTokenSource _interrupt = new();
        private readonly Thread _thread;
        private ClientResult? _result;

        public Scene()
        {
            IDeviceKey hostKey = Open(StoreOf(40));
            IDeviceKey clientKey = Open(StoreOf(41));
            Host = new SecureRawHost(Network.Open(RawHostAddress), ClientAddress.Serialize(), hostKey);
            _clientSocket = Network.Open(ClientAddress);
            var media = new SimulatedMedia(Short);
            var session = new ClientSession(
                _clientSocket,
                RawHostAddress,
                Short,
                new VerifyingSink(SinkChecks.Integrity),
                media.Decoder,
                media.Presenter,
                media.Options,
                SystemClock.Instance,
                TimeSpan.FromSeconds(30),
                new ClientSecurity(clientKey, hostKey.PublicKey)
            );
            _thread = new Thread(() => Volatile.Write(ref _result, session.Run(_interrupt.Token))) { IsBackground = true };
            _thread.Start();
        }

        public SimulatedDatagramNetwork Network { get; } = new();

        public SecureRawHost Host { get; }

        public bool Ended => !_thread.IsAlive;

        public ClientResult Finish()
        {
            Assert.True(_thread.Join(Generous), "the client session did not end");
            return Volatile.Read(ref _result)!;
        }

        public void Dispose()
        {
            _interrupt.Cancel();
            _thread.Join(Generous);
            _interrupt.Dispose();
            _clientSocket.Dispose();
            Host.Dispose();
        }
    }

    [Fact]
    public void a41_an_injected_hello_refused_does_not_end_the_client_while_the_host_answers()
    {
        using var scene = new Scene();
        scene.Host.Expect(SecureType.ClientHello);
        scene.Host.HelloRefused();
        scene.Host.HelloRefused();
        Thread.Sleep(1200);

        Assert.False(scene.Ended, "an unauthenticated HelloRefused ended the connection");

        scene.Host.Start(scene.Host.Expect(SecureType.ClientHello, nth: 4));
        byte[] finish = scene.Host.Expect(SecureType.ClientFinish);
        scene.Host.Finish(finish);
        Assert.False(scene.Ended);
    }

    [Fact]
    public void a41_with_no_host_hello_connect_exits_4_after_25_client_hellos_with_no_common_suite()
    {
        using var scene = new Scene();
        scene.Host.RefuseHellos = true;

        ClientResult result = scene.Finish();

        Assert.Equal(4, result.ExitCode);
        Assert.True(result.NoCommonSuite);
        Assert.False(result.Accepted);
        Thread.Sleep(300);
        Assert.Equal(25, scene.Host.Count(SecureType.ClientHello));
    }

    // ---- A42 ---------------------------------------------------------------------------------------------------

    [Fact]
    public void a42_pairing_with_nothing_answering_ends_no_answer_after_5_seconds()
    {
        using var world = new World(hostAddress: new IPEndPoint(IPAddress.Parse("10.0.0.77"), 7000));
        using IDatagramSocket socket = world.Network.Open(ClientAddress);
        using IDeviceKey key = Open(StoreOf(60));
        var client = new PairingClient(
            socket,
            new IPEndPoint(IPAddress.Parse("10.0.0.88"), 7000),
            key,
            DeviceName.FromText("client"),
            SystemClock.Instance
        );
        var watch = Stopwatch.StartNew();

        PairingClientResult result = client.Run((_, _) => true, CancellationToken.None);

        Assert.Equal(PairingClientOutcome.NoAnswer, result.Outcome);
        Assert.InRange(watch.Elapsed.TotalSeconds, 4.8, 8.0);
    }

    [Fact]
    public void a42_pairing_with_no_window_open_ends_not_accepting()
    {
        using var world = new World(paired: false);

        PairingClientResult result = world.Pair((_, _) => true);

        Assert.Equal(PairingClientOutcome.NotAccepting, result.Outcome);
        Assert.Empty(world.Devices.Entries);
    }

    [Fact]
    public void a42_pairing_while_another_pairing_is_bound_ends_busy()
    {
        using var world = new World(paired: false);
        Observer window = world.OpenWindow(accept: true);
        using var release = new ManualResetEventSlim();
        using var asked = new ManualResetEventSlim();
        PairingClientResult? first = null;
        var thread = new Thread(() =>
            first = world.Pair(
                (_, _) =>
                {
                    asked.Set();
                    return release.Wait(Generous);
                },
                clientAddress: new IPEndPoint(IPAddress.Parse("10.0.0.3"), 40000),
                key: Open(StoreOf(61))
            )
        )
        {
            IsBackground = true,
        };
        thread.Start();
        Assert.True(asked.Wait(Generous));

        PairingClientResult second = world.Pair((_, _) => true, key: Open(StoreOf(62)));

        Assert.Equal(PairingClientOutcome.Busy, second.Outcome);
        release.Set();
        Assert.True(thread.Join(Generous));
        Assert.Equal(PairingClientOutcome.Paired, first!.Outcome);
        Assert.Equal(PairingOutcome.Paired, window.WaitOutcome());
    }

    // ---- A19 ---------------------------------------------------------------------------------------------------

    [Fact]
    public void a19_the_clients_main_receive_and_present_threads_allocate_nothing_at_steady_state_with_sealing_in_place()
    {
        using IDeviceKey hostKey = Open(StoreOf(70));
        using IDeviceKey clientKey = Open(StoreOf(71));
        var devices = new SimulatedPairedDevices();
        devices.Put(new PairedEntry(clientKey.Id, "client", clientKey.PublicKey.ToArray(), DateTimeOffset.UnixEpoch, null));
        using UdpDatagramSocket hostSocket = UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0));
        SocketAddress hostAddress = hostSocket.LocalAddress;
        using var stop = new CancellationTokenSource();
        var endpoint = new HostEndpoint(
            hostSocket,
            () =>
            {
                var screen = new SimulatedScreen(SystemClock.Instance);
                return new InProcessWorkerLink(
                    () => new SimulatedCapture(screen),
                    () => new SimulatedEncoder(screen.Clock, TimeSpan.Zero),
                    screen.Clock
                );
            },
            SystemClock.Instance,
            new LockedLog(),
            new HostSecurity(hostKey, DeviceName.FromText("host"), devices)
        );
        var hostThread = new Thread(() => endpoint.Run(stop.Token)) { IsBackground = true };
        hostThread.Start();
        var parameters = new StreamParameters(1500, 120, 64, 64);
        using UdpDatagramSocket clientSocket = UdpDatagramSocket.Open(null);
        var media = new SimulatedMedia(parameters);
        var session = new ClientSession(
            clientSocket,
            new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)new IPEndPoint(IPAddress.Any, 0).Create(hostAddress)).Port),
            parameters,
            new VerifyingSink(SinkChecks.Integrity),
            media.Decoder,
            media.Presenter,
            media.Options,
            SystemClock.Instance,
            TimeSpan.FromSeconds(30),
            new ClientSecurity(clientKey, hostKey.PublicKey)
        );
        using var interrupt = new CancellationTokenSource();
        ClientResult? result = null;
        var clientThread = new Thread(() => result = session.Run(interrupt.Token)) { IsBackground = true };
        clientThread.Start();
        var watch = Stopwatch.StartNew();
        while (
            (
                session.MainSteadyAllocatedBytes is null
                || session.ReceiveSteadyAllocatedBytes is null
                || session.PresentSteadyAllocatedBytes is null
            )
            && clientThread.IsAlive
            && watch.Elapsed.TotalSeconds < 30
        )
        {
            Thread.Sleep(50);
        }

        interrupt.Cancel();
        Assert.True(clientThread.Join(TimeSpan.FromSeconds(5)));
        stop.Cancel();
        Assert.True(hostThread.Join(TimeSpan.FromSeconds(5)));
        Assert.NotNull(result);
        Assert.True(result.Accepted);
        Assert.Equal(0L, session.MainSteadyAllocatedBytes);
        Assert.Equal(0L, session.ReceiveSteadyAllocatedBytes);
        Assert.Equal(0L, session.PresentSteadyAllocatedBytes);
    }

    // ---- A4 ----------------------------------------------------------------------------------------------------

    private static byte[] ReadControlFrame(Socket socket)
    {
        var prefix = new byte[ControlLimits.PrefixBytes];
        ReadExactly(socket, prefix);
        int length = ControlParser.FrameLength(prefix);
        Assert.True(length > 0, "a control frame with a bad length prefix");
        var frame = new byte[ControlLimits.PrefixBytes + length];
        prefix.CopyTo(frame, 0);
        ReadExactly(socket, frame.AsSpan(ControlLimits.PrefixBytes));
        return frame;
    }

    private static void ReadExactly(Socket socket, Span<byte> buffer)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            Assert.True(socket.Poll((int)Generous.TotalMicroseconds, SelectMode.SelectRead), "no control frame within the time");
            int n = socket.Receive(buffer[read..]);
            Assert.True(n > 0, "the control socket closed");
            read += n;
        }
    }

    private static bool Contains(ReadOnlySpan<byte> data, byte[] scalar) => data.IndexOf(scalar) >= 0;

    [Fact]
    public void a4_no_datagram_and_no_control_frame_of_a_pairing_and_a_10_second_session_contains_a_private_scalar()
    {
        string dir = Directory.CreateTempSubdirectory("dq-").FullName;
        try
        {
            using var world = new World(paired: false);
            string path = Path.Combine(dir, "c.sock");
            using var control = new HostControl(
                path,
                world.Endpoint.Requests,
                _ => true,
                p => File.SetUnixFileMode(p, UnixFileMode.UserRead | UnixFileMode.UserWrite),
                TextWriter.Null
            );
            Assert.Equal(ControlStart.Listening, control.Start());
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Connect(new UnixDomainSocketEndPoint(path));
            var frames = new List<byte[]>();
            var buffer = new byte[ControlLimits.MaxFrameBytes];

            void Send(int length)
            {
                frames.Add(buffer.AsSpan(0, length).ToArray());
                socket.Send(buffer.AsSpan(0, length));
            }

            byte[] Read()
            {
                byte[] frame = ReadControlFrame(socket);
                frames.Add(frame);
                return frame;
            }

            Send(ControlWriter.WriteOpenPairing(buffer, 60));
            Assert.Equal(ControlType.PairingWaiting, (ControlType)Read()[2]);
            PairingClientResult? paired = null;
            var pairThread = new Thread(() => paired = world.Pair((_, _) => true)) { IsBackground = true };
            pairThread.Start();
            while (true)
            {
                byte[] frame = Read();
                if ((ControlType)frame[2] == ControlType.PairingRequest)
                {
                    Send(ControlWriter.WritePairingAnswer(buffer, true));
                }
                else if ((ControlType)frame[2] == ControlType.PairingResult)
                {
                    Assert.Equal(ControlRejection.None, ControlParser.Parse(frame, out ControlMessage result));
                    Assert.Equal((byte)PairingOutcome.Paired, result.Outcome);
                    break;
                }
            }

            Assert.True(pairThread.Join(Generous));
            Assert.Equal(PairingClientOutcome.Paired, paired!.Outcome);
            Send(ControlWriter.WriteListDevices(buffer));
            while ((ControlType)Read()[2] != ControlType.DeviceListEnd) { }

            ClientResult session = world.Connect(
                new StreamParameters(600, 60, 64, 64),
                new ClientSecurity(world.ClientKey, paired.Host!.PublicKey)
            );
            Assert.Equal(0, session.ExitCode);
            Assert.True(session.Accepted);
            Send(ControlWriter.WriteRevoke(buffer, System.Text.Encoding.ASCII.GetBytes(world.ClientKey.Id.Display)));
            Assert.Equal(ControlType.RevokeResult, (ControlType)Read()[2]);

            byte[][] scalars = [world.HostStore.PrivateScalar, world.ClientStore.PrivateScalar];
            Assert.All(scalars, scalar => Assert.Equal(32, scalar.Length));
            Assert.True(
                Contains([.. new byte[5], .. scalars[0], 9], scalars[0]),
                "the search does not find a scalar that is there"
            );
            List<byte[]> datagrams = [.. world.ToHost(), .. world.ToClient()];
            Assert.True(datagrams.Count > 100, "the 10-second session left few datagrams");
            Assert.True(frames.Count >= 8);
            foreach (byte[] scalar in scalars)
            {
                Assert.DoesNotContain(datagrams, d => Contains(d, scalar));
                Assert.DoesNotContain(frames, f => Contains(f, scalar));
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
