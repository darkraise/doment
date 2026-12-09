using System.Net;
using Doment.Core;
using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Core.TestStream;
using Doment.Core.Timing;
using Doment.Core.Transport;
using Doment.Host;
using Doment.Protocol.Media;
using Doment.Protocol.Secure;
using Doment.Simulation;
using Doment.Worker;

namespace Doment.Client.Tests;

public enum DropRuleCase
{
    FirstTwoRequestsDropped,
    FirstByeDropped,
    EverySecondProbeDropped,
    RingDropsReachTheClient,
    StartUnavailable,
    LoseDeviceAlways,
    TimeoutOnly,
}

public enum MediaFault
{
    DecoderInvalidAt7,
    DecoderLostOnceAt10,
    DecoderLostAlways,
    DecoderRestartUnavailable,
    PresenterLostOnceAt20,
    PresenterLostAlways,
    PresenterRestartUnavailable,
}

[Collection(ClientGroup.Name)]
public sealed class SessionPairTests
{
    private static readonly IPEndPoint HostAddress = new(IPAddress.Parse("10.0.0.1"), 7000);
    private static readonly IPEndPoint ClientAddress = new(IPAddress.Parse("10.0.0.2"), 40000);
    private static readonly SecureType[] HandshakeAndSealed =
    [
        SecureType.ClientHello,
        SecureType.HostHello,
        SecureType.ClientFinish,
        SecureType.Sealed,
    ];

    [Theory]
    [InlineData(DropRuleCase.FirstTwoRequestsDropped)]
    [InlineData(DropRuleCase.FirstByeDropped)]
    [InlineData(DropRuleCase.EverySecondProbeDropped)]
    [InlineData(DropRuleCase.RingDropsReachTheClient)]
    [InlineData(DropRuleCase.StartUnavailable)]
    [InlineData(DropRuleCase.LoseDeviceAlways)]
    [InlineData(DropRuleCase.TimeoutOnly)]
    public void ScriptedDrops(DropRuleCase rule)
    {
        var network = new SimulatedDatagramNetwork();
        var log = new LockedLog();
        ScreenFaults faults = rule switch
        {
            DropRuleCase.StartUnavailable => new ScreenFaults(StartUnavailable: true),
            DropRuleCase.LoseDeviceAlways => new ScreenFaults(LoseDeviceAlways: true),
            DropRuleCase.TimeoutOnly => new ScreenFaults(TimeoutOnly: true),
            _ => new ScreenFaults(),
        };
        Func<IMediaLink> links = () =>
        {
            var screen = new SimulatedScreen(SystemClock.Instance, faults);
            var link = new InProcessWorkerLink(
                () => new SimulatedCapture(screen),
                () => new SimulatedEncoder(screen.Clock, TimeSpan.Zero),
                screen.Clock
            );
            return rule == DropRuleCase.RingDropsReachTheClient ? new SlowLink(link) : link;
        };
        int seen = 0;
        DropRule? drop = rule switch
        {
            DropRuleCase.FirstTwoRequestsDropped => (d, ordinal) => ordinal < 2 && Interlocked.Increment(ref seen) > 0,
            DropRuleCase.FirstByeDropped => (d, _) => CarriesBye(d) && Interlocked.Increment(ref seen) == 1,
            DropRuleCase.EverySecondProbeDropped => (d, _) =>
                IsType(d, MediaType.Probe) && Interlocked.Increment(ref seen) % 2 == 0,
            _ => null,
        };
        // A drop rule reads plaintext, so the client then reaches the host through a relay that opens both directions.
        var keys = new PairedKeys();
        using SecureRelay? relay = drop is null ? null : new SecureRelay(network, ClientAddress, HostAddress, keys);
        relay?.Drop(fromHost: false, drop!);

        var parameters = rule switch
        {
            DropRuleCase.EverySecondProbeDropped => new StreamParameters(600, 60, 64, 64),
            DropRuleCase.RingDropsReachTheClient => new StreamParameters(60, 60, 64, 64),
            _ => new StreamParameters(30, 60, 64, 64),
        };

        using var stop = new CancellationTokenSource();
        var endpoint = new HostEndpoint(network.Open(HostAddress), links, SystemClock.Instance, log, keys.HostSecurity());
        var hostThread = new Thread(() => endpoint.Run(stop.Token)) { IsBackground = true };
        hostThread.Start();
        using IDatagramSocket clientSocket = network.Open(relay is null ? ClientAddress : SecureRelay.ClientAddress);
        var media = new SimulatedMedia(parameters);
        var session = new ClientSession(
            clientSocket,
            relay is null ? HostAddress : SecureRelay.Address,
            parameters,
            new VerifyingSink(SinkChecks.Integrity),
            media.Decoder,
            media.Presenter,
            media.Options,
            SystemClock.Instance,
            TimeSpan.FromSeconds(30),
            keys.ClientSecurity()
        );

        ClientResult result = session.Run(CancellationToken.None);
        if (rule != DropRuleCase.StartUnavailable)
        {
            WaitForLine(log, l => l.Contains(" close ", StringComparison.Ordinal));
        }

        stop.Cancel();
        Assert.True(hostThread.Join(TimeSpan.FromSeconds(5)));
        List<string> lines = log.Lines();

        switch (rule)
        {
            case DropRuleCase.StartUnavailable:
                Assert.Equal(5, result.ExitCode);
                Assert.Equal(BusyReason.CaptureUnavailable, result.Busy);
                break;

            case DropRuleCase.RingDropsReachTheClient:
                Assert.True(result.Ended);
                Assert.True(result.RingDrops >= 1, $"ringDrops {result.RingDrops}");
                break;

            case DropRuleCase.LoseDeviceAlways:
                Assert.True(result.Ended);
                Assert.Contains("worker device-lost", lines);
                break;

            case DropRuleCase.TimeoutOnly:
                Assert.True(result.Ended);
                Assert.Contains("worker capture-stalled", lines);
                break;

            default:
                Assert.True(result.Accepted);
                Assert.True(result.Ended);
                Assert.Equal(0, result.ExitCode);
                // Under load the simulated capture skips frames and the ring drops some: both are gaps the spec
                // counts as missing, so only frames that were sent are owed, and every one of them is.
                string close = Assert.Single(lines, IsSessionClose);
                Assert.Equal(FramesSent(close), result.Complete);
                Assert.True(result.Complete >= parameters.Frames / 2, $"complete {result.Complete}; {close}");
                // The rule fired: the first two datagrams dropped, or a later Bye or Probe sent after the one dropped.
                Assert.True(
                    rule == DropRuleCase.FirstTwoRequestsDropped ? Volatile.Read(ref seen) == 2 : Volatile.Read(ref seen) >= 2,
                    $"{rule} saw {Volatile.Read(ref seen)}"
                );
                Assert.Equal(0, result.Corrupt);
                Assert.Equal(0, result.Incomplete);
                Assert.Single(lines, l => IsSessionClose(l) && l.Contains(" end bye ", StringComparison.Ordinal));
                Assert.DoesNotContain(lines, l => l.Contains("client-lost", StringComparison.Ordinal));
                break;
        }
    }

    [Fact]
    public void DeliveryAccounted()
    {
        var parameters = new StreamParameters(120, 60, 64, 64);
        ClientResult result = RunPair(parameters, new SimulatedMedia(parameters));

        Assert.Equal(0, result.ExitCode);
        TimelineSummary timeline = result.Report.Timeline;
        AssertAccounted(result.Report);
        Assert.True(timeline.Shown > 0, "no frame was shown");
        Assert.True(timeline.EndToEnd.Count > 0, "no frame was timed");
    }

    // An Ok decode, or an Ok refresh, resets the three-in-a-row DeviceLost count: three losses with Ok calls between
    // them recreate the seam each time and the session ends normally.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LossCountResetsAfterOk(bool presenter)
    {
        var parameters = new StreamParameters(120, 60, 64, 64);
        CodecFaults[] series =
        [
            new() { LoseDeviceOnceAt = 10 },
            new() { LoseDeviceOnceAt = 30 },
            new() { LoseDeviceOnceAt = 50 },
        ];
        SimulatedMedia media = presenter
            ? new SimulatedMedia(parameters, presenterSeries: series)
            : new SimulatedMedia(parameters, decoderSeries: series);

        ClientResult result = RunPair(parameters, media);

        Assert.Equal(0, result.ExitCode);
        Assert.Null(result.Failure);
        Assert.Equal(4, presenter ? media.PresentersCreated : media.DecodersCreated);
        AssertAccounted(result.Report);
    }

    [Theory]
    [InlineData(MediaFault.DecoderInvalidAt7)]
    [InlineData(MediaFault.DecoderLostOnceAt10)]
    [InlineData(MediaFault.DecoderLostAlways)]
    [InlineData(MediaFault.DecoderRestartUnavailable)]
    [InlineData(MediaFault.PresenterLostOnceAt20)]
    [InlineData(MediaFault.PresenterLostAlways)]
    [InlineData(MediaFault.PresenterRestartUnavailable)]
    public void FailureOutcomes(MediaFault fault)
    {
        var parameters = new StreamParameters(120, 60, 64, 64);
        SimulatedMedia media = fault switch
        {
            MediaFault.DecoderInvalidAt7 => new SimulatedMedia(
                parameters,
                decoderFaults: new CodecFaults { InvalidDataFrom = 7, InvalidDataTo = 7 }
            ),
            MediaFault.DecoderLostOnceAt10 => new SimulatedMedia(
                parameters,
                decoderFaults: new CodecFaults { LoseDeviceOnceAt = 10 }
            ),
            MediaFault.DecoderLostAlways => new SimulatedMedia(
                parameters,
                decoderFaults: new CodecFaults { LoseDeviceAlways = true }
            ),
            MediaFault.DecoderRestartUnavailable => new SimulatedMedia(
                parameters,
                decoderFaults: new CodecFaults { LoseDeviceOnceAt = 10, RestartStatus = CodecStatus.Unavailable }
            ),
            MediaFault.PresenterLostOnceAt20 => new SimulatedMedia(
                parameters,
                presenterFaults: new CodecFaults { LoseDeviceOnceAt = 20 }
            ),
            MediaFault.PresenterLostAlways => new SimulatedMedia(
                parameters,
                presenterFaults: new CodecFaults { LoseDeviceAlways = true }
            ),
            MediaFault.PresenterRestartUnavailable => new SimulatedMedia(
                parameters,
                presenterFaults: new CodecFaults { LoseDeviceOnceAt = 20, RestartStatus = CodecStatus.Unavailable }
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(fault), fault, null),
        };

        ClientResult result = RunPair(parameters, media);
        TimelineSummary timeline = result.Report.Timeline;
        AssertAccounted(result.Report);
        Assert.True(result.Ended, "no End");
        // Every decoded frame is released exactly once: by the presenter, or unsubmitted by the client.
        Assert.Equal(timeline.Frames.Count(r => r.DecodedNs is not null), media.Family.Released);
        long complete = timeline.Frames.Count(r => r.ReceivedNs is not null);
        switch (fault)
        {
            case MediaFault.DecoderInvalidAt7:
                Assert.Equal(0, result.ExitCode);
                Assert.Equal("decodeFailed", Assert.Single(timeline.Frames, r => r.Frame == 7).Class);
                Assert.Equal(1, timeline.DecodeFailed);
                break;

            case MediaFault.DecoderLostOnceAt10:
                Assert.Equal(0, result.ExitCode);
                Assert.Equal(2, media.DecodersCreated);
                Assert.Equal("decodeFailed", Assert.Single(timeline.Frames, r => r.Frame == 10).Class);
                Assert.Equal(1, timeline.DecodeFailed);
                Assert.Contains(timeline.Frames, r => r.Frame > 10 && r.Class is "onTime" or "late");
                break;

            case MediaFault.DecoderLostAlways:
                Assert.Equal(6, result.ExitCode);
                Assert.Equal("decoder DeviceLost", result.Failure);
                Assert.Equal(3, media.DecodersCreated);
                Assert.Equal(complete, timeline.DecodeFailed);
                Assert.Equal(0, timeline.Shown);
                break;

            case MediaFault.DecoderRestartUnavailable:
                Assert.Equal(6, result.ExitCode);
                Assert.Equal("decoder Unavailable", result.Failure);
                Assert.Equal(2, media.DecodersCreated);
                Assert.All(
                    timeline.Frames.Where(r => r.Frame >= 10 && r.ReceivedNs is not null),
                    r => Assert.Equal("decodeFailed", r.Class)
                );
                break;

            case MediaFault.PresenterLostOnceAt20:
                Assert.Equal(0, result.ExitCode);
                Assert.Equal(2, media.PresentersCreated);
                Assert.Contains(timeline.Frames, r => r.Frame > 30 && r.Class is "onTime" or "late");
                break;

            case MediaFault.PresenterLostAlways:
                Assert.Equal(6, result.ExitCode);
                Assert.Equal("presenter DeviceLost", result.Failure);
                Assert.Equal(3, media.PresentersCreated);
                Assert.Equal(0, timeline.Shown);
                Assert.Equal(timeline.Frames.Count(r => r.DecodedNs is not null), timeline.Replaced);
                break;

            case MediaFault.PresenterRestartUnavailable:
                Assert.Equal(6, result.ExitCode);
                Assert.Equal("presenter Unavailable", result.Failure);
                Assert.Equal(2, media.PresentersCreated);
                Assert.DoesNotContain(timeline.Frames, r => r.Frame > 30 && r.Class is "onTime" or "late");
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(fault), fault, null);
        }
    }

    [Fact]
    public void SecurePairStreams()
    {
        var network = new SimulatedDatagramNetwork();
        var sent = new System.Collections.Concurrent.ConcurrentQueue<byte[]>();
        network.Drop(
            ClientAddress,
            HostAddress,
            (d, _) =>
            {
                sent.Enqueue(d.ToArray());
                return false;
            }
        );
        network.Drop(
            HostAddress,
            ClientAddress,
            (d, _) =>
            {
                sent.Enqueue(d.ToArray());
                return false;
            }
        );
        using EcdsaDeviceKey hostKey = EcdsaDeviceKey.Generate();
        new SimulatedKeyStore().Open(out IDeviceKey? clientKey);
        var devices = new SimulatedPairedDevices();
        devices.Put(new PairedEntry(clientKey!.Id, "client", clientKey.PublicKey.ToArray(), DateTimeOffset.UnixEpoch, null));
        var parameters = new StreamParameters(30, 60, 64, 64);

        ClientResult result = RunPair(
            parameters,
            new SimulatedMedia(parameters),
            network,
            new HostSecurity(hostKey, DeviceName.FromText("host"), devices),
            new ClientSecurity(clientKey, hostKey.PublicKey)
        );

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(30, result.Complete);
        Assert.NotEmpty(sent);
        Assert.All(
            sent,
            d =>
            {
                Assert.Equal(SecureRejection.None, SecureParser.Parse(d, out SecureMessage message));
                Assert.Contains(message.Type, HandshakeAndSealed);
            }
        );
    }

    [Fact]
    public void ReceiveDoesNotAllocate()
    {
        var hostSocket = UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0));
        var hostAddress = (IPEndPoint)new IPEndPoint(IPAddress.Any, 0).Create(hostSocket.LocalAddress);
        var keys = new PairedKeys();
        var log = new LockedLog();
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
            log,
            keys.HostSecurity()
        );
        var hostThread = new Thread(() => endpoint.Run(stop.Token)) { IsBackground = true };
        hostThread.Start();

        var parameters = new StreamParameters(1500, 120, 64, 64);
        using UdpDatagramSocket clientSocket = UdpDatagramSocket.Open(null);
        var media = new SimulatedMedia(parameters);
        var session = new ClientSession(
            clientSocket,
            hostAddress,
            parameters,
            new VerifyingSink(SinkChecks.Integrity),
            media.Decoder,
            media.Presenter,
            media.Options,
            SystemClock.Instance,
            TimeSpan.FromSeconds(30),
            keys.ClientSecurity()
        );
        using var interrupt = new CancellationTokenSource();
        ClientResult? result = null;
        var clientThread = new Thread(() => result = session.Run(interrupt.Token)) { IsBackground = true };
        clientThread.Start();

        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (session.ReceiveSteadyAllocatedBytes is null && clientThread.IsAlive && watch.Elapsed.TotalSeconds < 30)
        {
            Thread.Sleep(50);
        }

        interrupt.Cancel();
        Assert.True(clientThread.Join(TimeSpan.FromSeconds(5)));
        stop.Cancel();
        Assert.True(hostThread.Join(TimeSpan.FromSeconds(5)));
        Assert.NotNull(result);
        Assert.Equal(0, session.ReceiveSteadyAllocatedBytes);
    }

    // Every captured frame is shown or in one of the seven drop classes (media transport spec, section 10), and the
    // stages count the timed shows.
    private static void AssertAccounted(HarnessReportModel report)
    {
        TimelineSummary timeline = report.Timeline;
        long captured = Assert.NotNull(timeline.Captured);
        long dropped = Assert.NotNull(timeline.Dropped);
        Assert.Equal(captured, timeline.Shown + dropped);
        Assert.Equal<long?>(
            dropped,
            timeline.RingDrops
                + timeline.EncodeFailed
                + timeline.LostInNetwork
                + timeline.DecodeFailed
                + timeline.Replaced
                + report.CongestionSkips
                + report.ReferenceLost
        );
        Assert.True(timeline.Refreshes >= timeline.Shown, $"refreshes {timeline.Refreshes}, shown {timeline.Shown}");
        StageStats[] stages =
        [
            timeline.Encode,
            timeline.Send,
            timeline.Receive,
            timeline.Decode,
            timeline.Present,
            timeline.EndToEnd,
        ];
        foreach (StageStats stage in stages)
        {
            Assert.Equal(timeline.OnTime + timeline.Late, stage.Count);
            if (stage.Count > 0)
            {
                Assert.True(stage.MinNs <= stage.P50Ns && stage.P50Ns <= stage.P99Ns && stage.P99Ns <= stage.MaxNs, $"{stage}");
            }
        }
    }

    // A host and a client over SimulatedDatagramNetwork on the system clock, run to the host's close line.
    private static ClientResult RunPair(
        StreamParameters parameters,
        SimulatedMedia media,
        SimulatedDatagramNetwork? network = null,
        HostSecurity? hostSecurity = null,
        ClientSecurity? clientSecurity = null
    )
    {
        network ??= new SimulatedDatagramNetwork();
        var keys = new PairedKeys();
        var log = new LockedLog();
        using var stop = new CancellationTokenSource();
        var endpoint = new HostEndpoint(
            network.Open(HostAddress),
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
            log,
            hostSecurity ?? keys.HostSecurity()
        );
        var hostThread = new Thread(() => endpoint.Run(stop.Token)) { IsBackground = true };
        hostThread.Start();
        using IDatagramSocket clientSocket = network.Open(ClientAddress);
        var session = new ClientSession(
            clientSocket,
            HostAddress,
            parameters,
            new VerifyingSink(SinkChecks.Integrity),
            media.Decoder,
            media.Presenter,
            media.Options,
            SystemClock.Instance,
            TimeSpan.FromSeconds(30),
            clientSecurity ?? keys.ClientSecurity()
        );

        ClientResult result = session.Run(CancellationToken.None);
        WaitForLine(log, l => l.Contains(" close ", StringComparison.Ordinal));
        stop.Cancel();
        Assert.True(hostThread.Join(TimeSpan.FromSeconds(5)));
        return result;
    }

    private static long FramesSent(string close)
    {
        string[] words = close.Split(' ');
        return long.Parse(words[Array.IndexOf(words, "frames") + 1], System.Globalization.CultureInfo.InvariantCulture);
    }

    private static bool IsType(ReadOnlySpan<byte> datagram, MediaType type) =>
        MediaParser.Parse(datagram, out MediaMessage message) == MediaRejection.None && message.Type == type;

    // A Control message that carries a Bye record.
    private static bool CarriesBye(ReadOnlySpan<byte> datagram)
    {
        if (MediaParser.Parse(datagram, out MediaMessage message) != MediaRejection.None || message.Type != MediaType.Control)
        {
            return false;
        }

        var reader = new RecordReader(message.Records);
        while (reader.Next(out ControlRecord record, out bool done) == MediaRejection.None && !done)
        {
            if (record.Kind == RecordKind.Bye)
            {
                return true;
            }
        }

        return false;
    }

    // Connections log close lines too; these tests read the session's.
    private static bool IsSessionClose(string line) =>
        line.StartsWith("session ", StringComparison.Ordinal) && line.Contains(" close ", StringComparison.Ordinal);

    private static void WaitForLine(LockedLog log, Func<string, bool> match)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!log.Lines().Any(match))
        {
            Assert.True(watch.Elapsed.TotalSeconds < 10, "no matching line in:\n" + string.Join('\n', log.Lines()));
            Thread.Sleep(10);
        }
    }
}

// A host key and a client key paired with it, so that a real host and a real client run over a real handshake with
// simulated keys (spec section 12).
internal sealed class PairedKeys
{
    public PairedKeys()
    {
        new SimulatedKeyStore().Open(out IDeviceKey? host);
        new SimulatedKeyStore().Open(out IDeviceKey? client);
        Host = host!;
        Client = client!;
    }

    public IDeviceKey Host { get; }

    public IDeviceKey Client { get; }

    public HostSecurity HostSecurity()
    {
        var devices = new SimulatedPairedDevices();
        devices.Put(new PairedEntry(Client.Id, "client", Client.PublicKey.ToArray(), DateTimeOffset.UnixEpoch, null));
        return new HostSecurity(Host, DeviceName.FromText("host"), devices);
    }

    public ClientSecurity ClientSecurity() => new(Client, Host.PublicKey);
}

// Sits between a real client and a real host and ends both handshakes with the test's keys: toward the client it is
// the host (SecureRawHost with the host's key), toward the host it is the paired client (ClientHandshake and the record layer). It
// opens what each side seals, gives the plaintext and its ordinal in that direction to the direction's drop rule, as
// SimulatedDatagramNetwork.Drop did with clear datagrams, and seals what passes for the other side. The client talks to
// Address from ClientAddress; the relay reaches the host from the address the client would have used, so the host's
// log names the same peer.
internal sealed class SecureRelay : IDisposable
{
    public static readonly IPEndPoint Address = new(IPAddress.Parse("10.0.0.250"), 7100);
    public static readonly IPEndPoint ClientAddress = new(IPAddress.Parse("10.0.0.251"), 40100);

    private readonly PairedKeys _keys;
    private readonly SecureRawHost _towardClient;
    private readonly IDatagramSocket _hostSide;
    private readonly SocketAddress _host;
    private readonly Lock _gate = new();
    private readonly List<byte[]> _queued = [];
    private readonly Thread _fromHost;
    private HostLeg? _connecting;
    private HostLeg? _towardHost;
    private DropRule? _clientToHost;
    private DropRule? _hostToClient;
    private long _clientOrdinal;
    private long _hostOrdinal;
    private volatile bool _disposed;

    public SecureRelay(SimulatedDatagramNetwork network, IPEndPoint hostSide, IPEndPoint host, PairedKeys keys)
    {
        _keys = keys;
        _hostSide = network.Open(hostSide);
        _host = host.Serialize();
        _fromHost = new Thread(FromHost) { IsBackground = true };
        _fromHost.Start();
        _towardClient = new SecureRawHost(network.Open(Address), ClientAddress.Serialize(), keys.Host) { Serve = FromClient };
    }

    public void Drop(bool fromHost, DropRule rule)
    {
        if (fromHost)
        {
            _hostToClient = rule;
        }
        else
        {
            _clientToHost = rule;
        }
    }

    public void Dispose()
    {
        _towardClient.Dispose();
        _disposed = true;
        _fromHost.Join();
        _connecting?.Dispose();
        _towardHost?.Dispose();
        _hostSide.Dispose();
    }

    // On the SecureRawHost's receive thread. The first plaintext opens the connection to the host, and waits in the
    // queue until its HostHello arrives.
    private void FromClient(ReadOnlySpan<byte> plaintext, long at)
    {
        if (_clientToHost?.Invoke(plaintext, _clientOrdinal++) == true)
        {
            return;
        }

        lock (_gate)
        {
            if (_towardHost is not null)
            {
                Send(_towardHost, plaintext);
                return;
            }

            _queued.Add(plaintext.ToArray());
            if (_connecting is null)
            {
                _connecting = new HostLeg(_keys.Client, _keys.Host.PublicKey);
                var hello = new byte[SecureLimits.MaxDatagram];
                _hostSide.Send(hello.AsSpan(0, _connecting.ClientHello(hello)), _host);
            }
        }
    }

    private void FromHost()
    {
        var buffer = new byte[SecureLimits.MaxDatagram * 2];
        var plaintext = new byte[SecureLimits.MaxDatagram];
        var from = new SocketAddress(_host.Family);
        while (!_disposed)
        {
            if (!_hostSide.TryReceive(buffer, from, TimeSpan.FromMilliseconds(20), out int length) || !from.Equals(_host))
            {
                continue;
            }

            byte[] datagram = buffer[..length];
            if (SecureRawHost.IsType(datagram, SecureType.HostHello))
            {
                Connected(datagram);
                continue;
            }

            HostLeg? towardHost = Volatile.Read(ref _towardHost);
            if (towardHost is null || towardHost.Open(datagram, plaintext, out int opened) != OpenStatus.Opened)
            {
                continue;
            }

            if (_hostToClient?.Invoke(plaintext.AsSpan(0, opened), _hostOrdinal++) != true)
            {
                _towardClient.Sealed(plaintext.AsSpan(0, opened));
            }
        }
    }

    private void Connected(byte[] hostHello)
    {
        lock (_gate)
        {
            var finish = new byte[SecureLimits.MaxDatagram];
            if (_connecting?.Finish(hostHello, finish) is not int length)
            {
                return;
            }

            _hostSide.Send(finish.AsSpan(0, length), _host);
            Volatile.Write(ref _towardHost, _connecting);
            _connecting = null;
            foreach (byte[] queued in _queued)
            {
                Send(_towardHost, queued);
            }

            _queued.Clear();
        }
    }

    private void Send(HostLeg leg, ReadOnlySpan<byte> plaintext)
    {
        var datagram = new byte[SecureLimits.MaxDatagram];
        _hostSide.Send(datagram.AsSpan(0, leg.Seal(plaintext, datagram)), _host);
    }

    // The relay's client side toward the host.
    private sealed class HostLeg(IDeviceKey key, ReadOnlyMemory<byte> hostKey) : IDisposable
    {
        private readonly ClientHandshake _handshake = new(key, hostKey);
        private SessionKeys? _keys;
        private RecordSealer? _sealer;

        public int ClientHello(Span<byte> datagram) => _handshake.WriteClientHello(datagram, default);

        // The ClientFinish's length, or null when the HostHello does not open and verify.
        public int? Finish(ReadOnlySpan<byte> hostHello, Span<byte> finish)
        {
            if (_handshake.OnHostHello(hostHello, finish, out int length, out _) != HostHelloResult.Accepted)
            {
                return null;
            }

            _keys = _handshake.Keys;
            _sealer = _keys.Send.NewSealer();
            return length;
        }

        public int Seal(ReadOnlySpan<byte> plaintext, Span<byte> datagram) =>
            _sealer!.Seal(_keys!.ConnectionId, plaintext, datagram);

        public OpenStatus Open(ReadOnlySpan<byte> datagram, Span<byte> plaintext, out int length) =>
            _keys!.Receive.Open(datagram, plaintext, out length);

        public void Dispose()
        {
            _sealer?.Dispose();
            _keys?.Dispose();
            _handshake.Dispose();
        }
    }
}
