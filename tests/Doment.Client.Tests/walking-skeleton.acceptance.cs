using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Doment.Core;
using Doment.Core.Seams;
using Doment.Core.Transport;
using Doment.Host;
using Doment.Protocol.Media;
using Doment.Protocol.Skeleton;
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

    private const byte Hello = 1;
    private const byte Accept = 2;
    private const byte Busy = 3;
    private const byte Fragment = 4;
    private const byte End = 5;
    private const byte Bye = 6;
    private const byte Keepalive = 7;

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
                sink ?? new VerifyingSink(parameters),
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

    private static byte TypeOf(ReadOnlySpan<byte> datagram) => datagram.Length >= 4 ? datagram[3] : (byte)0;

    // ---------------------------------------------------------------------------------------------------------
    // A4

    [Fact]
    public void a4_a_client_whose_first_two_hellos_are_dropped_still_gets_an_accept_and_completes()
    {
        using var pair = new Pair(SimulatedLinks());
        int hellos = 0;
        pair.Drop(ClientAddress, HostAddress, (d, _) => TypeOf(d) == Hello && Interlocked.Increment(ref hellos) <= 2);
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
        pair.Drop(HostAddress, ClientAddress, (d, _) => TypeOf(d) == End && Interlocked.Increment(ref ends) <= 5);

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
        pair.Drop(ClientAddress, HostAddress, (d, _) => TypeOf(d) == Bye && Interlocked.Increment(ref byes) == 1);

        ClientResult result = pair.RunClient(new StreamParameters(30, 60, 64, 64));

        Assert.True(result.Ended);
        Assert.Equal(0, result.ExitCode);
        (string close, _) = pair.Log.WaitFor(IsClose, Generous);
        Assert.Contains(" end bye ", close, StringComparison.Ordinal);
        Assert.True(Volatile.Read(ref byes) >= 2, $"{byes} Byes were sent");
    }

    [Fact]
    public void a4_a_session_where_every_second_keepalive_is_dropped_runs_to_ended_true_and_never_closes_client_lost()
    {
        using var pair = new Pair(SimulatedLinks());
        int keepalives = 0;
        pair.Drop(ClientAddress, HostAddress, (d, _) => TypeOf(d) == Keepalive && Interlocked.Increment(ref keepalives) % 2 == 0);

        ClientResult result = pair.RunClient(new StreamParameters(300, 60, 64, 64));

        Assert.True(result.Ended);
        Assert.Equal(0, result.ExitCode);
        pair.Log.WaitFor(IsClose, Generous);
        Assert.DoesNotContain(pair.Log.Lines(), l => l.Contains("client-lost", StringComparison.Ordinal));
        Assert.True(Volatile.Read(ref keepalives) >= 6, $"{keepalives} keepalives in a 5 second stream");
    }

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
                if (TypeOf(d) == End)
                {
                    Interlocked.CompareExchange(ref firstEnd, Stopwatch.GetTimestamp(), 0);
                }

                return false;
            }
        );
        pair.Drop(ClientAddress, HostAddress, (d, _) => TypeOf(d) == Bye);

        ClientResult result = pair.RunClient(new StreamParameters(10, 60, 64, 64));

        Assert.True(result.Ended);
        (string close, long closedAt) = pair.Log.WaitFor(IsClose, Generous);
        Assert.Contains(" end no-bye ", close, StringComparison.Ordinal);
        double seconds = (closedAt - Volatile.Read(ref firstEnd)) / (double)Stopwatch.Frequency;
        Assert.InRange(seconds, 2.0, 3.0);
    }

    // ---------------------------------------------------------------------------------------------------------
    // A8, client side

    private static byte[] Header(byte type, uint session, int total, byte version = 0)
    {
        var d = new byte[total];
        d[0] = 0x44;
        d[1] = 0x4D;
        d[2] = version;
        d[3] = type;
        U32(d, 4, session);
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

    private static uint SessionOf(byte[] d) => (uint)((d[4] << 24) | (d[5] << 16) | (d[6] << 8) | d[7]);

    private static byte[] ControlOf(byte type, uint session, uint frames, int fps, int width, int height)
    {
        byte[] d = Header(type, session, 18);
        U32(d, 8, frames);
        U16(d, 12, fps);
        U16(d, 14, width);
        U16(d, 16, height);
        return d;
    }

    private static byte[] FragmentOf(uint session, uint number, uint length, int index, int count, int payload)
    {
        byte[] d = Header(Fragment, session, 20 + payload);
        U32(d, 8, number);
        U32(d, 12, length);
        U16(d, 16, index);
        U16(d, 18, count);
        return d;
    }

    private static byte[] OneByte(byte type, uint session, byte value, int total)
    {
        byte[] d = Header(type, session, total);
        d[total - 1] = value;
        return d;
    }

    private static byte[] EndOf(uint session, uint framesSent, uint ringDrops, byte reason)
    {
        byte[] d = Header(End, session, 21);
        U32(d, 8, framesSent);
        U32(d, 12, ringDrops);
        d[20] = reason;
        return d;
    }

    public static TheoryData<string> ClientRejections =>
        [
            "short",
            "magic",
            "version",
            "type",
            "length",
            "accept-bounds",
            "busy-reason",
            "end-reason",
            "fragment-length",
            "fragment-count",
            "fragment-index",
            "fragment-payload",
            "frame-size",
            "frame-number",
            "accept-mismatch",
        ];

    private static byte[] BadDatagram(string identifier, uint session) =>
        identifier switch
        {
            "short" => [0x44, 0x4D, 0, Fragment, 0, 0, 0],
            "magic" => [0x44, 0x4E, 0, End, (byte)(session >> 24), (byte)(session >> 16), (byte)(session >> 8), (byte)session],
            "version" => Header(End, session, 17, version: 2),
            "type" => Header(11, session, 8),
            "length" => Header(End, session, 18),
            "accept-bounds" => ControlOf(Accept, session, 0, 60, 64, 64),
            "busy-reason" => OneByte(Busy, session, 0, 9),
            "end-reason" => OneByte(End, session, 7, 21),
            "fragment-length" => FragmentOf(session, 0, 262145, 0, 223, 1180),
            "fragment-count" => FragmentOf(session, 0, 16384, 0, 15, 1180),
            "fragment-index" => FragmentOf(session, 0, 16384, 14, 14, 0),
            "fragment-payload" => FragmentOf(session, 0, 16384, 0, 14, 1000),
            "frame-size" => FragmentOf(session, 0, 2360, 0, 2, 1180),
            "frame-number" => FragmentOf(session, 3, 16384, 0, 14, 1180),
            _ => throw new ArgumentOutOfRangeException(nameof(identifier), identifier, null),
        };

    [Theory]
    [MemberData(nameof(ClientRejections))]
    public void a8_a_client_fed_one_rejected_datagram_mid_session_counts_it_and_ends_normally(string identifier)
    {
        var network = new SimulatedDatagramNetwork();
        var keys = new PairedKeys();
        using var host = new SealedHostSocket(network.Open(HostAddress), ClientAddress.Serialize(), keys.Host);
        var parameters = new StreamParameters(3, 60, 64, 64);
        ClientResult? result = null;
        var client = new Thread(() => result = new ClientRunner(network, keys).Run(parameters)) { IsBackground = true };
        client.Start();

        var buffer = new byte[2048];
        var from = new SocketAddress(AddressFamily.InterNetwork);
        SocketAddress clientAddress = ClientAddress.Serialize();
        Assert.True(host.TryReceive(buffer, from, Generous, out int length));
        byte[] hello = buffer[..length];
        Assert.Equal(Hello, hello[3]);
        uint session = SessionOf(hello);

        if (identifier == "accept-mismatch")
        {
            host.Send(ControlOf(Accept, session, 4, 60, 64, 64), clientAddress);
        }

        host.Send(ControlOf(Accept, session, 3, 60, 64, 64), clientAddress);
        if (identifier != "accept-mismatch")
        {
            host.Send(BadDatagram(identifier, session), clientAddress);
        }

        host.Send(EndOf(session, 0, 0, 1), clientAddress);
        bool byeSeen = false;
        var watch = Stopwatch.StartNew();
        while (!byeSeen && watch.Elapsed < Generous)
        {
            if (host.TryReceive(buffer, from, TimeSpan.FromMilliseconds(100), out length))
            {
                byeSeen = TypeOf(buffer.AsSpan(0, length)) == Bye;
            }
        }

        Assert.True(client.Join(Generous));
        Assert.True(byeSeen, "no Bye after End");
        Assert.NotNull(result);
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
                new VerifyingSink(parameters),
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
        var network = new SimulatedDatagramNetwork();
        var keys = new PairedKeys();
        using var host = new SealedHostSocket(network.Open(HostAddress), ClientAddress.Serialize(), keys.Host);
        var parameters = new StreamParameters(600, 60, 64, 64);
        ClientResult? result = null;
        long returnedAt = 0;
        var client = new Thread(() =>
        {
            result = new ClientRunner(network, keys).Run(parameters);
            returnedAt = Stopwatch.GetTimestamp();
        })
        {
            IsBackground = true,
        };
        client.Start();

        var buffer = new byte[2048];
        var from = new SocketAddress(AddressFamily.InterNetwork);
        SocketAddress clientAddress = ClientAddress.Serialize();
        Assert.True(host.TryReceive(buffer, from, Generous, out int length));
        uint session = SessionOf(buffer[..length]);
        host.Send(ControlOf(Accept, session, 600, 60, 64, 64), clientAddress);
        for (int i = 0; i < 4; i++)
        {
            host.Send(FragmentOf(session, (uint)i, 16384, 0, 14, 1180), clientAddress);
        }

        long lastSent = Stopwatch.GetTimestamp();
        int byes = 0;
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(8) && Volatile.Read(ref returnedAt) == 0)
        {
            if (
                host.TryReceive(buffer, from, TimeSpan.FromMilliseconds(50), out length)
                && TypeOf(buffer.AsSpan(0, length)) == Bye
            )
            {
                byes++;
            }
        }

        Assert.True(client.Join(TimeSpan.FromSeconds(5)));
        Assert.NotNull(result);
        Assert.Equal(3, result.ExitCode);
        Assert.False(result.Ended);
        Assert.True(result.Accepted);
        double seconds = (returnedAt - lastSent) / (double)Stopwatch.Frequency;
        Assert.InRange(seconds, 3.0, 4.0);
        while (host.TryReceive(buffer, from, TimeSpan.FromMilliseconds(50), out length))
        {
            if (TypeOf(buffer.AsSpan(0, length)) == Bye)
            {
                byes++;
            }
        }

        Assert.Equal(1, byes);
    }

    [Fact]
    public void a11_a_timeout_of_1_second_on_a_longer_stream_sends_one_bye_and_exits_3_with_ended_false()
    {
        using var pair = new Pair(SimulatedLinks());
        int byes = 0;
        pair.Drop(
            ClientAddress,
            HostAddress,
            (d, _) =>
            {
                if (TypeOf(d) == Bye)
                {
                    Interlocked.Increment(ref byes);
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
        Assert.Equal(1, Volatile.Read(ref byes));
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
        using var ring = new MediaRing(8, Width * Height * 4);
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
        Assert.Equal(0, worker.SteadyAllocatedBytes);

        // The host's sender thread and the client's receive thread, over loopback UDP.
        UdpDatagramSocket hostSocket = UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0));
        var hostAddress = (IPEndPoint)new IPEndPoint(IPAddress.Any, 0).Create(hostSocket.LocalAddress);
        var log = new TimedLog();
        var keys = new PairedKeys();
        using var stop = new CancellationTokenSource();
        var endpoint = new HostEndpoint(hostSocket, SimulatedLinks(), SystemClock.Instance, log, keys.HostSecurity());
        var hostThread = new Thread(() => endpoint.Run(stop.Token)) { IsBackground = true };
        hostThread.Start();
        var parameters = new StreamParameters(SteadyWindowFrameBudget, 120, 64, 64);
        using UdpDatagramSocket clientSocket = UdpDatagramSocket.Open(null);
        var media = new SimulatedMedia(parameters);
        var session = new ClientSession(
            clientSocket,
            hostAddress,
            parameters,
            new VerifyingSink(parameters),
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
        Assert.Equal(0, endpoint.SenderSteadyAllocatedBytes);
        Assert.NotNull(session.ReceiveSteadyAllocatedBytes);
        Assert.Equal(0, session.ReceiveSteadyAllocatedBytes);
        // This spec's A13 over the same span: the host's receive thread answering Probes, the client's main thread
        // sending them, and the present thread over refreshes 100 to 1,100.
        Assert.NotNull(endpoint.ReceiveSteadyAllocatedBytes);
        Assert.Equal(0, endpoint.ReceiveSteadyAllocatedBytes);
        Assert.NotNull(session.MainSteadyAllocatedBytes);
        Assert.Equal(0, session.MainSteadyAllocatedBytes);
        Assert.NotNull(session.PresentSteadyAllocatedBytes);
        Assert.Equal(0, session.PresentSteadyAllocatedBytes);
    }

    // ---------------------------------------------------------------------------------------------------------
    // A24

    private sealed class FlippingSink(StreamParameters accepted, uint flipFrame) : IFrameSink
    {
        private readonly VerifyingSink _inner = new(accepted);

        public bool Frame(uint frameNumber, ReadOnlySpan<byte> bytes)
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
        Assert.Equal(13, root.EnumerateObject().Count());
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
            }
        )
        {
            Assert.Equal(JsonValueKind.Number, root.GetProperty(number).ValueKind);
        }

        Assert.True(root.GetProperty("accepted").ValueKind is JsonValueKind.True or JsonValueKind.False);
        Assert.True(root.GetProperty("ended").ValueKind is JsonValueKind.True or JsonValueKind.False);
        Assert.Equal(JsonValueKind.Object, root.GetProperty("rejected").ValueKind);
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

        ClientResult result = pair.RunClient(parameters, new FlippingSink(parameters, flipFrame: 2));

        Assert.True(result.Ended);
        Assert.Equal(1, result.Corrupt);
        Assert.Equal(1, result.ExitCode);
        AssertSummary(result);
    }

    [Fact]
    public void a24_a_stall_exits_3_and_prints_the_summary()
    {
        var network = new SimulatedDatagramNetwork();
        var keys = new PairedKeys();
        using var host = new SealedHostSocket(network.Open(HostAddress), ClientAddress.Serialize(), keys.Host);
        var parameters = new StreamParameters(10, 60, 64, 64);
        ClientResult? result = null;
        var client = new Thread(() => result = new ClientRunner(network, keys).Run(parameters)) { IsBackground = true };
        client.Start();
        var buffer = new byte[2048];
        var from = new SocketAddress(AddressFamily.InterNetwork);
        Assert.True(host.TryReceive(buffer, from, Generous, out int length));
        host.Send(ControlOf(Accept, SessionOf(buffer[..length]), 10, 60, 64, 64), ClientAddress.Serialize());

        Assert.True(client.Join(TimeSpan.FromSeconds(10)));

        Assert.NotNull(result);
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
                        SyntheticPattern.Fill(i, format.Width, format.Height, slot.Bytes);
                        ring.Publish(in slot, i, format.Width * format.Height * 4, true, true, 0, 0);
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
                if (TypeOf(d) == End && Interlocked.CompareExchange(ref endAt, Stopwatch.GetTimestamp(), 0) == 0)
                {
                    endReasonByte = d[20];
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
