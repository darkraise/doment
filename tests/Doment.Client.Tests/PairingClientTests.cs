using System.Diagnostics;
using System.Net;
using Doment.Core;
using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Core.Transport;
using Doment.Host;
using Doment.Protocol.Control;
using Doment.Protocol.Secure;
using Doment.Simulation;
using Doment.Worker;

namespace Doment.Client.Tests;

public enum PairingCase
{
    NoHost,
    NoWindow,
    Busy,
    DeclinedHere,
    HostDeclined,
    Interrupted,
}

[Collection(ClientGroup.Name)]
public sealed class PairingClientTests
{
    internal static readonly IPEndPoint HostAddress = new(IPAddress.Parse("10.0.0.1"), 7000);
    internal static readonly IPEndPoint ClientAddress = new(IPAddress.Parse("10.0.0.2"), 40000);
    internal static readonly IPEndPoint OtherAddress = new(IPAddress.Parse("10.0.0.3"), 40000);

    [Fact]
    public void Pairs()
    {
        using var scene = new PairingScene();
        var observer = scene.OpenWindow(accept: true);
        (PairedPeer Peer, int Code)? asked = null;

        PairingClientResult result = scene.Client.Run(
            (peer, code) =>
            {
                asked = (peer, code);
                return true;
            },
            CancellationToken.None
        );

        Assert.Equal(PairingClientOutcome.Paired, result.Outcome);
        Assert.NotNull(result.Host);
        Assert.Equal(scene.HostKey.Id, result.Host.Id);
        Assert.Equal(scene.HostKey.PublicKey.ToArray(), result.Host.PublicKey);
        Assert.Equal("host", result.Host.Name);
        Assert.NotNull(asked);
        Assert.Equal(scene.HostKey.Id, asked.Value.Peer.Id);
        Assert.Equal(observer.Wait<RequestSeen>().Code, asked.Value.Code);
        Assert.Equal(PairingOutcome.Paired, observer.Wait<ResultSeen>().Outcome);
        Assert.Contains(scene.Devices.Entries, e => e.Id == scene.ClientKey.Id && e.Name == "client");
    }

    [Theory]
    [InlineData(PairingCase.NoHost)]
    [InlineData(PairingCase.NoWindow)]
    [InlineData(PairingCase.Busy)]
    [InlineData(PairingCase.DeclinedHere)]
    [InlineData(PairingCase.HostDeclined)]
    [InlineData(PairingCase.Interrupted)]
    public void Outcomes(PairingCase row)
    {
        using var scene = new PairingScene(startHost: row != PairingCase.NoHost);
        PairingObserver? observer = row switch
        {
            PairingCase.Busy or PairingCase.DeclinedHere or PairingCase.Interrupted => scene.OpenWindow(accept: null),
            PairingCase.HostDeclined => scene.OpenWindow(accept: false),
            _ => null,
        };
        using var other = row == PairingCase.Busy ? new PairingInitiator(scene.OtherKey, DeviceName.FromText("other")) : null;
        if (other is not null)
        {
            scene.BindOther(other);
        }

        using var interrupt = new CancellationTokenSource();
        bool asked = false;
        var watch = Stopwatch.StartNew();
        PairingClientResult result = scene.Client.Run(
            (_, _) =>
            {
                asked = true;
                if (row == PairingCase.Interrupted)
                {
                    interrupt.Cancel();
                }

                return row != PairingCase.DeclinedHere;
            },
            interrupt.Token
        );
        TimeSpan elapsed = watch.Elapsed;

        switch (row)
        {
            case PairingCase.NoHost:
                Assert.Equal(PairingClientOutcome.NoAnswer, result.Outcome);
                Assert.InRange(elapsed.TotalSeconds, 4.5, 5.5);
                break;

            case PairingCase.NoWindow:
                Assert.Equal(PairingClientOutcome.NotAccepting, result.Outcome);
                Assert.False(asked);
                break;

            case PairingCase.Busy:
                Assert.Equal(PairingClientOutcome.Busy, result.Outcome);
                Assert.False(asked);
                break;

            case PairingCase.DeclinedHere:
                Assert.Equal(PairingClientOutcome.DeclinedHere, result.Outcome);
                Assert.Equal(PairingOutcome.DeclinedThere, observer!.Wait<ResultSeen>().Outcome);
                break;

            case PairingCase.HostDeclined:
                Assert.Equal(PairingClientOutcome.Failed, result.Outcome);
                Assert.Equal(PairingOutcome.DeclinedHere, observer!.Wait<ResultSeen>().Outcome);
                break;

            case PairingCase.Interrupted:
                Assert.Equal(PairingClientOutcome.Failed, result.Outcome);
                Assert.True(elapsed < TimeSpan.FromSeconds(2), $"took {elapsed}");
                Assert.Equal(PairingOutcome.Failed, observer!.Wait<ResultSeen>().Outcome);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(row));
        }

        Assert.DoesNotContain(scene.Devices.Entries, e => e.Id == scene.ClientKey.Id);
    }

    [Fact]
    public void PairConfirmResent()
    {
        using var scene = new PairingScene(startHost: false);
        var confirms = new System.Collections.Concurrent.ConcurrentQueue<byte[]>();
        int dones = 0;
        bool windowClosedAtResend = false;
        scene.Network.Drop(
            ClientAddress,
            HostAddress,
            (d, _) =>
            {
                if (SecureRawHost.IsType(d, SecureType.PairConfirm))
                {
                    confirms.Enqueue(d.ToArray());
                    if (confirms.Count == 2)
                    {
                        windowClosedAtResend = scene.LastObserver!.Has<ResultSeen>();
                    }
                }

                return false;
            }
        );
        scene.Network.Drop(
            HostAddress,
            ClientAddress,
            (d, _) => SecureRawHost.IsType(d, SecureType.PairDone) && Interlocked.Increment(ref dones) == 1
        );
        scene.StartHost();
        var observer = scene.OpenWindow(accept: true);

        PairingClientResult result = scene.Client.Run((_, _) => true, CancellationToken.None);

        Assert.Equal(PairingClientOutcome.Paired, result.Outcome);
        Assert.Equal(PairingOutcome.Paired, observer.Wait<ResultSeen>().Outcome);
        Assert.Equal(2, Volatile.Read(ref dones));
        Assert.True(confirms.Count >= 2, $"{confirms.Count} PairConfirms");
        Assert.All(confirms, c => Assert.Equal(confirms.First(), c));
        Assert.True(windowClosedAtResend, "the host's window was still open when the PairConfirm was resent");
        Assert.Contains(scene.Devices.Entries, e => e.Id == scene.ClientKey.Id);
    }
}

// A real HostEndpoint over SimulatedDatagramNetwork and SystemClock, and a PairingClient at ClientAddress.
internal sealed class PairingScene : IDisposable
{
    private readonly SimulatedKeyStore _hostStore = new();
    private readonly SimulatedKeyStore _clientStore = new();
    private readonly SimulatedKeyStore _otherStore = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly IDatagramSocket _clientSocket;
    private IDatagramSocket? _otherSocket;
    private Thread? _hostThread;
    private PairingClient? _client;

    public PairingScene(bool startHost = true)
    {
        _hostStore.Open(out IDeviceKey? hostKey);
        _clientStore.Open(out IDeviceKey? clientKey);
        _otherStore.Open(out IDeviceKey? otherKey);
        HostKey = hostKey!;
        ClientKey = clientKey!;
        OtherKey = otherKey!;
        _clientSocket = Network.Open(PairingClientTests.ClientAddress);
        if (startHost)
        {
            StartHost();
        }
    }

    public SimulatedDatagramNetwork Network { get; } = new();

    public SimulatedPairedDevices Devices { get; } = new();

    public LockedLog Log { get; } = new();

    public IDeviceKey HostKey { get; }

    public IDeviceKey ClientKey { get; }

    public IDeviceKey OtherKey { get; }

    public byte[] HostScalar => _hostStore.PrivateScalar;

    public byte[] ClientScalar => _clientStore.PrivateScalar;

    public HostEndpoint? Endpoint { get; private set; }

    public PairingObserver? LastObserver { get; private set; }

    public PairingClient Client =>
        _client ??= new PairingClient(
            _clientSocket,
            PairingClientTests.HostAddress,
            ClientKey,
            DeviceName.FromText("client"),
            SystemClock.Instance
        );

    public IDatagramSocket ClientSocket => _clientSocket;

    public void StartHost()
    {
        Endpoint = new HostEndpoint(
            Network.Open(PairingClientTests.HostAddress),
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
            Log,
            new HostSecurity(HostKey, DeviceName.FromText("host"), Devices)
        );
        HostEndpoint endpoint = Endpoint;
        _hostThread = new Thread(() => endpoint.Run(_stop.Token)) { IsBackground = true };
        _hostThread.Start();
    }

    // Opens a 120-second window whose operator answers the code with accept (null: never answers).
    public PairingObserver OpenWindow(bool? accept)
    {
        var observer = new PairingObserver(Endpoint!.Requests, accept);
        LastObserver = observer;
        Endpoint.Requests.OpenPairing(TimeSpan.FromSeconds(120), observer);
        observer.Wait<WaitingSeen>();
        return observer;
    }

    // Binds the open window to another client: its PairHello gets the host's PairCommit.
    public void BindOther(PairingInitiator other)
    {
        _otherSocket = Network.Open(PairingClientTests.OtherAddress);
        var datagram = new byte[SecureLimits.MaxDatagram];
        _otherSocket.Send(datagram.AsSpan(0, other.WriteHello(datagram)), PairingClientTests.HostAddress.Serialize());
        var from = new SocketAddress(PairingClientTests.HostAddress.AddressFamily);
        var nonce = new byte[SecureLimits.MaxDatagram];
        var watch = Stopwatch.StartNew();
        while (true)
        {
            Assert.True(watch.Elapsed < SecureSessionTests.Generous, "the other client got no PairCommit");
            if (
                _otherSocket.TryReceive(datagram, from, TimeSpan.FromMilliseconds(20), out int length)
                && other.OnCommit(datagram.AsSpan(0, length), nonce, out _) == PairStep.Continue
                && other.Host is not null
            )
            {
                return;
            }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _hostThread?.Join(SecureSessionTests.Generous);
        _clientSocket.Dispose();
        _otherSocket?.Dispose();
        _stop.Dispose();
    }
}

internal sealed record WaitingSeen(int Seconds);

internal sealed record RequestSeen(PairedPeer Peer, int Code);

internal sealed record ResultSeen(PairingOutcome Outcome, string? Path, string? Cause);

// The host's operator: records what the host reports and answers a request as told. The host calls it on its
// receive thread; the answer goes back through HostRequests, as the control socket's would.
internal sealed class PairingObserver(HostRequests requests, bool? accept) : IPairingObserver
{
    // Monitor.Wait needs an object lock.
    private readonly object _gate = new();
    private readonly List<object> _seen = [];

    public void Waiting(int seconds) => Add(new WaitingSeen(seconds));

    public void Request(PairedPeer peer, int code)
    {
        Add(new RequestSeen(peer, code));
        if (accept is bool answer)
        {
            requests.AnswerPairing(this, answer);
        }
    }

    public void Result(PairingOutcome outcome, string? path, string? cause) => Add(new ResultSeen(outcome, path, cause));

    public bool Has<T>()
    {
        lock (_gate)
        {
            return _seen.OfType<T>().Any();
        }
    }

    public T Wait<T>()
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

                TimeSpan remaining = SecureSessionTests.Generous - watch.Elapsed;
                Assert.True(remaining > TimeSpan.Zero, $"the host reported no {typeof(T).Name}");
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
