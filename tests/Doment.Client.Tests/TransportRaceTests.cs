using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Doment.Core;
using Doment.Core.Seams;
using Doment.Core.TestStream;
using Doment.Core.Timing;
using Doment.Core.Transport;
using Doment.Host;
using Doment.Protocol.Media;
using Doment.Simulation;
using Doment.Worker;

namespace Doment.Client.Tests;

// The client's choice of transport (media transport spec section 8): the race between UDP and TCP, a session over
// TCP, and the two lines the client prints about its transport.
[Collection(ClientGroup.Name)]
public sealed partial class TransportRaceTests
{
    private static readonly IPEndPoint HostAddress = new(IPAddress.Parse("10.0.0.1"), 7000);
    private static readonly IPEndPoint ClientAddress = new(IPAddress.Parse("10.0.0.2"), 40000);
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(20);

    // The pipe of the two runs over TCP, and the kernel send buffer the stream network models for it.
    private const int PipeKbps = 10_000;
    private const int KernelBytes = 8192;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void a18_auto_with_udp_refused_finishes_over_tcp_within_2_s_and_with_udp_working_opens_no_tcp(bool udpRefused)
    {
        var parameters = new StreamParameters(240, 120, 64, 64, 8000, 8000);
        using var rig = new Rig(parameters, ClientTransportChoice.Auto, SystemClock.Instance);
        rig.Network.RefuseUdp(udpRefused);

        var watch = Stopwatch.StartNew();
        ClientResult result = rig.Session.Run(CancellationToken.None);

        // The run is on the real clock, so a starved host can skip or lose a frame: the message tells which.
        string counters =
            $"exit {result.ExitCode}, transport {result.Transport}, accepted {rig.Listener.Accepted}, complete {result.Complete}, sink {rig.Sink.Frames}, incomplete {result.Incomplete}, congestionSkips {result.CongestionSkips}, referenceLost {result.ReferenceLost}, ringDrops {result.RingDrops}";
        Assert.True(result.ExitCode == 0, counters);
        Assert.True(result.Ended, counters);
        Assert.True(result.Complete == 240, counters);
        Assert.True(rig.Sink.Frames == 240, counters);
        if (udpRefused)
        {
            Assert.True(result.Transport == "tcp", counters);
            Assert.True(rig.Listener.Accepted == 1, counters);

            // The session line is written when the handshake has completed.
            Assert.InRange(rig.Log.FirstLineAt, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(2));
            Assert.True(rig.Log.FirstLineAt < watch.Elapsed);
        }
        else
        {
            Assert.True(result.Transport == "udp", counters);
            Assert.True(rig.Listener.Accepted == 0, counters);
        }
    }

    // The UDP HostHello is held back on its link. With 505 ms it arrives at 506 ms, after the TCP handshake started at
    // 500 ms has completed and before the look at 510 ms: both completed since the last look, so UDP wins. With 525 ms
    // TCP has won at 510 ms, and the UDP handshake that completes at 526 ms is ended with Closed.
    [Theory]
    [InlineData(505, "udp")]
    [InlineData(525, "tcp")]
    public void BothCompleteUdpWins(int hostHelloDelayMs, string winner)
    {
        var parameters = new StreamParameters(60, 120, 64, 64, 8000, 8000);
        var clock = new SteppedClock();
        using var rig = new Rig(parameters, ClientTransportChoice.Auto, clock);
        rig.Network.Link(ClientAddress, HostAddress, LinkProfile.Default);
        rig.Network.Link(
            HostAddress,
            ClientAddress,
            LinkProfile.Default with
            {
                Delay = TimeSpan.FromMilliseconds(hostHelloDelayMs),
            }
        );

        ClientResult? result = null;
        var client = new Thread(() => result = rig.Session.Run(CancellationToken.None)) { IsBackground = true };
        client.Start();
        var watch = Stopwatch.StartNew();
        while (client.IsAlive && watch.Elapsed < TimeSpan.FromSeconds(60))
        {
            // One millisecond a step. While the host answers the first ClientHello and around the race, every step
            // leaves the host the real time its handshake takes, so what has happened by a look of the client depends
            // on the links alone.
            long ms = clock.Now / 1000;
            Thread.Sleep(ms is <= 5 or (>= 495 and <= 530) ? 40 : 1);
            clock.Advance(1000);
        }

        Assert.True(client.Join(Generous), "the client did not end");
        Assert.NotNull(result);
        Assert.Equal(winner, result.Transport);
        Assert.True(result.Ended);
        Assert.Equal(1, rig.Listener.Accepted);
        TrackedConnection opened = Assert.Single(rig.Opened);
        if (winner == "udp")
        {
            // The TCP connection was closed when UDP won, long before the session ended.
            Assert.True(opened.DisposedAt >= 0, "the TCP connection was not closed");
            Assert.InRange(opened.DisposedAt / 1000, 510, 512);
            Assert.DoesNotContain(rig.HostLines(), l => l.EndsWith(" end closed", StringComparison.Ordinal));
        }
        else
        {
            // The host opened the UDP connection when its ClientFinish arrived and freed it on the Closed behind it.
            Assert.True(
                Wait(() => rig.HostLines().Count(l => l.EndsWith(" end closed", StringComparison.Ordinal)) == 1, Generous),
                string.Join(" | ", rig.HostLines())
            );
        }
    }

    // The connect blocks the client's main thread from 500 ms to 5,100 ms. The first two ClientHellos are lost, so the
    // host answers the one sent at 400 ms and its HostHello, held back 600 ms, waits in the socket from 1,001 ms on. The
    // 22 resends that fell due during the block are not counted: the HostHello is read when the connect returns and
    // UDP wins, 300 ms before the host would drop the handshake.
    [Fact]
    public void SlowOpenTcpLeavesUdpItsAnswer()
    {
        var parameters = new StreamParameters(60, 120, 64, 64, 8000, 8000);
        var clock = new SteppedClock();
        using var rig = new Rig(parameters, ClientTransportChoice.Auto, clock) { OpenDelayTicks = 4600 * 1000 };
        var toHost = new LinkModel(LinkProfile.Default with { Loss = 1 }, 1, clock.Frequency);
        toHost.Schedule(300 * 1000, LinkProfile.Default);
        rig.Network.Link(ClientAddress, HostAddress, toHost);
        rig.Network.Link(HostAddress, ClientAddress, LinkProfile.Default with { Delay = TimeSpan.FromMilliseconds(600) });

        ClientResult? result = null;
        var client = new Thread(() => result = rig.Session.Run(CancellationToken.None)) { IsBackground = true };
        client.Start();
        var watch = Stopwatch.StartNew();
        while (client.IsAlive && watch.Elapsed < TimeSpan.FromSeconds(60))
        {
            Thread.Sleep(1);
            clock.Advance(1000);
        }

        Assert.True(client.Join(Generous), "the client did not end");
        Assert.NotNull(result);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("udp", result.Transport);
        Assert.True(result.Ended);
        TrackedConnection opened = Assert.Single(rig.Opened);
        Assert.InRange(opened.DisposedAt / 1000, 5100, 5102);
    }

    // A request of 20,000 kbit/s at 120 fps for 40 s through a pipe of 10,000 kbit/s.
    [Fact]
    public void a19_over_tcp_no_parity_and_the_send_buffer_stays_bounded()
    {
        var parameters = new StreamParameters(4800, 120, 64, 64, 20000, 20000);
        SystemClock clock = SystemClock.Instance;
        using var rig = new Rig(parameters, ClientTransportChoice.Tcp, clock);
        rig.Streams.Pipe(HostAddress, ClientAddress, PipeKbps, KernelBytes);

        long start = clock.Now;
        ClientResult result = rig.Session.Run(CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.True(result.Ended);
        Assert.Equal("tcp", result.Transport);

        // The records are sealed, so a parity shard shows as one record more than the frame's data shards. Every
        // frame the host sent reached the sink, so the Media records the host queued are those data shards alone.
        Assert.Equal(result.Complete, rig.Sink.Frames);
        Assert.Equal(rig.Sink.DataShards, rig.Host.MediaRecords);
        Assert.Equal(0, result.FecRecoveredFrames);

        Assert.InRange(rig.Host.MostQueued, 1, StreamTransport.StreamBufferBytes(parameters));
        Assert.True(result.CongestionSkips > 0, "no frame was skipped");

        // The target has settled under the pipe by 2 s: a frame above one frame interval at the pipe's rate cannot leave
        // the buffer inside its interval.
        (long At, int Kbps)[] targets = rig.Host.Targets();
        int settledFrom = Math.Max(0, Array.FindLastIndex(targets, t => t.At - start < 2 * clock.Frequency));
        (long highAt, int high) = targets.Skip(settledFrom).MaxBy(t => t.Kbps);
        Assert.True(
            high <= 12_000,
            $"{high} kbit/s at {(highAt - start) * 1000 / clock.Frequency} ms, above 12000\n" + rig.Describe(start)
        );

        int interval = PipeKbps * 1000 / 8 / parameters.FramesPerSecond;
        (long At, int Queued)[] settled = [.. rig.Host.Leases().Where(l => l.At - start >= 2 * clock.Frequency)];
        Assert.True(settled.Length > 1000, $"{settled.Length} leases from 2 s");
        Assert.True(
            settled.Any(l => l.Queued > 0),
            "no lease from 2 s found the buffer holding anything\n" + rig.Describe(start)
        );
        (long at, int queued) = settled.MaxBy(l => l.Queued);
        Assert.True(
            queued <= interval,
            $"{queued} bytes queued at a lease {(at - start) * 1000 / clock.Frequency} ms in, above {interval}\n"
                + rig.Describe(start)
        );
    }

    // The same request with the maximum left at 100,000 kbit/s, for 22 s; the pipe rises to 30,000 kbit/s at 10 s.
    [Fact]
    public void a32_over_tcp_a_capacity_rise_raises_the_target_and_delay_stays_bounded()
    {
        var parameters = new StreamParameters(2640, 120, 64, 64, 20000, 100000);
        SystemClock clock = SystemClock.Instance;
        using var rig = new Rig(parameters, ClientTransportChoice.Tcp, clock);
        rig.Streams.Pipe(HostAddress, ClientAddress, PipeKbps, KernelBytes);
        long start = clock.Now;
        long second = clock.Frequency;
        rig.Streams.Schedule(HostAddress, ClientAddress, start + 10 * second, 30_000);

        ClientResult result = rig.Session.Run(CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.True(result.Ended);
        Assert.Equal("tcp", result.Transport);

        (long At, int Kbps)[] targets = rig.Host.Targets();
        int atRise = targets.Last(t => t.At - start <= 10 * second).Kbps;
        int oneSecondOn = targets.Last(t => t.At - start <= 11 * second).Kbps;
        int lowest = targets.Where(t => t.At - start > 11 * second && t.At - start <= 21 * second).Min(t => t.Kbps);
        Assert.True(
            oneSecondOn > atRise,
            $"{atRise} kbit/s at the rise, {oneSecondOn} kbit/s a second on\n" + rig.Describe(start)
        );
        Assert.True(
            lowest >= oneSecondOn,
            $"{oneSecondOn} kbit/s a second on, {lowest} kbit/s in the 10 s after\n" + rig.Describe(start)
        );

        // Every frame the client decoded counts, shown at a refresh or replaced before one. The record's capture instant
        // is already in the client's clock.
        long startNs = Nanoseconds.FromTicks(start, clock.Frequency);
        const long SecondNs = 1_000_000_000;
        int decoded = 0;
        long slowest = 0;
        uint slowestFrame = 0;
        foreach (FrameRecord frame in result.Report.Timeline.Frames)
        {
            if (
                frame is { DecodedNs: not null, CaptureNs: { } captured, ReceivedNs: { } received }
                && captured - startNs >= 2 * SecondNs
                && captured - startNs < 10 * SecondNs
            )
            {
                decoded++;
                if (received - captured > slowest)
                {
                    slowest = received - captured;
                    slowestFrame = frame.Frame;
                }
            }
        }

        Assert.True(decoded > 900, $"{decoded} frames decoded from 2 s to 10 s\n" + rig.Describe(start));
        Assert.True(
            slowest <= SecondNs / 10,
            $"frame {slowestFrame} took {slowest} ns from capture to receive\n" + rig.Describe(start)
        );
    }

    [Theory]
    [InlineData(ClientTransportChoice.Udp, TrafficClassStatus.Marked, "udp", "dscp 34")]
    [InlineData(ClientTransportChoice.Tcp, TrafficClassStatus.Failed, "tcp", "dscp off failed")]
    public void PrintsTransportAndDscp(ClientTransportChoice choice, TrafficClassStatus marking, string transport, string dscp)
    {
        var parameters = new StreamParameters(60, 120, 64, 64, 8000, 8000);
        using var rig = new Rig(parameters, choice, SystemClock.Instance);
        rig.Streams.Marking = marking;

        ClientResult result = rig.Session.Run(CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(transport, result.Transport);
        string[] lines = rig.Log.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.Matches(SessionLine(), lines[0]);
        Assert.Equal($"session {result.Session:x8} transport {transport}", lines[0]);
        Assert.Equal(dscp, lines[1]);
    }

    [GeneratedRegex("^session [0-9a-f]{8} transport (udp|tcp)$")]
    private static partial Regex SessionLine();

    private static bool Wait(Func<bool> until, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (!until())
        {
            if (watch.Elapsed > timeout)
            {
                return false;
            }

            Thread.Sleep(5);
        }

        return true;
    }

    // A clock only the test moves: Doment.Simulation.ManualClock jumps to the time a waiter asks for, so a waiting
    // thread would run virtual time past work another thread still does in real time.
    private sealed class SteppedClock : IMonotonicClock
    {
        private readonly object _gate = new();
        private long _now;

        public long Frequency => 1_000_000;

        public long Now => Volatile.Read(ref _now);

        public bool WaitUntil(long ticks, CancellationToken stop)
        {
            lock (_gate)
            {
                while (_now < ticks)
                {
                    if (stop.IsCancellationRequested)
                    {
                        return false;
                    }

                    Monitor.Wait(_gate, 10);
                }
            }

            return !stop.IsCancellationRequested;
        }

        public void Advance(long ticks)
        {
            lock (_gate)
            {
                Volatile.Write(ref _now, _now + ticks);
                Monitor.PulseAll(_gate);
            }
        }
    }

    // The client's TCP connection, with the clock time it was closed at.
    private sealed class TrackedConnection(IStreamConnection inner, IMonotonicClock clock) : IStreamConnection
    {
        private long _disposedAt = -1;

        public long DisposedAt => Interlocked.Read(ref _disposedAt);

        public SocketAddress Peer => inner.Peer;

        public int QueuedBytes => inner.QueuedBytes;

        public StreamSend Send(ReadOnlySpan<byte> sealedRecord, bool reserved) => inner.Send(sealedRecord, reserved);

        public StreamReceive TryReceive(Span<byte> record, out int length) => inner.TryReceive(record, out length);

        public void SetBufferBytes(int bytes) => inner.SetBufferBytes(bytes);

        public TrafficClassStatus SetTrafficClass(int dscp) => inner.SetTrafficClass(dscp);

        public void Dispose()
        {
            Interlocked.CompareExchange(ref _disposedAt, clock.Now, -1);
            inner.Dispose();
        }
    }

    // What a test reads on the host's side: the send buffer of the connection it accepted, the Media records it queued
    // there, the encoder's target at each frame and the buffer's occupancy at each lease.
    private sealed class HostView(IMonotonicClock clock)
    {
        private readonly Lock _gate = new();
        private readonly List<(long At, int Kbps)> _targets = [];
        private readonly List<(long At, int Queued)> _leases = [];
        private IStreamConnection? _connection;
        private int _mostQueued;
        private long _mediaRecords;

        public int MostQueued => Volatile.Read(ref _mostQueued);

        public long MediaRecords => Interlocked.Read(ref _mediaRecords);

        public (long At, int Kbps)[] Targets()
        {
            lock (_gate)
            {
                return [.. _targets];
            }
        }

        public (long At, int Queued)[] Leases()
        {
            lock (_gate)
            {
                return [.. _leases];
            }
        }

        public void Accepted(IStreamConnection connection) => Volatile.Write(ref _connection, connection);

        // Handshake and control records are reserved and a Timing is far shorter than a Media record of these runs,
        // whose frames are 520 bytes or more.
        public void Queued(int sealedBytes, bool reserved, int queued)
        {
            if (!reserved && sealedBytes > 256)
            {
                Interlocked.Increment(ref _mediaRecords);
            }

            if (queued > _mostQueued)
            {
                Volatile.Write(ref _mostQueued, queued);
            }
        }

        public void Encoding(int targetKbps)
        {
            lock (_gate)
            {
                _targets.Add((clock.Now, targetKbps));
            }
        }

        public void Leased()
        {
            if (Volatile.Read(ref _connection) is { } connection)
            {
                lock (_gate)
                {
                    _leases.Add((clock.Now, connection.QueuedBytes));
                }
            }
        }
    }

    private sealed class ObservedConnection(IStreamConnection inner, HostView view) : IStreamConnection
    {
        public SocketAddress Peer => inner.Peer;

        public int QueuedBytes => inner.QueuedBytes;

        public StreamSend Send(ReadOnlySpan<byte> sealedRecord, bool reserved)
        {
            StreamSend sent = inner.Send(sealedRecord, reserved);
            if (sent == StreamSend.Queued)
            {
                view.Queued(sealedRecord.Length, reserved, inner.QueuedBytes);
            }

            return sent;
        }

        public StreamReceive TryReceive(Span<byte> record, out int length) => inner.TryReceive(record, out length);

        public void SetBufferBytes(int bytes) => inner.SetBufferBytes(bytes);

        public TrafficClassStatus SetTrafficClass(int dscp) => inner.SetTrafficClass(dscp);

        public void Dispose() => inner.Dispose();
    }

    private sealed class ObservedEncoder(IRequestEncoder inner, HostView view) : IRequestEncoder
    {
        public EncoderCapabilities Capabilities => inner.Capabilities;

        public CodecStatus Start(VideoFormat format) => inner.Start(format);

        public CodecStatus Encode(in CapturedFrame frame, Span<byte> destination, out int written) =>
            inner.Encode(frame, destination, out written);

        public CodecStatus Encode(
            in CapturedFrame frame,
            in FrameDirective directive,
            Span<byte> destination,
            out EncodedFrame encoded
        )
        {
            view.Encoding(directive.TargetKbps);
            return inner.Encode(frame, directive, destination, out encoded);
        }

        public void Stop() => inner.Stop();

        public void Dispose() => inner.Dispose();
    }

    private sealed class ObservedLink(IMediaLink inner, HostView view) : IMediaLink
    {
        public EndReason? EndReason => inner.EndReason;

        public long RingDrops => inner.RingDrops;

        public int Recreations => inner.Recreations;

        public long EncodeFailures => inner.EncodeFailures;

        public MediaStartStatus Start(CaptureFormat format, uint frames, int slotBytes) => inner.Start(format, frames, slotBytes);

        public void Request(in EncoderRequest request) => inner.Request(request);

        public RingTake Take(TimeSpan timeout, CancellationToken stop, out RingLease lease)
        {
            RingTake take = inner.Take(timeout, stop, out lease);
            if (take == RingTake.Lease)
            {
                view.Leased();
            }

            return take;
        }

        public void Release(in RingLease lease) => inner.Release(lease);

        public void Stop() => inner.Stop();

        public void Dispose() => inner.Dispose();
    }

    // Counts the connections the host accepted and shows the host's end of each to the view.
    private sealed class CountingListener(IStreamListener inner, HostView view) : IStreamListener
    {
        private int _accepted;

        public int Accepted => Volatile.Read(ref _accepted);

        public SocketAddress LocalAddress => inner.LocalAddress;

        public bool TryAccept(out IStreamConnection? connection)
        {
            if (!inner.TryAccept(out IStreamConnection? raw))
            {
                connection = null;
                return false;
            }

            Interlocked.Increment(ref _accepted);
            var observed = new ObservedConnection(raw!, view);
            view.Accepted(observed);
            connection = observed;
            return true;
        }

        public SocketError TakeFailure() => inner.TakeFailure();

        public TrafficClassStatus SetTrafficClass(int dscp) => inner.SetTrafficClass(dscp);

        public void Dispose() => inner.Dispose();
    }

    // The client's log, with the time its first line was written.
    private sealed class StampedLog : StringWriter
    {
        private readonly Stopwatch _watch = Stopwatch.StartNew();
        private long _firstLineAt = -1;

        public TimeSpan FirstLineAt => TimeSpan.FromTicks(Interlocked.Read(ref _firstLineAt));

        public override void WriteLine(string? value)
        {
            Interlocked.CompareExchange(ref _firstLineAt, _watch.Elapsed.Ticks, -1);
            base.Write(value + "\n");
        }
    }

    private sealed class CountingSink : IFrameSink
    {
        private readonly VerifyingSink _inner = new(SinkChecks.Integrity);
        private int _frames;
        private long _dataShards;

        public int Frames => Volatile.Read(ref _frames);

        // The data shards the frames seen so far take on the wire.
        public long DataShards => Interlocked.Read(ref _dataShards);

        public void Start(int framesPerSecond) { }

        public FrameVerdict Frame(uint frameNumber, ReadOnlySpan<byte> bytes)
        {
            FrameVerdict verdict = _inner.Frame(frameNumber, bytes);
            if (verdict == FrameVerdict.Ok)
            {
                Interlocked.Increment(ref _frames);
                Interlocked.Add(ref _dataShards, Packetiser.Plan(bytes.Length, 0, false).Shards);
            }

            return verdict;
        }
    }

    // A host endpoint with a UDP socket and a TCP listener on the simulated networks, on its own thread, and a client
    // session in the media format that has not run yet.
    private sealed class Rig : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly LockedLog _hostLog = new();
        private readonly Thread _host;
        private readonly IDatagramSocket _clientSocket;
        private readonly IMonotonicClock _clock;

        public Rig(StreamParameters parameters, ClientTransportChoice choice, IMonotonicClock clock)
        {
            var keys = new PairedKeys();
            _clock = clock;
            Network = new SimulatedDatagramNetwork(clock);
            Streams = new SimulatedStreamNetwork(clock, Network);
            IDatagramSocket hostSocket = Network.Open(HostAddress);
            Host = new HostView(clock);
            Listener = new CountingListener(Streams.Listen(HostAddress), Host);
            var endpoint = new HostEndpoint(
                hostSocket,
                () =>
                {
                    var screen = new SimulatedScreen(clock);
                    return new ObservedLink(
                        new InProcessWorkerLink(
                            () => new SimulatedCapture(screen),
                            () => new ObservedEncoder(new ReferenceEncoder(screen.Clock, TimeSpan.Zero), Host),
                            screen.Clock
                        ),
                        Host
                    );
                },
                clock,
                _hostLog,
                keys.HostSecurity(),
                listener: Listener,
                readiness: Network.Readiness(hostSocket)
            );
            _host = new Thread(() => endpoint.Run(_stop.Token)) { IsBackground = true };
            _host.Start();
            _clientSocket = Network.Open(ClientAddress);
            var media = new SimulatedMedia(parameters);
            Session = new ClientSession(
                _clientSocket,
                HostAddress,
                parameters,
                Sink,
                media.Decoder,
                media.Presenter,
                media.Options,
                clock,
                TimeSpan.FromSeconds(60),
                keys.ClientSecurity()
            )
            {
                Transport = choice,
                OpenTcp = interrupt =>
                {
                    if (OpenDelayTicks > 0)
                    {
                        clock.WaitUntil(clock.Now + OpenDelayTicks, interrupt);
                    }

                    if (Streams.Connect(ClientAddress, HostAddress) is not { } connection)
                    {
                        return null;
                    }

                    var tracked = new TrackedConnection(connection, clock);
                    lock (Opened)
                    {
                        Opened.Add(tracked);
                    }

                    return tracked;
                },
                Readiness = Network.Readiness(_clientSocket),
                Log = Log,
            };
        }

        // How long the connect of OpenTcp blocks its caller, in clock ticks.
        public long OpenDelayTicks { get; init; }

        public SimulatedDatagramNetwork Network { get; }

        public SimulatedStreamNetwork Streams { get; }

        public CountingListener Listener { get; }

        public HostView Host { get; }

        // The TCP connections the client opened.
        public List<TrackedConnection> Opened { get; } = [];

        public StampedLog Log { get; } = new();

        public CountingSink Sink { get; } = new();

        public ClientSession Session { get; }

        public List<string> HostLines() => _hostLog.Lines();

        // For a failure message: second by second from `start`, the frames encoded, the lowest and highest encoder
        // target, and the most the send buffer held at a lease; then the host's rate lines.
        public string Describe(long start)
        {
            long second = _clock.Frequency;
            var text = new StringBuilder();
            ILookup<long, int> targets = Host.Targets().ToLookup(t => (t.At - start) / second, t => t.Kbps);
            ILookup<long, int> leases = Host.Leases().ToLookup(l => (l.At - start) / second, l => l.Queued);
            foreach (long s in targets.Select(g => g.Key).Order())
            {
                int queued = leases[s].DefaultIfEmpty().Max();
                text.Append(
                    CultureInfo.InvariantCulture,
                    $"{s} s: {targets[s].Count()} frames at {targets[s].Min()} to {targets[s].Max()} kbit/s, {queued} bytes queued\n"
                );
            }

            return text.AppendJoin('\n', HostLines().Where(l => l.Contains(" rate ", StringComparison.Ordinal))).ToString();
        }

        public void Dispose()
        {
            _stop.Cancel();
            Assert.True(_host.Join(TimeSpan.FromSeconds(5)));
            _clientSocket.Dispose();
            _stop.Dispose();
            Log.Dispose();
        }
    }
}
