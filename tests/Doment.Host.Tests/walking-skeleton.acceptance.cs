using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using Doment.Core;
using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Core.Transport;
using Doment.Simulation;
using Doment.Worker;

namespace Doment.Host.Tests;

/// <summary>
/// Acceptance tests of the walking skeleton spec for the host (A7, A8, A13, A15, A25). The host runs over
/// <c>SimulatedDatagramNetwork</c> against a scripted peer that writes and reads the datagrams byte by byte from
/// section 4 of the spec.
/// </summary>
[Collection(HostGroup.Name)]
public sealed class WalkingSkeletonAcceptance
{
    private static readonly IPEndPoint HostAddress = new(IPAddress.Parse("10.0.0.1"), 9300);
    private static readonly IPEndPoint PeerAddress = new(IPAddress.Parse("10.0.0.2"), 40001);
    private static readonly IPEndPoint OtherPeerAddress = new(IPAddress.Parse("10.0.0.3"), 40002);
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(10);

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

    // Writes and reads the plaintext of sealed datagrams: it connects through SecureRawClient with a paired key on its
    // first send, and again once the host has closed that connection.
    private sealed class Peer : IDisposable
    {
        private readonly IDatagramSocket _socket;
        private readonly SocketAddress _host = HostAddress.Serialize();
        private readonly SocketAddress _from = new(AddressFamily.InterNetwork);
        private readonly byte[] _buffer = new byte[4096];
        private readonly byte[] _plaintext = new byte[4096];
        private readonly Running _running;
        private readonly IDeviceKey _key;
        private readonly string _peer;
        private SecureRawClient? _raw;

        public Peer(SimulatedDatagramNetwork network, IPEndPoint address, Running host)
        {
            _socket = network.Open(address);
            _running = host;
            _key = host.NextClientKey();
            _peer = address.ToString();
        }

        public long LastSent { get; private set; }

        public void Send(byte[] datagram)
        {
            if (_raw is null || SecureHost.Closed(_running.Log.Lines(), _raw.ConnectionId, _peer))
            {
                _raw?.Dispose();
                _raw = new SecureRawClient(_socket, _host, _running.Security.Key.PublicKey, _key, ownsSocket: false);
                Assert.Equal(HostHelloResult.Accepted, _raw.Connect(Generous));
            }

            _raw.Send(datagram);
            LastSent = Stopwatch.GetTimestamp();
        }

        public (byte[] Datagram, long At)? Receive(TimeSpan timeout)
        {
            var watch = Stopwatch.StartNew();
            while (timeout - watch.Elapsed is { Ticks: > 0 } remaining)
            {
                if (!_socket.TryReceive(_buffer, _from, remaining, out int length))
                {
                    return null;
                }

                if (_raw?.Open(_buffer.AsSpan(0, length), _plaintext, out int opened) == OpenStatus.Opened)
                {
                    return (_plaintext[..opened], Stopwatch.GetTimestamp());
                }
            }

            return null;
        }

        public (byte[] Datagram, long At) WaitType(byte type, TimeSpan timeout)
        {
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < timeout)
            {
                (byte[] Datagram, long At)? received = Receive(TimeSpan.FromMilliseconds(100));
                if (received is { } r && r.Datagram.Length >= 8 && r.Datagram[3] == type)
                {
                    return r;
                }
            }

            throw new TimeoutException($"no datagram of type {type} within {timeout}");
        }

        public byte[]? Next(TimeSpan timeout)
        {
            (byte[] Datagram, long At)? received = Receive(timeout);
            return received?.Datagram;
        }

        public void Dispose()
        {
            _raw?.Dispose();
            _socket.Dispose();
        }
    }

    private sealed class Running : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Thread _thread;
        private int _clients;

        public Running(SimulatedDatagramNetwork network, TimedLog log, ScreenFaults? faults = null)
        {
            Log = log;
            Func<IMediaLink> links = () =>
            {
                var screen = new SimulatedScreen(SystemClock.Instance, faults);
                return new InProcessWorkerLink(
                    () => new SimulatedCapture(screen),
                    () => new SimulatedEncoder(screen.Clock, TimeSpan.Zero),
                    screen.Clock
                );
            };
            var endpoint = new HostEndpoint(network.Open(HostAddress), links, SystemClock.Instance, log, Security);
            _thread = new Thread(() => endpoint.Run(_stop.Token)) { IsBackground = true };
            _thread.Start();
        }

        public TimedLog Log { get; }

        public HostSecurity Security { get; } = SecureHost.Security();

        public IDeviceKey NextClientKey() => SecureHost.ClientKey(_clients++);

        public void Dispose()
        {
            _stop.Cancel();
            Assert.True(_thread.Join(TimeSpan.FromSeconds(10)), "the host did not return after its stop token was cancelled");
            _stop.Dispose();
        }
    }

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

    private static byte[] HelloOf(uint session, uint frames, int fps, int width, int height, byte type = Hello)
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

    // Connections log open and close lines too; these tests read the session's.
    private static bool IsClose(string line) =>
        line.StartsWith("session ", StringComparison.Ordinal) && line.Contains(" close peer ", StringComparison.Ordinal);

    private static bool IsOpen(string line) =>
        line.StartsWith("session ", StringComparison.Ordinal) && line.Contains(" open peer ", StringComparison.Ordinal);

    private static Peer OpenSession(
        SimulatedDatagramNetwork network,
        Running host,
        IPEndPoint address,
        uint session,
        uint frames,
        int fps = 60
    )
    {
        var peer = new Peer(network, address, host);
        peer.Send(HelloOf(session, frames, fps, 64, 64));
        peer.WaitType(Accept, Generous);
        return peer;
    }

    public static TheoryData<string> OutOfBoundsHellos =>
        ["frames 0", "frames 432001", "fps 9", "fps 121", "width 0", "width 257", "height 0", "height 257"];

    [Theory]
    [MemberData(nameof(OutOfBoundsHellos))]
    public void a7_a_hello_out_of_bounds_gets_busy_2_and_opens_no_session(string which)
    {
        var network = new SimulatedDatagramNetwork();
        var log = new TimedLog();
        using var host = new Running(network, log);
        using var peer = new Peer(network, PeerAddress, host);
        byte[] hello = which switch
        {
            "frames 0" => HelloOf(0x11223344, 0, 60, 64, 64),
            "frames 432001" => HelloOf(0x11223344, 432001, 60, 64, 64),
            "fps 9" => HelloOf(0x11223344, 100, 9, 64, 64),
            "fps 121" => HelloOf(0x11223344, 100, 121, 64, 64),
            "width 0" => HelloOf(0x11223344, 100, 60, 0, 64),
            "width 257" => HelloOf(0x11223344, 100, 60, 257, 64),
            "height 0" => HelloOf(0x11223344, 100, 60, 64, 0),
            "height 257" => HelloOf(0x11223344, 100, 60, 64, 257),
            _ => throw new ArgumentOutOfRangeException(nameof(which), which, null),
        };

        peer.Send(hello);

        (byte[] busy, _) = peer.WaitType(Busy, Generous);
        Assert.Equal(9, busy.Length);
        Assert.Equal(2, busy[8]);
        Assert.Equal(new byte[] { 0x11, 0x22, 0x33, 0x44 }, busy[4..8]);
        log.WaitFor(l => l == "busy 2 peer 10.0.0.2:40001", Generous);
        Thread.Sleep(200);
        Assert.DoesNotContain(log.Lines(), IsOpen);
        Assert.Null(DrainFor(peer, Accept, TimeSpan.FromMilliseconds(100)));

        peer.Send(HelloOf(0x55667788, 5, 60, 64, 64));
        peer.WaitType(Accept, Generous);
        log.WaitFor(IsOpen, Generous);
    }

    private static byte[] BadDatagram(string identifier, uint session) =>
        identifier switch
        {
            "short" => [0x44, 0x4D, 0, Keepalive, 0, 0, 0],
            "magic" =>
            [
                0x44,
                0x4E,
                0,
                Keepalive,
                (byte)(session >> 24),
                (byte)(session >> 16),
                (byte)(session >> 8),
                (byte)session,
            ],
            "version" => Header(Keepalive, session, 8, version: 2),
            "type" => Header(11, session, 8),
            "length" => Header(Keepalive, session, 9),
            "accept-bounds" => HelloOf(session, 0, 60, 64, 64, type: Accept),
            "busy-reason" => OneByte(Busy, session, 0, 9),
            "end-reason" => OneByte(End, session, 7, 21),
            "fragment-length" => FragmentOf(session, 0, 262145, 0, 223, 1180),
            "fragment-count" => FragmentOf(session, 0, 2360, 0, 3, 1180),
            "fragment-index" => FragmentOf(session, 0, 2360, 2, 2, 0),
            "fragment-payload" => FragmentOf(session, 0, 2360, 0, 2, 1000),
            _ => throw new ArgumentOutOfRangeException(nameof(identifier), identifier, null),
        };

    public static TheoryData<string> HostRejections =>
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
        ];

    [Theory]
    [MemberData(nameof(HostRejections))]
    public void a8_a_host_fed_one_rejected_datagram_mid_session_counts_it_and_ends_normally(string identifier)
    {
        var network = new SimulatedDatagramNetwork();
        var log = new TimedLog();
        using var host = new Running(network, log);
        using Peer peer = OpenSession(network, host, PeerAddress, 0x0A0B0C0D, 30);

        peer.Send(BadDatagram(identifier, 0x0A0B0C0D));
        peer.WaitType(End, Generous);
        peer.Send(Header(Bye, 0x0A0B0C0D, 8));

        (string close, _) = log.WaitFor(IsClose, Generous);
        log.WaitFor(l => l == $"rejected {identifier} 1", Generous);
        Assert.Matches(@" rejected 1 end bye worker done$", close);
        Assert.DoesNotContain(
            log.Lines(),
            l => l.StartsWith("rejected ", StringComparison.Ordinal) && l != $"rejected {identifier} 1"
        );
    }

    [Fact]
    public void a13_over_the_in_process_link_the_close_line_shows_recreated_1()
    {
        var network = new SimulatedDatagramNetwork();
        var log = new TimedLog();
        using var host = new Running(network, log, new ScreenFaults(LoseDeviceOnceAt: 10));
        using Peer peer = OpenSession(network, host, PeerAddress, 0x01010101, 30);

        peer.WaitType(End, Generous);
        peer.Send(Header(Bye, 0x01010101, 8));

        (string close, _) = log.WaitFor(IsClose, Generous);
        Assert.Contains(" recreated 1 ", close, StringComparison.Ordinal);
        Assert.EndsWith(" end bye worker done", close, StringComparison.Ordinal);
    }

    [Fact]
    public void a15_the_host_assembly_references_no_capture_no_in_process_link_and_no_simulation_type()
    {
        string path = typeof(HostEndpoint).Assembly.Location;
        using FileStream stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        MetadataReader metadata = pe.GetMetadataReader();

        var typeRefs = new List<string>();
        foreach (TypeReferenceHandle handle in metadata.TypeReferences)
        {
            TypeReference reference = metadata.GetTypeReference(handle);
            typeRefs.Add($"{metadata.GetString(reference.Namespace)}.{metadata.GetString(reference.Name)}");
        }

        var assemblyRefs = metadata
            .AssemblyReferences.Select(h => metadata.GetString(metadata.GetAssemblyReference(h).Name))
            .ToList();

        Assert.Contains("Doment.Worker.IMediaLink", typeRefs);
        Assert.DoesNotContain(typeRefs, t => t.EndsWith(".IFrameCapture", StringComparison.Ordinal));
        Assert.DoesNotContain(typeRefs, t => t.EndsWith(".InProcessWorkerLink", StringComparison.Ordinal));
        Assert.DoesNotContain(typeRefs, t => t.StartsWith("Doment.Simulation.", StringComparison.Ordinal));
        Assert.DoesNotContain("Doment.Simulation", assemblyRefs);
        Assert.DoesNotContain(typeRefs, t => t.Contains("SimulatedCapture", StringComparison.Ordinal));
    }

    [Fact]
    public void a25_a_silent_client_is_closed_as_client_lost_3_to_4_seconds_after_its_last_datagram_and_the_host_serves_a_new_client()
    {
        var network = new SimulatedDatagramNetwork();
        var log = new TimedLog();
        using var host = new Running(network, log);
        using Peer silent = OpenSession(network, host, PeerAddress, 0x0000A001, 600);
        for (int i = 0; i < 3; i++)
        {
            Thread.Sleep(400);
            silent.Send(Header(Keepalive, 0x0000A001, 8));
        }

        long lastDatagram = silent.LastSent;
        (string close, long closedAt) = log.WaitFor(IsClose, TimeSpan.FromSeconds(8));

        double seconds = (closedAt - lastDatagram) / (double)Stopwatch.Frequency;
        Assert.InRange(seconds, 3.0, 4.0);
        Assert.Contains(" end client-lost ", close, StringComparison.Ordinal);

        using Peer fresh = OpenSession(network, host, OtherPeerAddress, 0x0000B002, 5);
        fresh.WaitType(End, Generous);
        fresh.Send(Header(Bye, 0x0000B002, 8));
        log.WaitFor(l => IsClose(l) && l.Contains("b002", StringComparison.OrdinalIgnoreCase), Generous);
    }

    [Fact]
    public void a25_a_hello_replaying_the_closed_sessions_id_from_its_address_opens_nothing_even_while_another_is_active()
    {
        var network = new SimulatedDatagramNetwork();
        var log = new TimedLog();
        using var host = new Running(network, log);
        using Peer first = OpenSession(network, host, PeerAddress, 0x0000C003, 5);
        first.WaitType(End, Generous);
        first.Send(Header(Bye, 0x0000C003, 8));
        log.WaitFor(IsClose, Generous);
        int opens = log.Lines().Count(IsOpen);

        first.Send(HelloOf(0x0000C003, 5, 60, 64, 64));
        Assert.Null(DrainFor(first, Accept, TimeSpan.FromMilliseconds(600)));
        Assert.Equal(opens, log.Lines().Count(IsOpen));
        Assert.DoesNotContain(log.Lines(), l => l.StartsWith("busy ", StringComparison.Ordinal));

        using Peer second = OpenSession(network, host, OtherPeerAddress, 0x0000D004, 600);
        log.WaitFor(l => IsOpen(l) && l.Contains("d004", StringComparison.OrdinalIgnoreCase), Generous);
        int linesBefore = log.Lines().Count;
        first.Send(HelloOf(0x0000C003, 5, 60, 64, 64));

        Assert.Null(DrainFor(first, Accept, TimeSpan.FromMilliseconds(600)));
        Assert.Null(DrainFor(first, Busy, TimeSpan.FromMilliseconds(100)));
        Assert.Equal(opens + 1, log.Lines().Count(IsOpen));
        Assert.DoesNotContain(log.Lines().Skip(linesBefore), l => IsOpen(l) || l.StartsWith("busy ", StringComparison.Ordinal));
    }

    private static byte[]? DrainFor(Peer peer, byte type, TimeSpan window)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < window)
        {
            byte[]? datagram = peer.Next(TimeSpan.FromMilliseconds(50));
            if (datagram is { Length: >= 8 } && datagram[3] == type)
            {
                return datagram;
            }
        }

        return null;
    }
}
