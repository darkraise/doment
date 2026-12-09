using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Doment.Core;
using Doment.Core.Seams;
using Doment.Core.TestStream;
using Doment.Core.Transport;
using Doment.Host;
using Doment.Protocol.Media;
using Doment.Simulation;
using Doment.Worker;

namespace Doment.Client.Tests;

/// <summary>
/// Acceptance tests of the walking skeleton spec for the client and the host and client together (A4, A8, A11, A14,
/// A17, A24, A26). Scripted datagrams are written byte by byte from section 4 of the spec.
/// </summary>
[Collection(ClientGroup.Name)]
public sealed class WalkingSkeletonAcceptance
{
    private static readonly IPEndPoint HostAddress = new(IPAddress.Parse("10.0.0.1"), 9300);
    private static readonly IPEndPoint ClientAddress = new(IPAddress.Parse("10.0.0.2"), 40001);
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(10);

    // The zero-allocation windows count frames that got through, but a thread that wakes late (a CPU-throttled runner)
    // makes the capture skip every frame it has passed, so a fixed run can end before a window closes. A17 stops once
    // its windows close; the budget only bounds the run (50 s at 120 fps).
    private const uint SteadyWindowFrameBudget = 6000;

    private const byte TypeControl = 42;
    private const byte TypeMedia = 43;
    private const byte TypeTiming = 44;
    private const byte TypeKeepalive = 49;
    private const byte KindStreamBusy = 3;
    private const byte KindBye = 5;

    private sealed class TimedLog : TextWriter
    {
        private readonly Lock _gate = new();
        private readonly StringBuilder _pending = new();
        private readonly List<(string Line, long At)> _lines = [];

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            lock (_gate)
            {
                if (value == '\n')
                {
                    _lines.Add((_pending.ToString().TrimEnd('\r'), Stopwatch.GetTimestamp()));
                    _pending.Clear();
                }
                else
                {
                    _pending.Append(value);
                }
            }
        }

        public List<string> Lines()
        {
            lock (_gate)
            {
                return [.. _lines.Select(l => l.Line)];
            }
        }

        public (string Line, long At) WaitFor(Func<string, bool> match, TimeSpan timeout)
        {
            var watch = Stopwatch.StartNew();
            while (true)
            {
                lock (_gate)
                {
                    foreach ((string line, long at) in _lines)
                    {
                        if (match(line))
                        {
                            return (line, at);
                        }
                    }
                }

                if (watch.Elapsed > timeout)
                {
                    throw new TimeoutException("no matching line in:\n" + string.Join('\n', Lines()));
                }

                Thread.Sleep(2);
            }
        }
    }

    // Connections log close lines too; these tests read the session's.
    private static bool IsClose(string line) =>
        line.StartsWith("session ", StringComparison.Ordinal) && line.Contains(" close peer ", StringComparison.Ordinal);

    private static Func<IMediaLink> SimulatedLinks(ScreenFaults? faults = null) =>
        () =>
        {
            var screen = new SimulatedScreen(SystemClock.Instance, faults);
            return new InProcessWorkerLink(
                () => new SimulatedCapture(screen),
                () => new SimulatedEncoder(screen.Clock, TimeSpan.Zero),
                screen.Clock
            );
        };

    private sealed class Pair : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Thread _thread;
        private SecureRelay? _relay;

        public Pair(Func<IMediaLink> links)
        {
            var endpoint = new HostEndpoint(Network.Open(HostAddress), links, SystemClock.Instance, Log, Keys.HostSecurity());
            _thread = new Thread(() => endpoint.Run(_stop.Token)) { IsBackground = true };
            _thread.Start();
        }

        public SimulatedDatagramNetwork Network { get; } = new();

        public TimedLog Log { get; } = new();

        public PairedKeys Keys { get; } = new();

        // A drop rule reads plaintext, so the client then reaches the host through a relay that opens both directions.
        public void Drop(IPEndPoint from, IPEndPoint to, DropRule rule)
        {
            Assert.Equal(from.Equals(HostAddress) ? ClientAddress : HostAddress, to);
            _relay ??= new SecureRelay(Network, ClientAddress, HostAddress, Keys);
            _relay.Drop(from.Equals(HostAddress), rule);
        }

        public ClientResult RunClient(StreamParameters parameters, IFrameSink? sink = null, TimeSpan? timeout = null)
        {
            using IDatagramSocket socket = Network.Open(_relay is null ? ClientAddress : SecureRelay.ClientAddress);
            var media = new SimulatedMedia(parameters);
            var session = new ClientSession(
                socket,
                _relay is null ? HostAddress : SecureRelay.Address,
                parameters,
                sink ?? new VerifyingSink(SinkChecks.Integrity),
                media.Decoder,
                media.Presenter,
                media.Options,
                SystemClock.Instance,
                timeout ?? TimeSpan.FromSeconds(60),
                Keys.ClientSecurity()
            );
            return session.Run(CancellationToken.None);
        }

        public void Dispose()
        {
            _relay?.Dispose();
            _stop.Cancel();
            Assert.True(_thread.Join(TimeSpan.FromSeconds(10)), "the host did not return after its stop token was cancelled");
            _stop.Dispose();
        }
    }

    private static bool IsType(ReadOnlySpan<byte> plaintext, MediaType type) =>
        MediaParser.Parse(plaintext, out MediaMessage message) == MediaRejection.None && message.Type == type;

    // True for a Control datagram that carries a record of this kind.
    private static bool Carries(ReadOnlySpan<byte> plaintext, RecordKind kind)
    {
        if (MediaParser.Parse(plaintext, out MediaMessage message) != MediaRejection.None || message.Type != MediaType.Control)
        {
            return false;
        }

        var reader = new RecordReader(message.Records);
        while (reader.Next(out ControlRecord record, out bool done) == MediaRejection.None && !done)
        {
            if (record.Kind == kind)
            {
                return true;
            }
        }

        return false;
    }

    // The end reason of the StreamEnd record a Control datagram carries, or -1 when it carries none.
    private static int EndReasonOf(ReadOnlySpan<byte> plaintext)
    {
        if (MediaParser.Parse(plaintext, out MediaMessage message) != MediaRejection.None || message.Type != MediaType.Control)
        {
            return -1;
        }

        var reader = new RecordReader(message.Records);
        while (reader.Next(out ControlRecord record, out bool done) == MediaRejection.None && !done)
        {
            if (record.Kind == RecordKind.StreamEnd)
            {
                return (int)record.End;
            }
        }

        return -1;
    }

    // The sequence number of a Control datagram, which a resend keeps.
    private static uint ControlSequenceOf(ReadOnlySpan<byte> plaintext) =>
        (uint)((plaintext[4] << 24) | (plaintext[5] << 16) | (plaintext[6] << 8) | plaintext[7]);

    // ---------------------------------------------------------------------------------------------------------
    // A4

    [Fact]
    public void a4_a_client_whose_first_two_hellos_are_dropped_still_gets_an_accept_and_completes()
    {
        using var pair = new Pair(SimulatedLinks());
        int hellos = 0;
        pair.Drop(
            ClientAddress,
            HostAddress,
            (d, _) => Carries(d, RecordKind.StreamRequest) && Interlocked.Increment(ref hellos) <= 2
        );
        var parameters = new StreamParameters(30, 60, 64, 64);

        ClientResult result = pair.RunClient(parameters);

        Assert.True(Volatile.Read(ref hellos) >= 3);
        Assert.True(result.Accepted);
        Assert.True(result.Ended);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(0, result.Corrupt);
        Assert.True(result.Complete >= 1);
    }

    [Fact]
    public void a4_a_host_whose_first_five_ends_are_dropped_still_receives_a_bye_and_closes_end_bye()
    {
        using var pair = new Pair(SimulatedLinks());
        int ends = 0;
        pair.Drop(HostAddress, ClientAddress, (d, _) => EndReasonOf(d) >= 0 && Interlocked.Increment(ref ends) <= 5);

        ClientResult result = pair.RunClient(new StreamParameters(30, 60, 64, 64));

        Assert.True(result.Ended);
        Assert.Equal(0, result.ExitCode);
        (string close, _) = pair.Log.WaitFor(IsClose, Generous);
        Assert.Contains(" end bye ", close, StringComparison.Ordinal);
        Assert.True(Volatile.Read(ref ends) >= 6);
    }

    [Fact]
    public void a4_a_client_whose_first_bye_is_dropped_answers_the_next_end_and_the_host_closes_end_bye()
    {
        using var pair = new Pair(SimulatedLinks());
        int byes = 0;
        pair.Drop(ClientAddress, HostAddress, (d, _) => Carries(d, RecordKind.Bye) && Interlocked.Increment(ref byes) == 1);

        ClientResult result = pair.RunClient(new StreamParameters(30, 60, 64, 64));

        Assert.True(result.Ended);
        Assert.Equal(0, result.ExitCode);
        (string close, _) = pair.Log.WaitFor(IsClose, Generous);
        Assert.Contains(" end bye ", close, StringComparison.Ordinal);
        Assert.True(Volatile.Read(ref byes) >= 2, $"{byes} Byes were sent");
    }

    // Superseded by the media transport spec, section 7: a client sends a Keepalive only after 500 ms without sending
    // anything, so a streaming client sends none. What it sends on a timer is the Probe every 200 ms, and this drops
    // every second one.
    [Fact]
    public void a4_a_session_where_every_second_keepalive_is_dropped_runs_to_ended_true_and_never_closes_client_lost()
    {
        using var pair = new Pair(SimulatedLinks());
        int keepalives = 0;
        pair.Drop(
            ClientAddress,
            HostAddress,
            (d, _) => IsType(d, MediaType.Probe) && Interlocked.Increment(ref keepalives) % 2 == 0
        );

        ClientResult result = pair.RunClient(new StreamParameters(300, 60, 64, 64));

        Assert.True(result.Ended);
        Assert.Equal(0, result.ExitCode);
        pair.Log.WaitFor(IsClose, Generous);
        Assert.DoesNotContain(pair.Log.Lines(), l => l.Contains("client-lost", StringComparison.Ordinal));
        Assert.True(Volatile.Read(ref keepalives) >= 6, $"{keepalives} probes in a 5 second stream");
    }

    // Rewritten for the media transport spec, section 7 and A17: the host closes `no-bye` 2 s after the client
    // acknowledged its StreamEnd. A client's Bye usually travels in the Control datagram that carries that
    // acknowledgement, and then a host that never receives it has an unacknowledged StreamEnd and closes
    // `control-timeout` 10 s after it first sent it.
    [Fact]
    public void a4_a_host_that_receives_no_bye_closes_end_no_bye_2_to_3_seconds_after_the_worker_ended()
    {
        using var pair = new Pair(SimulatedLinks());
        long firstEnd = 0;
        pair.Drop(
            HostAddress,
            ClientAddress,
            (d, _) =>
            {
                if (EndReasonOf(d) >= 0)
                {
                    Interlocked.CompareExchange(ref firstEnd, Stopwatch.GetTimestamp(), 0);
                }

                return false;
            }
        );
        pair.Drop(ClientAddress, HostAddress, (d, _) => Carries(d, RecordKind.Bye));

        ClientResult result = pair.RunClient(new StreamParameters(10, 60, 64, 64));

        Assert.True(result.Ended);
        (string close, long closedAt) = pair.Log.WaitFor(IsClose, TimeSpan.FromSeconds(15));
        double seconds = (closedAt - Volatile.Read(ref firstEnd)) / (double)Stopwatch.Frequency;
        if (close.Contains(" end no-bye ", StringComparison.Ordinal))
        {
            // The client acknowledged the StreamEnd in a datagram of its own, before it queued its Bye.
            Assert.InRange(seconds, 2.0, 3.0);
        }
        else
        {
            Assert.True(close.Contains(" end control-timeout ", StringComparison.Ordinal), $"{close} after {seconds} s");
            Assert.InRange(seconds, 9.0, 11.0);
        }
    }

    // ---------------------------------------------------------------------------------------------------------
    // A8, client side

    private static byte[] Header(byte type, int total, byte version = 1)
    {
        var d = new byte[total];
        d[0] = 0x44;
        d[1] = 0x4D;
        d[2] = version;
        d[3] = type;
        return d;
    }

    private static void U32(byte[] d, int at, uint value)
    {
        d[at] = (byte)(value >> 24);
        d[at + 1] = (byte)(value >> 16);
        d[at + 2] = (byte)(value >> 8);
        d[at + 3] = (byte)value;
    }

    private static void U16(byte[] d, int at, int value)
    {
        d[at] = (byte)(value >> 8);
        d[at + 1] = (byte)value;
    }

    // A Control datagram outside the host's own stream, holding the given record bytes.
    private static byte[] ControlOf(uint sequence, params byte[] records)
    {
        byte[] d = Header(TypeControl, 12 + records.Length);
        U32(d, 4, sequence);
        records.CopyTo(d, 12);
        return d;
    }

    private static byte[] TimingOf(byte outcome)
    {
        byte[] d = Header(TypeTiming, 33);
        d[8] = outcome;
        return d;
    }

    // The first Media packet of frame 0, a key frame in one block.
    private static byte[] MediaOf(byte dataShards, byte parityShards, uint frameBytes, int shardBytes)
    {
        byte[] d = Header(TypeMedia, 24 + shardBytes);
        d[9] = 1;
        d[11] = dataShards;
        d[12] = parityShards;
        d[13] = 1;
        U32(d, 18, frameBytes);
        U16(d, 22, shardBytes);
        return d;
    }

    private static byte[] WrongMagic()
    {
        byte[] d = Header(TypeTiming, 33);
        d[1] = 0x4E;
        return d;
    }

    // One identifier per rejection a client counts on the media path (media transport spec, section 12). Version 0's
    // identifiers left with its messages: what replaces accept-bounds, busy-reason, end-reason, the fragment
    // identifiers, frame-size and frame-number is the record and Media rules below, and a version-0 plaintext itself
    // is `version`.
    public static TheoryData<string> ClientRejections =>
        [
            "short",
            "magic",
            "version",
            "type",
            "length",
            "timing-outcome",
            "media-k",
            "control-record-length",
            "control-record-kind",
            "control-record-size",
            "control-sequence",
            "media-inconsistent",
            "accept-mismatch",
        ];

    private static byte[] BadDatagram(string identifier) =>
        identifier switch
        {
            "short" => [0x44, 0x4D, 1],
            "magic" => WrongMagic(),
            "version" => Header(5, 21, version: 0),
            "type" => Header(50, 8),
            "length" => Header(TypeKeepalive, 5),
            "timing-outcome" => TimingOf(4),
            "media-k" => MediaOf(0, 0, 10, 10),
            "control-record-length" => ControlOf(1000, KindStreamBusy, 0, 9),
            "control-record-kind" => ControlOf(1000, 9, 0, 0),
            "control-record-size" => ControlOf(1000, KindStreamBusy, 0, 2, 1, 1),
            "control-sequence" => ControlOf(0, KindBye, 0, 0),
            "media-inconsistent" => MediaOf(4, 1, 6000, 1000),
            _ => throw new ArgumentOutOfRangeException(nameof(identifier), identifier, null),
        };

    [Theory]
    [MemberData(nameof(ClientRejections))]
    public void a8_a_client_fed_one_rejected_datagram_mid_session_counts_it_and_ends_normally(string identifier)
    {
        var parameters = new StreamParameters(3, 60, 64, 64);
        using var pair = new ScriptedPair(parameters, TimeSpan.FromSeconds(60));
        pair.Host.WaitFor(RecordKind.StreamRequest, Generous);

        if (identifier == "accept-mismatch")
        {
            pair.Host.Accept(parameters with { Frames = 4 });
        }

        pair.Host.Accept(parameters);
        if (identifier != "accept-mismatch")
        {
            pair.Host.Raw(BadDatagram(identifier));
        }

        pair.Host.End(0, 0);
        pair.Host.WaitFor(RecordKind.Bye, Generous);
        ClientResult result = pair.Finish(Generous);

        Assert.True(result.Accepted);
        Assert.True(result.Ended);
        Assert.Equal(0, result.ExitCode);
        KeyValuePair<string, long> counted = Assert.Single(result.Rejected);
        Assert.Equal(identifier, counted.Key);
        Assert.Equal(1, counted.Value);
        using JsonDocument json = JsonDocument.Parse(result.ToJson());
        Assert.Equal(1, json.RootElement.GetProperty("rejected").GetProperty(identifier).GetInt64());
    }

    private sealed class ClientRunner(SimulatedDatagramNetwork network, PairedKeys keys)
    {
        public ClientResult Run(StreamParameters parameters)
        {
            using IDatagramSocket socket = network.Open(ClientAddress);
            var media = new SimulatedMedia(parameters);
            return new ClientSession(
                socket,
                HostAddress,
                parameters,
                new VerifyingSink(SinkChecks.Integrity),
                media.Decoder,
                media.Presenter,
                media.Options,
                SystemClock.Instance,
                TimeSpan.FromSeconds(60),
                keys.ClientSecurity()
            ).Run(CancellationToken.None);
        }
    }

    // ---------------------------------------------------------------------------------------------------------
    // A11

    [Fact]
    public void a11_when_the_host_stops_sending_mid_stream_the_client_sends_a_bye_and_exits_3_3_to_4_seconds_later()
    {
        var parameters = new StreamParameters(600, 60, 64, 64);
        using var pair = new ScriptedPair(parameters, TimeSpan.FromSeconds(60));
        pair.Host.WaitFor(RecordKind.StreamRequest, Generous);
        pair.Host.Accept(parameters);

        // Read before the last frame goes out: the host waits a moment after each frame.
        long lastSent = 0;
        for (uint i = 0; i < 4; i++)
        {
            lastSent = Stopwatch.GetTimestamp();
            pair.Host.Frame(i);
        }

        ClientResult result = pair.Finish(TimeSpan.FromSeconds(8));
        long returnedAt = Stopwatch.GetTimestamp();

        Assert.Equal(3, result.ExitCode);
        Assert.False(result.Ended);
        Assert.True(result.Accepted);
        double seconds = (returnedAt - lastSent) / (double)Stopwatch.Frequency;
        Assert.InRange(seconds, 3.0, 4.0);
        Thread.Sleep(100);
        Assert.Equal(1, pair.Host.Count(RecordKind.Bye));
    }

    [Fact]
    public void a11_a_timeout_of_1_second_on_a_longer_stream_sends_one_bye_and_exits_3_with_ended_false()
    {
        using var pair = new Pair(SimulatedLinks());
        // A resend of the Control datagram that carries the Bye is the same Bye: it keeps its sequence number.
        var gate = new Lock();
        var byes = new HashSet<uint>();
        pair.Drop(
            ClientAddress,
            HostAddress,
            (d, _) =>
            {
                if (Carries(d, RecordKind.Bye))
                {
                    lock (gate)
                    {
                        byes.Add(ControlSequenceOf(d));
                    }
                }

                return false;
            }
        );

        var watch = Stopwatch.StartNew();
        ClientResult result = pair.RunClient(new StreamParameters(600, 60, 64, 64), timeout: TimeSpan.FromSeconds(1));
        watch.Stop();

        Assert.Equal(3, result.ExitCode);
        Assert.False(result.Ended);
        Assert.True(result.Accepted);
        Assert.InRange(watch.Elapsed.TotalSeconds, 0.9, 3.0);
        pair.Log.WaitFor(IsClose, Generous);
        lock (gate)
        {
            Assert.Single(byes);
        }
    }

    // ---------------------------------------------------------------------------------------------------------
    // A14

    private sealed class SlowLink(InProcessWorkerLink inner) : IMediaLink
    {
        private bool _afterOutcome;

        public EndReason? EndReason => inner.EndReason;

        public long RingDrops => inner.RingDrops;

        public int Recreations => inner.Recreations;

        public long EncodeFailures => inner.EncodeFailures;

        public MediaStartStatus Start(CaptureFormat format, uint frames, int slotBytes) => inner.Start(format, frames, slotBytes);

        public void Request(in EncoderRequest request) => inner.Request(request);

        public RingTake Take(TimeSpan timeout, CancellationToken stop, out RingLease lease)
        {
            // An outcome is no frame to send, so the take after one is not delayed.
            if (!_afterOutcome)
            {
                Thread.Sleep(100);
            }

            RingTake take = inner.Take(timeout, stop, out lease);
            _afterOutcome = take == RingTake.Outcome;
            return take;
        }

        public void Release(in RingLease lease) => inner.Release(lease);

        public void Stop() => inner.Stop();

        public void Dispose() => inner.Dispose();
    }

    [Fact]
    public void a14_a_drop_count_reaches_the_client_as_ring_drops_through_end()
    {
        using var pair = new Pair(() =>
        {
            var screen = new SimulatedScreen(SystemClock.Instance);
            return new SlowLink(
                new InProcessWorkerLink(
                    () => new SimulatedCapture(screen),
                    () => new SimulatedEncoder(screen.Clock, TimeSpan.Zero),
                    screen.Clock
                )
            );
        });

        ClientResult result = pair.RunClient(new StreamParameters(60, 60, 64, 64));

        Assert.True(result.Ended);
        Assert.True(result.RingDrops >= 1, $"ringDrops {result.RingDrops}");
        (string close, _) = pair.Log.WaitFor(IsClose, Generous);
        Assert.Contains($" ringDrops {result.RingDrops} ", close, StringComparison.Ordinal);
        using JsonDocument json = JsonDocument.Parse(result.ToJson());
        Assert.Equal(result.RingDrops, json.RootElement.GetProperty("ringDrops").GetInt64());
    }

    // ---------------------------------------------------------------------------------------------------------
    // A17

    [Fact]
    public void a17_the_worker_sender_and_client_receive_threads_allocate_0_bytes_over_frames_100_to_1100()
    {
        // The media worker's own thread, on a worker of the ring and the capture alone.
        const int Width = 64;
        const int Height = 64;
        var screen = new SimulatedScreen(SystemClock.Instance);
        // Slots hold a key frame of the reference encoder: four times 20,000 kbit/s at 120 frames per second.
        using var ring = new MediaRing(8, 4 * 20_833);
        using var worker = new MediaWorker(
            () => new SimulatedCapture(screen),
            () => new SimulatedEncoder(screen.Clock, TimeSpan.Zero),
            screen.Clock,
            ring,
            new CaptureFormat(Width, Height, 120),
            SteadyWindowFrameBudget
        );
        Assert.Equal(MediaStartStatus.Ok, worker.Start());
        while (
            worker.SteadyAllocatedBytes is null
            && ring.Take(Generous, CancellationToken.None, out RingLease lease) == RingTake.Lease
        )
        {
            ring.Release(lease);
        }

        worker.Stop();
        Assert.NotNull(worker.SteadyAllocatedBytes);
        Assert.True(
            worker.SteadyAllocatedBytes == 0,
            $"media worker thread allocated {worker.SteadyAllocatedBytes} bytes over frames 100 to 1,100"
        );

        // The host's sender thread and the client's receive thread, over loopback UDP.
        UdpDatagramSocket hostSocket = UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0));
        var hostAddress = (IPEndPoint)new IPEndPoint(IPAddress.Any, 0).Create(hostSocket.LocalAddress);
        var log = new TimedLog();
        var keys = new PairedKeys();
        using var stop = new CancellationTokenSource();
        var endpoint = new HostEndpoint(hostSocket, SimulatedLinks(), SystemClock.Instance, log, keys.HostSecurity());
        var hostThread = new Thread(() => endpoint.Run(stop.Token)) { IsBackground = true };
        hostThread.Start();
        // A fixed rate: a `rate` line, which the sender thread writes when the target moves, is not steady state.
        var parameters = new StreamParameters(SteadyWindowFrameBudget, 120, 64, 64, 8000, 8000);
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
            TimeSpan.FromSeconds(60),
            keys.ClientSecurity()
        );

        using var windowsClosed = new CancellationTokenSource();
        var watcher = new Thread(() =>
        {
            while (!windowsClosed.IsCancellationRequested)
            {
                if (
                    endpoint.SenderSteadyAllocatedBytes is not null
                    && session.ReceiveSteadyAllocatedBytes is not null
                    && endpoint.ReceiveSteadyAllocatedBytes is not null
                    && session.MainSteadyAllocatedBytes is not null
                    && session.PresentSteadyAllocatedBytes is not null
                )
                {
                    windowsClosed.Cancel();
                }

                Thread.Sleep(50);
            }
        })
        {
            IsBackground = true,
        };
        watcher.Start();
        ClientResult result = session.Run(windowsClosed.Token);
        windowsClosed.Cancel();
        watcher.Join();
        log.WaitFor(IsClose, Generous);
        stop.Cancel();
        Assert.True(hostThread.Join(TimeSpan.FromSeconds(10)));

        Assert.True(result.Accepted);
        Assert.NotNull(endpoint.SenderSteadyAllocatedBytes);
        Assert.True(
            endpoint.SenderSteadyAllocatedBytes == 0,
            $"host sender thread allocated {endpoint.SenderSteadyAllocatedBytes} bytes over frames 100 to 1,100"
        );
        Assert.NotNull(session.ReceiveSteadyAllocatedBytes);
        Assert.True(
            session.ReceiveSteadyAllocatedBytes == 0,
            $"client receive thread allocated {session.ReceiveSteadyAllocatedBytes} bytes over frames 100 to 1,100"
        );
        // This spec's A13 over the same span: the host's receive thread answering Probes, the client's main thread
        // sending them, and the present thread over refreshes 100 to 1,100.
        Assert.NotNull(endpoint.ReceiveSteadyAllocatedBytes);
        Assert.True(
            endpoint.ReceiveSteadyAllocatedBytes == 0,
            $"host receive thread allocated {endpoint.ReceiveSteadyAllocatedBytes} bytes over frames 100 to 1,100"
        );
        Assert.NotNull(session.MainSteadyAllocatedBytes);
        Assert.True(
            session.MainSteadyAllocatedBytes == 0,
            $"client main thread allocated {session.MainSteadyAllocatedBytes} bytes over frames 100 to 1,100"
        );
        Assert.NotNull(session.PresentSteadyAllocatedBytes);
        Assert.True(
            session.PresentSteadyAllocatedBytes == 0,
            $"client present thread allocated {session.PresentSteadyAllocatedBytes} bytes over frames 100 to 1,100"
        );
    }

    // ---------------------------------------------------------------------------------------------------------
    // A24

    private sealed class FlippingSink(uint flipFrame) : IFrameSink
    {
        private readonly VerifyingSink _inner = new(SinkChecks.Integrity);

        public void Start(int framesPerSecond) { }

        public FrameVerdict Frame(uint frameNumber, ReadOnlySpan<byte> bytes)
        {
            if (frameNumber != flipFrame)
            {
                return _inner.Frame(frameNumber, bytes);
            }

            byte[] changed = bytes.ToArray();
            changed[17] ^= 0x01;
            return _inner.Frame(frameNumber, changed);
        }
    }

    // The thirteen fields of walking-skeleton A24, the six the media transport spec adds (section 10), then the media
    // sources spec's two (section 7).
    private static readonly string[] Fields =
    [
        "session",
        "peer",
        "requested",
        "accepted",
        "complete",
        "incomplete",
        "late",
        "missing",
        "corrupt",
        "outOfOrder",
        "ringDrops",
        "rejected",
        "ended",
        "transport",
        "keyFrames",
        "recoveryFrames",
        "fecRecoveredFrames",
        "referenceLost",
        "congestionSkips",
        "sink",
        "firstRefusal",
    ];

    private static void AssertSummary(ClientResult result)
    {
        string line = result.ToJson();
        Assert.DoesNotContain('\n', line);
        using JsonDocument document = JsonDocument.Parse(line);
        JsonElement root = document.RootElement;
        Assert.Equal(JsonValueKind.Object, root.ValueKind);
        Assert.Equal(
            Fields.Order(StringComparer.Ordinal),
            root.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)
        );
        Assert.Equal(21, root.EnumerateObject().Count());
        Assert.Matches("^[0-9a-f]{8}$", root.GetProperty("session").GetString());
        Assert.Matches(@"^\d+\.\d+\.\d+\.\d+:\d+$", root.GetProperty("peer").GetString());
        foreach (
            string number in new[]
            {
                "requested",
                "complete",
                "incomplete",
                "late",
                "missing",
                "corrupt",
                "outOfOrder",
                "ringDrops",
                "keyFrames",
                "recoveryFrames",
                "fecRecoveredFrames",
                "referenceLost",
                "congestionSkips",
            }
        )
        {
            Assert.Equal(JsonValueKind.Number, root.GetProperty(number).ValueKind);
        }

        Assert.True(root.GetProperty("accepted").ValueKind is JsonValueKind.True or JsonValueKind.False);
        Assert.True(root.GetProperty("ended").ValueKind is JsonValueKind.True or JsonValueKind.False);
        Assert.Equal(JsonValueKind.Object, root.GetProperty("rejected").ValueKind);
        Assert.Contains(root.GetProperty("transport").GetString(), new[] { "udp", "tcp" });
        long requested = root.GetProperty("requested").GetInt64();
        Assert.Equal(
            requested - root.GetProperty("complete").GetInt64() - root.GetProperty("incomplete").GetInt64(),
            root.GetProperty("missing").GetInt64()
        );
    }

    [Fact]
    public void a24_the_summary_is_one_json_line_of_thirteen_fields_and_a_clean_session_exits_0()
    {
        using var pair = new Pair(SimulatedLinks());

        ClientResult result = pair.RunClient(new StreamParameters(60, 60, 64, 64));

        Assert.Equal(0, result.ExitCode);
        AssertSummary(result);
        using JsonDocument document = JsonDocument.Parse(result.ToJson());
        Assert.Equal(60, document.RootElement.GetProperty("requested").GetInt64());
        Assert.True(document.RootElement.GetProperty("accepted").GetBoolean());
        Assert.True(document.RootElement.GetProperty("ended").GetBoolean());
        Assert.Equal("10.0.0.1:9300", document.RootElement.GetProperty("peer").GetString());
    }

    [Fact]
    public void a24_one_corrupt_frame_exits_1_even_though_end_arrived()
    {
        using var pair = new Pair(SimulatedLinks());
        var parameters = new StreamParameters(60, 60, 64, 64);

        ClientResult result = pair.RunClient(parameters, new FlippingSink(flipFrame: 2));

        Assert.True(result.Ended);
        Assert.Equal(1, result.Corrupt);
        Assert.Equal(1, result.ExitCode);
        AssertSummary(result);
    }

    [Fact]
    public void a24_a_stall_exits_3_and_prints_the_summary()
    {
        var parameters = new StreamParameters(10, 60, 64, 64);
        using var pair = new ScriptedPair(parameters, TimeSpan.FromSeconds(60));
        pair.Host.WaitFor(RecordKind.StreamRequest, Generous);
        pair.Host.Accept(parameters);

        ClientResult result = pair.Finish(TimeSpan.FromSeconds(10));

        Assert.Equal(3, result.ExitCode);
        Assert.False(result.Ended);
        AssertSummary(result);
    }

    [Fact]
    public void a24_no_answer_exits_4_with_accepted_false_and_prints_the_summary()
    {
        var network = new SimulatedDatagramNetwork();
        var keys = new PairedKeys();
        using IDatagramSocket host = network.Open(HostAddress);
        var parameters = new StreamParameters(10, 60, 64, 64);

        ClientResult result = new ClientRunner(network, keys).Run(parameters);

        Assert.Equal(4, result.ExitCode);
        Assert.False(result.Accepted);
        Assert.False(result.Ended);
        AssertSummary(result);
    }

    [Fact]
    public void a24_busy_exits_5_and_prints_the_summary()
    {
        using var pair = new Pair(SimulatedLinks(new ScreenFaults(StartUnavailable: true)));

        ClientResult result = pair.RunClient(new StreamParameters(10, 60, 64, 64));

        Assert.Equal(5, result.ExitCode);
        Assert.Equal(BusyReason.CaptureUnavailable, result.Busy);
        AssertSummary(result);
    }

    // ---------------------------------------------------------------------------------------------------------
    // A26

    private sealed class FakeLink(MediaStartStatus start, uint publish = 5, EndReason end = Protocol.Media.EndReason.Done)
        : IMediaLink
    {
        private MediaRing? _ring;
        private Thread? _producer;
        private volatile bool _stopped;
        private EndReason? _endReason;

        public EndReason? EndReason => _endReason;

        public long RingDrops => _ring?.Drops ?? 0;

        public int Recreations => 0;

        public long EncodeFailures { get; set; }

        public void Request(in EncoderRequest request) { }

        public MediaStartStatus Start(CaptureFormat format, uint frames, int slotBytes)
        {
            if (start != MediaStartStatus.Ok)
            {
                return start;
            }

            var ring = new MediaRing(8, slotBytes);
            _ring = ring;
            _producer = new Thread(() =>
            {
                for (uint i = 0; i < publish && !_stopped; i++)
                {
                    Thread.Sleep(1000 / format.FramesPerSecond);
                    if (ring.TryAcquire(out RingSlot slot))
                    {
                        // Every frame is a small key frame, so no frame needs another to verify.
                        int length = Math.Min(slot.Bytes.Length, 1024);
                        ReferenceFrames.Write(i, i, FrameKind.Key, slot.Bytes[..length]);
                        ring.Publish(in slot, i, length, true, true, 0, 0);
                    }
                }

                ring.Complete(_stopped ? Protocol.Media.EndReason.Stopped : end);
            })
            {
                IsBackground = true,
            };
            _producer.Start();
            return MediaStartStatus.Ok;
        }

        public RingTake Take(TimeSpan timeout, CancellationToken stop, out RingLease lease)
        {
            RingTake take = _ring!.Take(timeout, stop, out lease);
            if (take == RingTake.End)
            {
                _endReason = _ring.Ended;
            }

            return take;
        }

        public void Release(in RingLease lease) => _ring!.Release(lease);

        public void Stop()
        {
            _stopped = true;
            _producer?.Join();
        }

        public void Dispose()
        {
            Stop();
            _ring?.Dispose();
        }
    }

    [Theory]
    [InlineData("fake-unsupported", 2, 2)]
    [InlineData("encoder-unsupported", 2, 2)]
    [InlineData("simulated-unavailable", 3, 3)]
    [InlineData("fake-unavailable", 3, 3)]
    public void a26_a_capture_that_cannot_start_gives_busy_and_the_client_exits_5(string setup, int busy, int expectedReason)
    {
        Func<IMediaLink> links = setup switch
        {
            "fake-unsupported" => () => new FakeLink(MediaStartStatus.Unsupported),
            "encoder-unsupported" => () =>
            {
                var screen = new SimulatedScreen(SystemClock.Instance);
                var faults = new CodecFaults { StartStatus = CodecStatus.Unsupported };
                return new InProcessWorkerLink(
                    () => new SimulatedCapture(screen),
                    () => new SimulatedEncoder(screen.Clock, TimeSpan.Zero, faults),
                    screen.Clock
                );
            },
            "simulated-unavailable" => SimulatedLinks(new ScreenFaults(StartUnavailable: true)),
            "fake-unavailable" => () => new FakeLink(MediaStartStatus.Unavailable),
            _ => throw new ArgumentOutOfRangeException(nameof(setup), setup, null),
        };
        using var pair = new Pair(links);

        ClientResult result = pair.RunClient(new StreamParameters(30, 60, 64, 64));

        Assert.Equal(5, result.ExitCode);
        Assert.False(result.Ended);
        Assert.Equal((BusyReason)expectedReason, result.Busy);
        pair.Log.WaitFor(l => l.StartsWith($"busy {busy} peer 10.0.0.2:40001", StringComparison.Ordinal), Generous);
        Assert.DoesNotContain(
            pair.Log.Lines(),
            l => l.StartsWith("session ", StringComparison.Ordinal) && l.Contains(" open peer ", StringComparison.Ordinal)
        );
    }

    [Theory]
    [InlineData("fake-device-lost", "device-lost", 3)]
    [InlineData("simulated-device-lost", "device-lost", 3)]
    [InlineData("fake-stalled", "capture-stalled", 4)]
    [InlineData("simulated-timeout-only", "capture-stalled", 4)]
    public void a26_a_mid_stream_failure_ends_with_that_reason_and_the_client_ends(string setup, string reason, int reasonByte)
    {
        Func<IMediaLink> links = setup switch
        {
            "fake-device-lost" => () => new FakeLink(MediaStartStatus.Ok, 5, Protocol.Media.EndReason.DeviceLost),
            "fake-stalled" => () => new FakeLink(MediaStartStatus.Ok, 5, Protocol.Media.EndReason.CaptureStalled),
            "simulated-device-lost" => SimulatedLinks(new ScreenFaults(LoseDeviceAlways: true)),
            "simulated-timeout-only" => SimulatedLinks(new ScreenFaults(TimeoutOnly: true)),
            _ => throw new ArgumentOutOfRangeException(nameof(setup), setup, null),
        };
        using var pair = new Pair(links);
        long acceptAt = 0;
        long endAt = 0;
        int endReasonByte = -1;
        pair.Drop(
            HostAddress,
            ClientAddress,
            (d, _) =>
            {
                Interlocked.CompareExchange(ref acceptAt, Stopwatch.GetTimestamp(), 0);
                int end = EndReasonOf(d);
                if (end >= 0 && Interlocked.CompareExchange(ref endAt, Stopwatch.GetTimestamp(), 0) == 0)
                {
                    endReasonByte = end;
                }

                return false;
            }
        );

        ClientResult result = pair.RunClient(new StreamParameters(30, 60, 64, 64));

        Assert.True(result.Ended);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(reasonByte, endReasonByte);
        pair.Log.WaitFor(l => l == $"worker {reason}", Generous);
        (string close, _) = pair.Log.WaitFor(IsClose, Generous);
        Assert.EndsWith($" worker {reason}", close, StringComparison.Ordinal);
        if (reason == "capture-stalled" && setup == "simulated-timeout-only")
        {
            double seconds = (Volatile.Read(ref endAt) - Volatile.Read(ref acceptAt)) / (double)Stopwatch.Frequency;
            Assert.InRange(seconds, 1.0, 2.0);
        }
    }
}
