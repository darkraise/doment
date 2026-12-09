using System.Diagnostics;
using System.Net;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using Doment.Core;
using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Core.Transport;
using Doment.Protocol.Media;
using Doment.Simulation;
using Doment.Worker;

namespace Doment.Host.Tests;

/// <summary>
/// Acceptance tests of the walking skeleton spec for the host (A7, A8, A13, A15, A25), held against the media format
/// that replaced wire format 0. The host runs over <c>SimulatedDatagramNetwork</c> against a scripted peer that
/// writes its messages and record bodies byte by byte from sections 2 and 7 of the media transport spec, and reads
/// the records the control stream delivers as bytes.
/// </summary>
[Collection(HostGroup.Name)]
public sealed class WalkingSkeletonAcceptance
{
    private static readonly IPEndPoint HostAddress = new(IPAddress.Parse("10.0.0.1"), 9300);
    private static readonly IPEndPoint PeerAddress = new(IPAddress.Parse("10.0.0.2"), 40001);
    private static readonly IPEndPoint OtherPeerAddress = new(IPAddress.Parse("10.0.0.3"), 40002);
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(10);

    private const byte Control = 42;
    private const byte Media = 43;
    private const byte Timing = 44;
    private const byte Feedback = 47;
    private const byte Keepalive = 49;

    private const byte StreamRequest = 1;
    private const byte StreamAccept = 2;
    private const byte StreamBusy = 3;
    private const byte StreamEnd = 4;
    private const byte Bye = 5;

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

    // Writes sealed plaintexts and control records and reads the host's records: it connects through SecureRawClient
    // with a paired key on its first send, and again once the host has closed that connection.
    private sealed class Peer : IDisposable
    {
        private readonly IDatagramSocket _socket;
        private readonly SocketAddress _host = HostAddress.Serialize();
        private readonly byte[] _record = new byte[MediaLimits.MaxPlaintext];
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

        // The id of this peer's connection, which the host prints as its session's id.
        public string Id => _raw!.ConnectionId.ToString("x8", System.Globalization.CultureInfo.InvariantCulture);

        public void Send(byte[] plaintext)
        {
            Connect();
            _raw!.Send(plaintext);
            LastSent = Stopwatch.GetTimestamp();
        }

        public void Record(byte kind, byte[] body)
        {
            Connect();
            RecordOnThisConnection(kind, body);
        }

        // Sends the record on the connection this peer has, whether or not the host has closed it.
        public void RecordOnThisConnection(byte kind, byte[] body)
        {
            _raw!.SendRecord((RecordKind)kind, body);
            LastSent = Stopwatch.GetTimestamp();
        }

        // The next record of the host's control stream, as kind, length and body.
        public (byte[] Record, long At)? Next(TimeSpan timeout)
        {
            var watch = Stopwatch.StartNew();
            while (_raw is not null)
            {
                if (_raw.Control.TryTakeRecord(_record, out _, out int length))
                {
                    return (_record[..length], Stopwatch.GetTimestamp());
                }

                if (!_raw.TryReceiveMedia(timeout - watch.Elapsed, out _))
                {
                    break;
                }
            }

            return null;
        }

        public (byte[] Record, long At) WaitRecord(byte kind, TimeSpan timeout)
        {
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < timeout)
            {
                if (Next(TimeSpan.FromMilliseconds(100)) is { } r && r.Record[0] == kind)
                {
                    return r;
                }
            }

            throw new TimeoutException($"no record of kind {kind} within {timeout}");
        }

        public void Dispose()
        {
            _raw?.Dispose();
            _socket.Dispose();
        }

        private void Connect()
        {
            if (_raw is null || SecureHost.Closed(_running.Log.Lines(), _raw.ConnectionId, _peer))
            {
                _raw?.Dispose();
                _raw = new SecureRawClient(_socket, _host, _running.Security.Key.PublicKey, _key, ownsSocket: false);
                Assert.Equal(HostHelloResult.Accepted, _raw.Connect(Generous));
            }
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

    private static byte[] Header(byte type, int total)
    {
        var d = new byte[total];
        d[0] = 0x44;
        d[1] = 0x4D;
        d[2] = 1;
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

    // A StreamRequest body: an adaptive stream of 8,000 kbit/s at most.
    private static byte[] RequestOf(uint frames, int fps, int width, int height)
    {
        var d = new byte[19];
        U32(d, 0, frames);
        U16(d, 4, fps);
        U16(d, 6, width);
        U16(d, 8, height);
        U32(d, 10, 8000);
        U32(d, 14, 8000);
        return d;
    }

    // A Control datagram outside the peer's own stream, holding the given record bytes.
    private static byte[] ControlOf(uint sequence, params byte[] records)
    {
        byte[] d = Header(Control, 12 + records.Length);
        U32(d, 4, sequence);
        records.CopyTo(d, 12);
        return d;
    }

    private static byte[] TimingOf(byte outcome)
    {
        byte[] d = Header(Timing, 33);
        d[8] = outcome;
        return d;
    }

    // A Media packet of one block holding a ten-byte key frame.
    private static byte[] MediaOf(byte dataShards)
    {
        byte[] d = Header(Media, 24 + 10);
        d[9] = 1;
        d[11] = dataShards;
        d[13] = 1;
        U32(d, 18, 10);
        U16(d, 22, 10);
        return d;
    }

    // A Feedback of eight packets, all marked received, with the given number of arrival deltas.
    private static byte[] FeedbackOf(int count, int deltas)
    {
        int bitmap = (count + 7) / 8;
        byte[] d = Header(Feedback, 4 + 8 + 2 + bitmap + 8 + 2 * deltas + 4);
        U16(d, 12, count);
        for (int i = 0; i < bitmap; i++)
        {
            d[14 + i] = 0xFF;
        }

        return d;
    }

    // Connections log open and close lines too; these tests read the session's.
    private static bool IsClose(string line) =>
        line.StartsWith("session ", StringComparison.Ordinal) && line.Contains(" close peer ", StringComparison.Ordinal);

    private static bool IsOpen(string line) =>
        line.StartsWith("session ", StringComparison.Ordinal) && line.Contains(" open peer ", StringComparison.Ordinal);

    private static Peer OpenSession(SimulatedDatagramNetwork network, Running host, IPEndPoint address, uint frames, int fps = 60)
    {
        var peer = new Peer(network, address, host);
        peer.Record(StreamRequest, RequestOf(frames, fps, 64, 64));
        peer.WaitRecord(StreamAccept, Generous);
        return peer;
    }

    public static TheoryData<string> OutOfBoundsHellos =>
        ["frames 0", "frames 432001", "fps 9", "fps 121", "width 0", "width 7681", "height 0", "height 7681"];

    [Theory]
    [MemberData(nameof(OutOfBoundsHellos))]
    public void a7_a_hello_out_of_bounds_gets_busy_2_and_opens_no_session(string which)
    {
        var network = new SimulatedDatagramNetwork();
        var log = new TimedLog();
        using var host = new Running(network, log);
        using var peer = new Peer(network, PeerAddress, host);
        byte[] request = which switch
        {
            "frames 0" => RequestOf(0, 60, 64, 64),
            "frames 432001" => RequestOf(432001, 60, 64, 64),
            "fps 9" => RequestOf(100, 9, 64, 64),
            "fps 121" => RequestOf(100, 121, 64, 64),
            "width 0" => RequestOf(100, 60, 0, 64),
            "width 7681" => RequestOf(100, 60, 7681, 64),
            "height 0" => RequestOf(100, 60, 64, 0),
            "height 7681" => RequestOf(100, 60, 64, 7681),
            _ => throw new ArgumentOutOfRangeException(nameof(which), which, null),
        };

        peer.Record(StreamRequest, request);

        (byte[] busy, _) = peer.WaitRecord(StreamBusy, Generous);
        Assert.Equal(new byte[] { StreamBusy, 0, 1, 2 }, busy);
        log.WaitFor(l => l == "busy 2 peer 10.0.0.2:40001", Generous);
        Thread.Sleep(200);
        Assert.DoesNotContain(log.Lines(), IsOpen);
        Assert.Null(DrainFor(peer, StreamAccept, TimeSpan.FromMilliseconds(100)));

        peer.Record(StreamRequest, RequestOf(5, 60, 64, 64));
        peer.WaitRecord(StreamAccept, Generous);
        log.WaitFor(IsOpen, Generous);
    }

    // One datagram per rejection the host counts on the media path (media transport spec, section 12). Version 0's
    // identifiers left with its messages: what replaces accept-bounds, busy-reason, end-reason and the fragment
    // identifiers is the record and Media rules below, and a version-0 plaintext itself is `version`.
    private static byte[] BadDatagram(string identifier) =>
        identifier switch
        {
            "type" => TimingOf(0),
            "length" => Header(Keepalive, 5),
            "timing-outcome" => TimingOf(4),
            "media-k" => MediaOf(0),
            "control-record-length" => ControlOf(1000, StreamBusy, 0, 9),
            "control-record-kind" => ControlOf(1000, 9, 0, 0),
            "control-record-size" => ControlOf(1000, StreamBusy, 0, 2, 1, 1),
            "control-sequence" => ControlOf(0, Bye, 0, 0),
            "feedback-count" => FeedbackOf(0, 0),
            "feedback-deltas" => FeedbackOf(8, 0),
            _ => throw new ArgumentOutOfRangeException(nameof(identifier), identifier, null),
        };

    public static TheoryData<string> HostRejections =>
        [
            "type",
            "length",
            "timing-outcome",
            "media-k",
            "control-record-length",
            "control-record-kind",
            "control-record-size",
            "control-sequence",
            "feedback-count",
            "feedback-deltas",
        ];

    [Theory]
    [MemberData(nameof(HostRejections))]
    public void a8_a_host_fed_one_rejected_datagram_mid_session_counts_it_and_ends_normally(string identifier)
    {
        var network = new SimulatedDatagramNetwork();
        var log = new TimedLog();
        using var host = new Running(network, log);
        using Peer peer = OpenSession(network, host, PeerAddress, 30);

        peer.Send(BadDatagram(identifier));
        peer.WaitRecord(StreamEnd, Generous);
        peer.Record(Bye, []);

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
        using Peer peer = OpenSession(network, host, PeerAddress, 30);

        peer.WaitRecord(StreamEnd, Generous);
        peer.Record(Bye, []);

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
        using Peer silent = OpenSession(network, host, PeerAddress, 600);
        for (int i = 0; i < 3; i++)
        {
            Thread.Sleep(400);
            silent.Send(Header(Keepalive, 4));
        }

        long lastDatagram = silent.LastSent;
        (string close, long closedAt) = log.WaitFor(IsClose, TimeSpan.FromSeconds(8));

        double seconds = (closedAt - lastDatagram) / (double)Stopwatch.Frequency;
        Assert.InRange(seconds, 3.0, 4.0);
        Assert.Contains(" end client-lost ", close, StringComparison.Ordinal);

        using Peer fresh = OpenSession(network, host, OtherPeerAddress, 5);
        fresh.WaitRecord(StreamEnd, Generous);
        fresh.Record(Bye, []);
        log.WaitFor(l => IsClose(l) && l.Contains(fresh.Id, StringComparison.Ordinal), Generous);
    }

    // Session ids left the wire with version 0: a session's id is its connection's, and what can be replayed is a
    // request sealed for the connection the host closed with the session.
    [Fact]
    public void a25_a_hello_replaying_the_closed_sessions_id_from_its_address_opens_nothing_even_while_another_is_active()
    {
        var network = new SimulatedDatagramNetwork();
        var log = new TimedLog();
        using var host = new Running(network, log);
        using Peer first = OpenSession(network, host, PeerAddress, 5);
        first.WaitRecord(StreamEnd, Generous);
        first.Record(Bye, []);
        log.WaitFor(IsClose, Generous);
        log.WaitFor(l => l.StartsWith($"connection {first.Id} close ", StringComparison.Ordinal), Generous);
        int opens = log.Lines().Count(IsOpen);

        first.RecordOnThisConnection(StreamRequest, RequestOf(5, 60, 64, 64));
        Assert.Null(DrainFor(first, StreamAccept, TimeSpan.FromMilliseconds(600)));
        Assert.Equal(opens, log.Lines().Count(IsOpen));
        Assert.DoesNotContain(log.Lines(), l => l.StartsWith("busy ", StringComparison.Ordinal));

        using Peer second = OpenSession(network, host, OtherPeerAddress, 600);
        log.WaitFor(l => IsOpen(l) && l.Contains(second.Id, StringComparison.Ordinal), Generous);
        int linesBefore = log.Lines().Count;
        first.RecordOnThisConnection(StreamRequest, RequestOf(5, 60, 64, 64));

        Assert.Null(DrainFor(first, StreamAccept, TimeSpan.FromMilliseconds(600)));
        Assert.Null(DrainFor(first, StreamBusy, TimeSpan.FromMilliseconds(100)));
        Assert.Equal(opens + 1, log.Lines().Count(IsOpen));
        Assert.DoesNotContain(log.Lines().Skip(linesBefore), l => IsOpen(l) || l.StartsWith("busy ", StringComparison.Ordinal));
    }

    private static byte[]? DrainFor(Peer peer, byte kind, TimeSpan window)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < window)
        {
            if (peer.Next(TimeSpan.FromMilliseconds(50)) is { } r && r.Record[0] == kind)
            {
                return r.Record;
            }
        }

        return null;
    }
}
