using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using Doment.Core;
using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Core.Timing;
using Doment.Core.Transport;
using Doment.Protocol.Media;
using Doment.Simulation;
using Doment.Worker;

namespace Doment.Host.Tests;

/// <summary>
/// Acceptance tests of the measurement harness spec for the host (A9, A11, A19), held against the media format that
/// replaced wire format 0. The host runs over <c>SimulatedDatagramNetwork</c> against a scripted peer that writes
/// and reads Timing, Probe, ProbeReply and record bodies byte by byte from sections 2 and 7 of the media transport
/// spec.
/// </summary>
[Collection(HostGroup.Name)]
public sealed class MeasurementHarnessAcceptance
{
    private static readonly IPEndPoint HostAddress = new(IPAddress.Parse("10.0.0.1"), 9300);
    private static readonly IPEndPoint PeerAddress = new(IPAddress.Parse("10.0.0.2"), 40001);
    private static readonly IPEndPoint OtherAddress = new(IPAddress.Parse("10.0.0.3"), 40002);
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(15);

    private const byte Control = 42;
    private const byte Media = 43;
    private const byte Timing = 44;
    private const byte Probe = 45;
    private const byte ProbeReply = 46;

    private const byte StreamRequest = 1;
    private const byte StreamAccept = 2;
    private const byte StreamEnd = 4;

    private sealed class Log : TextWriter
    {
        private readonly Lock _gate = new();
        private readonly StringBuilder _pending = new();
        private readonly List<string> _lines = [];

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            lock (_gate)
            {
                if (value == '\n')
                {
                    _lines.Add(_pending.ToString().TrimEnd('\r'));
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
                return [.. _lines];
            }
        }

        public string WaitForClose(TimeSpan timeout)
        {
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < timeout)
            {
                string? close = Lines().FirstOrDefault(l => l.Contains(" close peer ", StringComparison.Ordinal));
                if (close is not null)
                {
                    return close;
                }

                Thread.Sleep(5);
            }

            throw new TimeoutException("no close line in:\n" + string.Join('\n', Lines()));
        }
    }

    // Writes and reads the plaintext of sealed datagrams over a connection SecureRawClient opens with a paired key. A
    // Control plaintext goes to that client's control stream, which acknowledges it; its records are read as bytes.
    private sealed class Peer(SimulatedDatagramNetwork network, IPEndPoint address, Running host) : IDisposable
    {
        private readonly IDatagramSocket _socket = network.Open(address);
        private readonly SocketAddress _host = HostAddress.Serialize();
        private readonly SocketAddress _from = new(AddressFamily.InterNetwork);
        private readonly byte[] _buffer = new byte[4096];
        private readonly byte[] _plaintext = new byte[4096];
        private readonly byte[] _record = new byte[MediaLimits.MaxPlaintext];
        private readonly IDeviceKey _key = host.NextClientKey();
        private SecureRawClient? _raw;

        public void Send(byte[] plaintext)
        {
            Connect();
            _raw!.Send(plaintext);
        }

        public void Record(byte kind, byte[] body)
        {
            Connect();
            _raw!.SendRecord((RecordKind)kind, body);
        }

        // The next plaintext that is not a Control datagram.
        public byte[]? Receive(TimeSpan timeout)
        {
            var watch = Stopwatch.StartNew();
            while (timeout - watch.Elapsed is { Ticks: > 0 } remaining)
            {
                _raw?.PumpControl();
                if (!_socket.TryReceive(_buffer, _from, remaining, out int length))
                {
                    return null;
                }

                if (_raw?.Open(_buffer.AsSpan(0, length), _plaintext, out int opened) != OpenStatus.Opened)
                {
                    continue;
                }

                if (opened < 4 || _plaintext[3] != Control)
                {
                    return _plaintext[..opened];
                }

                if (MediaParser.Parse(_plaintext.AsSpan(0, opened), out MediaMessage control) == MediaRejection.None)
                {
                    _raw.Control.OnControl(control, Stopwatch.GetTimestamp());
                    _raw.PumpControl();
                }
            }

            return null;
        }

        // The next record of the host's control stream, as kind, length and body; null when none has arrived.
        public byte[]? NextRecord() =>
            _raw is not null && _raw.Control.TryTakeRecord(_record, out _, out int length) ? _record[..length] : null;

        public byte[] WaitType(byte type, TimeSpan timeout)
        {
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < timeout)
            {
                byte[]? received = Receive(TimeSpan.FromMilliseconds(100));
                if (received is { Length: >= 4 } && received[3] == type)
                {
                    return received;
                }
            }

            throw new TimeoutException($"no datagram of type {type} within {timeout}");
        }

        public byte[] WaitRecord(byte kind, TimeSpan timeout)
        {
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < timeout)
            {
                if (NextRecord() is { } record)
                {
                    if (record[0] == kind)
                    {
                        return record;
                    }

                    continue;
                }

                Receive(TimeSpan.FromMilliseconds(20));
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
            if (_raw is null)
            {
                _raw = new SecureRawClient(_socket, _host, host.Security.Key.PublicKey, _key, ownsSocket: false);
                Assert.Equal(HostHelloResult.Accepted, _raw.Connect(Generous));
            }
        }
    }

    private sealed class Running : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Thread _thread;
        private int _clients;

        public Running(SimulatedDatagramNetwork network, Log log, Func<IMediaLink>? links = null)
        {
            links ??= () =>
            {
                var screen = new SimulatedScreen(SystemClock.Instance);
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
        for (int i = 0; i < 4; i++)
        {
            d[at + i] = (byte)(value >> (24 - 8 * i));
        }
    }

    private static void U64(byte[] d, int at, ulong value)
    {
        for (int i = 0; i < 8; i++)
        {
            d[at + i] = (byte)(value >> (56 - 8 * i));
        }
    }

    private static uint ReadU32(byte[] d, int at) => (uint)((d[at] << 24) | (d[at + 1] << 16) | (d[at + 2] << 8) | d[at + 3]);

    private static ulong ReadU64(byte[] d, int at) => ((ulong)ReadU32(d, at) << 32) | ReadU32(d, at + 4);

    // A StreamRequest body for 64 by 64: an adaptive stream of 8,000 kbit/s at most.
    private static byte[] RequestOf(uint frames, int fps)
    {
        var d = new byte[19];
        U32(d, 0, frames);
        d[4] = (byte)(fps >> 8);
        d[5] = (byte)fps;
        d[7] = 64;
        d[9] = 64;
        U32(d, 10, 8000);
        U32(d, 14, 8000);
        return d;
    }

    private static byte[] ProbeOf(uint sequence, ulong t1)
    {
        byte[] d = Header(Probe, 16);
        U32(d, 4, sequence);
        U64(d, 8, t1);
        return d;
    }

    private static long HostNanoseconds() => Nanoseconds.FromTicks(SystemClock.Instance.Now, SystemClock.Instance.Frequency);

    // ---------------------------------------------------------------------------------------------------------
    // A11

    [Fact]
    public void a11_the_host_answers_each_probe_of_the_active_session_with_one_reply_echoing_sequence_and_t1_and_t2_at_most_t3()
    {
        var network = new SimulatedDatagramNetwork();
        var log = new Log();
        using var host = new Running(network, log);
        using var peer = new Peer(network, PeerAddress, host);
        peer.Record(StreamRequest, RequestOf(600, 60));
        peer.WaitRecord(StreamAccept, Generous);

        for (uint sequence = 1; sequence <= 5; sequence++)
        {
            ulong t1 = 9_000_000_000UL + sequence;
            long before = HostNanoseconds();
            peer.Send(ProbeOf(sequence, t1));

            byte[] reply = peer.WaitType(ProbeReply, Generous);
            long after = HostNanoseconds();

            Assert.Equal(32, reply.Length);
            Assert.Equal(sequence, ReadU32(reply, 4));
            Assert.Equal(t1, ReadU64(reply, 8));
            ulong t2 = ReadU64(reply, 16);
            ulong t3 = ReadU64(reply, 24);
            Assert.True(t2 <= t3, $"t2 {t2} after t3 {t3}");
            Assert.InRange((long)t2, before, after);
            Assert.InRange((long)t3, before, after);
        }

        // One reply per probe: after the last one no second reply for any sequence arrives.
        Thread.Sleep(300);
        int extra = 0;
        while (peer.Receive(TimeSpan.FromMilliseconds(20)) is { } datagram)
        {
            if (datagram.Length >= 4 && datagram[3] == ProbeReply)
            {
                extra++;
            }
        }

        Assert.Equal(0, extra);
    }

    // A probe names no session in the media format: it belongs to the connection that carried it. What is left of
    // the statement is that a probe from another address reaches nobody else.
    [Fact]
    public void a11_a_probe_of_another_session_or_from_another_address_gets_no_reply()
    {
        var network = new SimulatedDatagramNetwork();
        var log = new Log();
        using var host = new Running(network, log);
        using var peer = new Peer(network, PeerAddress, host);
        using var stranger = new Peer(network, OtherAddress, host);
        peer.Record(StreamRequest, RequestOf(600, 60));
        peer.WaitRecord(StreamAccept, Generous);

        stranger.Send(ProbeOf(2, 222));
        Thread.Sleep(400);

        Assert.Throws<TimeoutException>(() => peer.WaitType(ProbeReply, TimeSpan.FromMilliseconds(300)));

        // The session itself still answers.
        peer.Send(ProbeOf(3, 333));
        byte[] reply = peer.WaitType(ProbeReply, Generous);
        Assert.Equal(3u, ReadU32(reply, 4));
        Assert.Equal(333UL, ReadU64(reply, 8));
    }

    [Fact]
    public void a11_a_client_sending_only_probes_and_no_keepalives_is_not_closed_client_lost()
    {
        var network = new SimulatedDatagramNetwork();
        var log = new Log();
        using var host = new Running(network, log);
        using var peer = new Peer(network, PeerAddress, host);
        // 300 frames at 60 per second: the stream outlasts the 3-second client-lost limit.
        peer.Record(StreamRequest, RequestOf(300, 60));
        peer.WaitRecord(StreamAccept, Generous);

        var watch = Stopwatch.StartNew();
        uint sequence = 0;
        string? close = null;
        while (watch.Elapsed < TimeSpan.FromSeconds(30) && close is null)
        {
            peer.Send(ProbeOf(++sequence, (ulong)watch.ElapsedMilliseconds));
            Thread.Sleep(200);
            close = log.Lines().FirstOrDefault(l => l.Contains(" close peer ", StringComparison.Ordinal));
        }

        Assert.NotNull(close);
        Assert.DoesNotContain("client-lost", close, StringComparison.Ordinal);
        Assert.Contains(" worker done", close, StringComparison.Ordinal);
        Assert.True(watch.Elapsed > TimeSpan.FromSeconds(4), $"the session closed after {watch.Elapsed}");
    }

    // ---------------------------------------------------------------------------------------------------------
    // A9, host side: one Timing per frame sent, and the lease's ticks in nanoseconds.

    private sealed class RecordingLink(IMediaLink inner, Dictionary<uint, (long Capture, long Encoded)> leases) : IMediaLink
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
                lock (leases)
                {
                    leases[lease.FrameNumber] = (lease.CaptureTicks, lease.EncodedTicks);
                }
            }

            return take;
        }

        public void Release(in RingLease lease) => inner.Release(in lease);

        public void Stop() => inner.Stop();

        public void Dispose() => inner.Dispose();
    }

    [Fact]
    public void a9_the_host_sends_exactly_one_timing_per_frame_sent_with_the_leases_capture_and_encoded_ticks_in_nanoseconds()
    {
        var network = new SimulatedDatagramNetwork();
        var log = new Log();
        var leases = new Dictionary<uint, (long Capture, long Encoded)>();
        Func<IMediaLink> links = () =>
        {
            var screen = new SimulatedScreen(SystemClock.Instance);
            return new RecordingLink(
                new InProcessWorkerLink(
                    () => new SimulatedCapture(screen),
                    () => new SimulatedEncoder(screen.Clock, TimeSpan.FromMilliseconds(2)),
                    screen.Clock
                ),
                leases
            );
        };
        using var host = new Running(network, log, links);
        using var peer = new Peer(network, PeerAddress, host);
        peer.Record(StreamRequest, RequestOf(120, 60));
        peer.WaitRecord(StreamAccept, Generous);

        var timings = new List<(uint Frame, ulong Capture, ulong Encoded, ulong Sent)>();
        var packetsSeen = new HashSet<uint>();
        var timed = new HashSet<uint>();
        uint framesSent = 0;
        var watch = Stopwatch.StartNew();
        bool ended = false;
        while (!ended && watch.Elapsed < Generous)
        {
            byte[]? d = peer.Receive(TimeSpan.FromMilliseconds(100));
            if (peer.NextRecord() is { } record && record[0] == StreamEnd)
            {
                framesSent = ReadU32(record, 3);
                ended = true;
            }

            if (d is not { Length: >= 8 })
            {
                continue;
            }

            switch (d[3])
            {
                case Timing:
                    Assert.Equal(33, d.Length);
                    if (d[8] != 0)
                    {
                        // Outcome 1 to 3: a frame the host did not send, which has no packets.
                        break;
                    }

                    // The Timing of a frame follows that frame's packets.
                    Assert.Contains(ReadU32(d, 4), packetsSeen);
                    timed.Add(ReadU32(d, 4));
                    timings.Add((ReadU32(d, 4), ReadU64(d, 9), ReadU64(d, 17), ReadU64(d, 25)));
                    break;
                case Media:
                    Assert.DoesNotContain(ReadU32(d, 4), timed);
                    packetsSeen.Add(ReadU32(d, 4));
                    break;
            }
        }

        Assert.True(ended, "no End within the time limit");
        Assert.True(framesSent > 0);
        Assert.Equal((int)framesSent, timings.Count);
        Assert.Equal((int)framesSent, timings.Select(t => t.Frame).Distinct().Count());
        long frequency = SystemClock.Instance.Frequency;
        lock (leases)
        {
            foreach ((uint frame, ulong capture, ulong encoded, ulong sent) in timings)
            {
                (long captureTicks, long encodedTicks) = leases[frame];
                Assert.Equal(Nanoseconds.FromTicks(captureTicks, frequency), (long)capture);
                Assert.Equal(Nanoseconds.FromTicks(encodedTicks, frequency), (long)encoded);
                Assert.True(capture <= encoded, $"frame {frame}: capture {capture} after encoded {encoded}");
                Assert.True(encoded <= sent, $"frame {frame}: encoded {encoded} after sent {sent}");
                Assert.True(
                    encoded >= capture + 2_000_000UL,
                    $"frame {frame}: encoded {encoded} less than 2 ms after capture {capture}"
                );
            }
        }
    }

    // ---------------------------------------------------------------------------------------------------------
    // A19, host side: Doment.Host's compiled assembly references no encoder, capture, in-process link or simulation type.

    [Fact]
    public void a19_the_host_assembly_references_no_ivideoencoder_iframecapture_inprocessworkerlink_or_simulation_type()
    {
        string path = typeof(HostEndpoint).Assembly.Location;
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        MetadataReader reader = pe.GetMetadataReader();

        var typeRefs = reader.TypeReferences.Select(h => reader.GetTypeReference(h)).ToList();
        var typeNames = typeRefs.Select(t => reader.GetString(t.Name)).ToList();
        var assemblies = reader.AssemblyReferences.Select(h => reader.GetString(reader.GetAssemblyReference(h).Name)).ToList();
        var memberNames = reader.MemberReferences.Select(h => reader.GetString(reader.GetMemberReference(h).Name)).ToList();

        Assert.Contains("IMediaLink", typeNames);
        foreach (
            string forbidden in new[]
            {
                "IVideoEncoder",
                "IFrameCapture",
                "InProcessWorkerLink",
                "SimulatedEncoder",
                "SimulatedCapture",
            }
        )
        {
            Assert.DoesNotContain(forbidden, typeNames);
        }

        Assert.DoesNotContain("Doment.Simulation", assemblies);
        Assert.DoesNotContain(typeNames, n => n.StartsWith("Simulated", StringComparison.Ordinal));
        Assert.DoesNotContain("Encode", memberNames);
        Assert.DoesNotContain(
            reader.TypeReferences.Select(h => reader.GetTypeReference(h)),
            t => reader.GetString(t.Namespace) == "Doment.Simulation"
        );
    }
}
