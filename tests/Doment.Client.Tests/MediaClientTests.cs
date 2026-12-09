using System.Diagnostics;
using System.Net;
using Doment.Core;
using Doment.Core.Seams;
using Doment.Core.TestStream;
using Doment.Core.Timing;
using Doment.Core.Transport;
using Doment.Core.Transport.ErrorCorrection;
using Doment.Host;
using Doment.Protocol.Media;
using Doment.Simulation;
using Doment.Worker;

namespace Doment.Client.Tests;

public enum StarvedCase
{
    EverythingDropped,
    ClientDatagramsDropped,
    ClientControlDropped,
}

// The client's media-format session (MediaClient) against a real host endpoint, and against a raw host where a test
// has to see or script single messages.
[Collection(ClientGroup.Name)]
public sealed class MediaClientTests
{
    private const int RecordHeaderBytes = 3;
    private static readonly IPEndPoint HostAddress = new(IPAddress.Parse("10.0.0.1"), 7000);
    private static readonly IPEndPoint ClientAddress = new(IPAddress.Parse("10.0.0.2"), 40000);
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(20);

    [Fact]
    public void refused_verdict_never_reaches_decoder()
    {
        var parameters = new StreamParameters(30, 60, 64, 64, 8000, 8000);
        var network = new SimulatedDatagramNetwork();
        var media = new SimulatedMedia(parameters);
        var decoded = new DecodedFrames();
        using var pair = new Pair(
            parameters,
            network.Open(HostAddress),
            network.Open(ClientAddress),
            HostAddress,
            sink: new VerdictSink(3, FrameVerdict.OrderBroken),
            decoders: () => new RecordingDecoder(media.Decoder(), decoded)
        );

        ClientResult result = pair.Session.Run(CancellationToken.None);

        Assert.Equal(1, result.Report.Timeline.DecodeFailed);
        Assert.DoesNotContain(3u, decoded.Frames);
        Assert.Contains(2u, decoded.Frames);
        Assert.Contains(4u, decoded.Frames);
    }

    [Fact]
    public void PlaysAStream()
    {
        var parameters = new StreamParameters(600, 120, 64, 64, 8000, 8000);
        var network = new SimulatedDatagramNetwork();
        using var pair = new Pair(parameters, network.Open(HostAddress), network.Open(ClientAddress), HostAddress);

        ClientResult result = pair.Session.Run(CancellationToken.None);
        string close = pair.WaitClose(Generous);

        Assert.Equal(0, result.ExitCode);
        Assert.True(result.Accepted);
        Assert.True(result.Ended);

        // On the real clock a starved host skips a frame instead of queueing it: the message tells a skip from a loss.
        Assert.True(
            result.Complete == 600,
            $"complete {result.Complete}, incomplete {result.Incomplete}, congestionSkips {result.CongestionSkips}, referenceLost {result.ReferenceLost}, ringDrops {result.RingDrops}"
        );
        Assert.Equal(0, result.Incomplete);
        Assert.Equal(0, result.Corrupt);
        Assert.Equal("udp", result.Transport);
        Assert.Equal(0, result.KeyFrames);
        Assert.Equal(600, pair.Sink.Frames);
        Assert.Equal(0, pair.Sink.Refused);
        Assert.Equal(EndReason.Done, result.Report.WorkerEnd);
        Assert.True(result.Report.ProbesAnswered > 0, "no probe was answered");
        Assert.Equal(600, result.Report.Timeline.Shown + result.Report.Timeline.Replaced);

        // ProbeReplies fed the clock offset estimator and every Timing fed the timeline: each frame was timed.
        Assert.NotNull(result.Report.Timeline.FinalEstimate);
        Assert.Equal(600, result.Report.Timeline.TimingsReceived);
        Assert.Equal(0, result.Report.Timeline.Untimed);

        // The host got the Bye: its session closed on it, not after the 2 s it waits for one, and the worker was done.
        Assert.Contains(" frames 600 ", close, StringComparison.Ordinal);
        Assert.EndsWith(" end bye worker done", close, StringComparison.Ordinal);

        // Every packet the host sealed was reported back, a Timing too: one left out reads as lost at the host.
        Assert.DoesNotContain(pair.HostLines(), l => l.EndsWith(" reason loss", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(StarvedCase.EverythingDropped)]
    [InlineData(StarvedCase.ClientDatagramsDropped)]
    [InlineData(StarvedCase.ClientControlDropped)]
    public void a17_with_every_datagram_dropped_both_sides_end_within_10_s_and_the_host_ends_a_control_starved_session_with_control_timeout(
        StarvedCase rule
    )
    {
        var parameters = new StreamParameters(3600, 120, 64, 64, 8000, 8000);
        var network = new SimulatedDatagramNetwork();
        var keys = new PairedKeys();
        int dropping = 0;
        SecureRelay? relay = null;
        IPEndPoint clientAddress = ClientAddress;
        IPEndPoint clientTalksTo = HostAddress;
        if (rule == StarvedCase.ClientControlDropped)
        {
            // The relay shows the plaintext: every Control datagram of the client after its first (the StreamRequest) is
            // dropped, so the host's StreamAccept is never acknowledged while Feedback keeps arriving.
            relay = new SecureRelay(network, ClientAddress, HostAddress, keys);
            int controls = 0;
            relay.Drop(
                fromHost: false,
                (d, _) => d.Length > 3 && d[3] == (byte)MediaType.Control && Interlocked.Increment(ref controls) > 1
            );
            clientAddress = SecureRelay.ClientAddress;
            clientTalksTo = SecureRelay.Address;
        }
        else
        {
            network.Drop(ClientAddress, HostAddress, (_, _) => Volatile.Read(ref dropping) == 1);
            if (rule == StarvedCase.EverythingDropped)
            {
                network.Drop(HostAddress, ClientAddress, (_, _) => Volatile.Read(ref dropping) == 1);
            }
        }

        using (relay)
        using (var pair = new Pair(parameters, network.Open(HostAddress), network.Open(clientAddress), clientTalksTo, keys))
        {
            ClientResult? result = null;
            var client = new Thread(() => result = pair.Session.Run(CancellationToken.None)) { IsBackground = true };
            client.Start();
            Assert.True(Wait(() => pair.Sink.Frames >= 30, Generous), "the stream did not start");
            var watch = Stopwatch.StartNew();
            Volatile.Write(ref dropping, 1);

            string close = pair.WaitClose(Generous);
            TimeSpan hostEnded = watch.Elapsed;
            Assert.True(client.Join(Generous), "the client did not end");
            TimeSpan clientEnded = watch.Elapsed;
            Assert.NotNull(result);
            switch (rule)
            {
                case StarvedCase.EverythingDropped:
                    Assert.True(hostEnded < TimeSpan.FromSeconds(10), $"the host ended after {hostEnded}");
                    Assert.True(clientEnded < TimeSpan.FromSeconds(10), $"the client ended after {clientEnded}");
                    Assert.Equal(3, result.ExitCode);
                    Assert.False(result.Ended);
                    break;

                case StarvedCase.ClientDatagramsDropped:
                    Assert.True(
                        close.Contains(" end client-lost ", StringComparison.Ordinal)
                            || close.Contains(" end control-timeout ", StringComparison.Ordinal),
                        close
                    );
                    break;

                default:
                    // 10 s after the first send of the StreamAccept, which went out before the 30th frame arrived.
                    Assert.Contains(" end control-timeout ", close, StringComparison.Ordinal);
                    Assert.InRange(hostEnded, TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(11));
                    break;
            }
        }
    }

    [Fact]
    public void KeepaliveAndProbe()
    {
        var parameters = new StreamParameters(600, 120, 64, 64, 8000, 8000);
        var network = new SimulatedDatagramNetwork();
        var keys = new PairedKeys();
        using var raw = new SecureRawHost(network.Open(HostAddress), ClientAddress.Serialize(), keys.Host);
        raw.ServeMedia();
        using IDatagramSocket clientSocket = network.Open(ClientAddress);
        var media = new SimulatedMedia(parameters);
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
            keys.ClientSecurity()
        )
        { };
        ClientResult? result = null;
        var client = new Thread(() => result = session.Run(CancellationToken.None)) { IsBackground = true };
        client.Start();
        var buffer = new byte[MediaLimits.MaxPlaintext];
        var kinds = new List<RecordKind>();

        // The request is acknowledged and not answered: the client has nothing to send, so it sends a Keepalive every
        // 500 ms.
        var keepalives = new List<long>();
        long lastOther = 0;
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromMilliseconds(1700))
        {
            if (!raw.TryReceiveMedia(TimeSpan.FromMilliseconds(20), out MediaMessage message))
            {
                continue;
            }

            if (message.Type == MediaType.Keepalive)
            {
                keepalives.Add(raw.ReceivedAt);
                continue;
            }

            lastOther = raw.ReceivedAt;
            Take(raw, buffer, kinds);
        }

        Assert.Equal([RecordKind.StreamRequest], kinds);
        Assert.InRange(keepalives.Count, 2, 3);
        long previous = lastOther;
        foreach (long at in keepalives)
        {
            Assert.InRange(
                Stopwatch.GetElapsedTime(previous, at),
                TimeSpan.FromMilliseconds(450),
                TimeSpan.FromMilliseconds(800)
            );
            previous = at;
        }

        // Once the stream is accepted the client probes every 200 ms, and a Probe is a send: no Keepalive between.
        int n = MediaWriter.WriteRecord(buffer, RecordKind.StreamAccept, parameters);
        raw.SendRecord(RecordKind.StreamAccept, buffer.AsSpan(RecordHeaderBytes, n - RecordHeaderBytes));
        int probes = 0;
        int keepalivesWhileProbing = 0;
        watch.Restart();
        while (watch.Elapsed < TimeSpan.FromMilliseconds(1100))
        {
            if (!raw.TryReceiveMedia(TimeSpan.FromMilliseconds(20), out MediaMessage message))
            {
                continue;
            }

            if (message.Type == MediaType.Probe)
            {
                probes++;
                long hostNs = Nanoseconds.FromTicks(raw.ReceivedAt, Stopwatch.Frequency);
                raw.Sealed(buffer.AsSpan(0, MediaWriter.WriteProbeReply(buffer, message.Sequence, message.T1, hostNs, hostNs)));

                // A second reply to the same Probe is not counted.
                raw.Sealed(buffer.AsSpan(0, MediaWriter.WriteProbeReply(buffer, message.Sequence, message.T1, hostNs, hostNs)));
            }
            else if (message.Type == MediaType.Keepalive)
            {
                keepalivesWhileProbing++;
            }
        }

        Assert.InRange(probes, 4, 7);
        Assert.Equal(0, keepalivesWhileProbing);

        // StreamEnd: the client says Bye on the control stream and ends once the host acknowledged it.
        n = MediaWriter.WriteRecord(buffer, RecordKind.StreamEnd, 0, 0, 0, 0, EndReason.Done);
        raw.SendRecord(RecordKind.StreamEnd, buffer.AsSpan(RecordHeaderBytes, n - RecordHeaderBytes));
        watch.Restart();
        while (client.IsAlive && watch.Elapsed < Generous)
        {
            if (raw.TryReceiveMedia(TimeSpan.FromMilliseconds(20), out MediaMessage message) && message.Type == MediaType.Control)
            {
                Take(raw, buffer, kinds);
            }
        }

        Assert.True(client.Join(Generous), "the client did not end");
        Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(900), $"the client ended {watch.Elapsed} after StreamEnd");
        Assert.Equal([RecordKind.StreamRequest, RecordKind.Bye], kinds);
        Assert.NotNull(result);
        Assert.Equal(0, result.ExitCode);
        Assert.True(result.Accepted);
        Assert.True(result.Ended);
        Assert.InRange(result.Report.ProbesSent, probes, probes + 1);
        Assert.InRange(result.Report.ProbesAnswered, probes - 1, probes);
        Assert.NotNull(result.Report.MinRoundTripNs);
        Assert.InRange(result.Report.MinRoundTripNs.Value, 0, 1_000_000_000);
    }

    [Fact]
    public void ClassifiesTheFramesTheStreamEndsOn()
    {
        var parameters = new StreamParameters(4, 120, 64, 64, 8000, 8000);
        using var scripted = new Scripted(parameters);
        scripted.Accept();

        // Frame 0 arrives whole. Frame 1 keeps one of its packets and nothing follows it, so no loss timer ever runs
        // for it: only the end of the stream says that it will not complete.
        scripted.Send(Scripted.Packets(0, FrameKind.Key, 0));
        scripted.Send(Scripted.Packets(1, FrameKind.Delta, 0)[..1]);
        ClientResult result = scripted.End();

        Assert.Equal(0, result.ExitCode);
        Assert.True(result.Ended);
        Assert.Equal(1, result.Complete);
        Assert.Equal(1, result.Incomplete);
        Assert.Equal(2, result.Missing);
        Assert.Equal(0, result.ReferenceLost);
        Assert.Empty(result.Rejected);
    }

    [Fact]
    public void ReportsTheMediaPacketsTheTransportDropped()
    {
        var parameters = new StreamParameters(4, 120, 64, 64, 8000, 8000);
        using var scripted = new Scripted(parameters);
        scripted.Accept();
        scripted.Send(Scripted.Packets(0, FrameKind.Key, 0));

        // A first packet whose shard count is not the packetiser's for its frame bytes, then two packets of a frame
        // more than the 64-frame window behind the newest (spec section 12).
        var inconsistent = new byte[MediaLimits.MediaHeaderBytes + 1000];
        MediaWriter.WriteMediaHead(inconsistent, 1, 0, 1, 0, 4, 1, false, false, 0, Scripted.DeltaBytes, 1000);
        scripted.Send([inconsistent]);
        scripted.Send(Scripted.Packets(70, FrameKind.Key, 70)[..1]);
        scripted.Send(Scripted.Packets(2, FrameKind.Delta, 0)[..2]);
        ClientResult result = scripted.End();

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(1, result.Complete);
        Assert.Equal(
            [new KeyValuePair<string, long>("media-inconsistent", 1), new KeyValuePair<string, long>("media-stale", 2)],
            result.Rejected
        );
        Assert.Equal(result.Rejected, result.Report.Rejected);
    }

    [Fact]
    public void CarriesTheTransportCounters()
    {
        var parameters = new StreamParameters(8, 120, 64, 64, 8000, 8000);
        using var scripted = new Scripted(parameters);
        scripted.Accept();

        // Frames 1 to 3 lose their first data shard and complete through parity. Frame 4 keeps one packet and never
        // completes, so frames 5 and 6 arrive whole and cannot be decoded. Frame 7 is a recovery frame over frame 3.
        // Eight frames, so that no ninth takes a buffer.
        scripted.Send(Scripted.Packets(0, FrameKind.Key, 0));
        for (uint frame = 1; frame <= 3; frame++)
        {
            scripted.Send(Scripted.Packets(frame, FrameKind.Delta, frame - 1)[1..]);
        }

        scripted.Send(Scripted.Packets(4, FrameKind.Delta, 3)[..1]);
        scripted.Send(Scripted.Packets(5, FrameKind.Delta, 4));
        scripted.Send(Scripted.Packets(6, FrameKind.Delta, 5));
        scripted.Send(Scripted.Packets(7, FrameKind.Recovery, 3));
        ClientResult result = scripted.End(framesSent: 8, congestionSkips: 4);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(5, result.Complete);
        Assert.Equal(1, result.Incomplete);
        Assert.Equal(2, result.Missing);
        Assert.Equal(0, result.KeyFrames);
        Assert.Equal(1, result.RecoveryFrames);
        Assert.Equal(2, result.ReferenceLost);
        Assert.Equal(3, result.FecRecoveredFrames);
        Assert.Equal(4, result.CongestionSkips);
        Assert.Empty(result.Rejected);

        // Frame 4 was lost in the network; frames 5 and 6 are the two reference-lost frames.
        TimelineSummary delivery = result.Report.Timeline;
        Assert.Equal(12, delivery.Captured);
        Assert.Equal(1, delivery.LostInNetwork);
        Assert.Equal(2, result.Report.ReferenceLost);
        Assert.Equal(4, result.Report.CongestionSkips);
        Assert.Equal<long?>(12 - delivery.Shown, delivery.Dropped);
        Assert.Equal<long?>(4 + 1 + 2 + delivery.DecodeFailed + delivery.Replaced, delivery.Dropped);
    }

    private static void Take(SecureRawHost raw, byte[] buffer, List<RecordKind> kinds)
    {
        while (raw.Control.TryTakeRecord(buffer, out RecordKind kind, out _))
        {
            kinds.Add(kind);
        }
    }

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

    // Refuses one frame with a verdict; checks every other one as the reference sink does.
    private sealed class VerdictSink(uint refuse, FrameVerdict verdict) : IFrameSink
    {
        private readonly VerifyingSink _inner = new(SinkChecks.Integrity);

        public void Start(int framesPerSecond) { }

        public FrameVerdict Frame(uint frameNumber, ReadOnlySpan<byte> bytes) =>
            frameNumber == refuse ? verdict : _inner.Frame(frameNumber, bytes);
    }

    private sealed class DecodedFrames
    {
        private readonly List<uint> _frames = [];

        public void Add(uint frame)
        {
            lock (_frames)
            {
                _frames.Add(frame);
            }
        }

        public uint[] Frames
        {
            get
            {
                lock (_frames)
                {
                    return [.. _frames];
                }
            }
        }
    }

    private sealed class RecordingDecoder(IVideoDecoder inner, DecodedFrames decoded) : IVideoDecoder
    {
        public DecoderCapabilities Capabilities => inner.Capabilities;

        public CodecStatus Start(VideoFormat format) => inner.Start(format);

        public CodecStatus Decode(uint frameNumber, ReadOnlySpan<byte> bitstream, out DecodedFrame frame)
        {
            CodecStatus status = inner.Decode(frameNumber, bitstream, out frame);
            if (status == CodecStatus.Ok)
            {
                decoded.Add(frameNumber);
            }
            return status;
        }

        public void Release(in DecodedFrame frame) => inner.Release(frame);

        public void Stop() => inner.Stop();

        public void Dispose() => inner.Dispose();
    }

    private sealed class CountingSink : IFrameSink
    {
        private readonly VerifyingSink _inner = new(SinkChecks.Integrity);
        private int _frames;
        private int _refused;

        public int Frames => Volatile.Read(ref _frames);

        public int Refused => Volatile.Read(ref _refused);

        public void Start(int framesPerSecond) { }

        public FrameVerdict Frame(uint frameNumber, ReadOnlySpan<byte> bytes)
        {
            FrameVerdict verdict = _inner.Frame(frameNumber, bytes);
            Interlocked.Increment(ref _frames);
            if (verdict != FrameVerdict.Ok)
            {
                Interlocked.Increment(ref _refused);
            }

            return verdict;
        }
    }

    // A raw host whose messages a test scripts, and a client session in the media format running against it.
    private sealed class Scripted : IDisposable
    {
        public const int DeltaBytes = 3000;
        private const int KeyBytes = 6000;
        private readonly SecureRawHost _raw;
        private readonly IDatagramSocket _clientSocket;
        private readonly StreamParameters _parameters;
        private readonly Thread _client;
        private readonly byte[] _buffer = new byte[MediaLimits.MaxPlaintext];
        private readonly List<RecordKind> _kinds = [];
        private ClientResult? _result;

        public Scripted(StreamParameters parameters)
        {
            _parameters = parameters;
            var network = new SimulatedDatagramNetwork();
            var keys = new PairedKeys();
            _raw = new SecureRawHost(network.Open(HostAddress), ClientAddress.Serialize(), keys.Host);
            _raw.ServeMedia();
            _clientSocket = network.Open(ClientAddress);
            var media = new SimulatedMedia(parameters);
            var session = new ClientSession(
                _clientSocket,
                HostAddress,
                parameters,
                new VerifyingSink(SinkChecks.Integrity),
                media.Decoder,
                media.Presenter,
                media.Options,
                SystemClock.Instance,
                TimeSpan.FromSeconds(30),
                keys.ClientSecurity()
            )
            { };
            _client = new Thread(() => _result = session.Run(CancellationToken.None)) { IsBackground = true };
            _client.Start();
        }

        // The packets of one reference frame, as the host's packetiser writes them.
        public static List<byte[]> Packets(uint frame, FrameKind kind, uint reference)
        {
            var bytes = new byte[kind == FrameKind.Key ? KeyBytes : DeltaBytes];
            ReferenceFrames.Write(frame, reference, kind, bytes);
            var packetiser = new Packetiser(new ReedSolomon(), bytes.Length);
            packetiser.Load(frame, bytes, kind, reference, 0.10, true);
            var plaintext = new byte[MediaLimits.MaxPlaintext];
            var packets = new List<byte[]>();
            while (packetiser.TryNext(plaintext, out int length))
            {
                packets.Add(plaintext[..length]);
            }

            return packets;
        }

        // Takes the client's StreamRequest and accepts it as asked.
        public void Accept()
        {
            var watch = Stopwatch.StartNew();
            while (!_kinds.Contains(RecordKind.StreamRequest))
            {
                Assert.True(watch.Elapsed < Generous, "no StreamRequest arrived");
                if (_raw.TryReceiveMedia(TimeSpan.FromMilliseconds(20), out _))
                {
                    Take(_raw, _buffer, _kinds);
                }
            }

            int n = MediaWriter.WriteRecord(_buffer, RecordKind.StreamAccept, _parameters);
            _raw.SendRecord(RecordKind.StreamAccept, _buffer.AsSpan(RecordHeaderBytes, n - RecordHeaderBytes));
        }

        public void Send(IEnumerable<byte[]> plaintexts)
        {
            foreach (byte[] plaintext in plaintexts)
            {
                _raw.Sealed(plaintext);
            }
        }

        // StreamEnd, then the client's Bye acknowledged: the session's result.
        public ClientResult End(uint framesSent = 0, uint congestionSkips = 0)
        {
            int n = MediaWriter.WriteRecord(_buffer, RecordKind.StreamEnd, framesSent, 0, 0, congestionSkips, EndReason.Done);
            _raw.SendRecord(RecordKind.StreamEnd, _buffer.AsSpan(RecordHeaderBytes, n - RecordHeaderBytes));
            var watch = Stopwatch.StartNew();
            while (_client.IsAlive && watch.Elapsed < Generous)
            {
                _raw.TryReceiveMedia(TimeSpan.FromMilliseconds(20), out _);
            }

            Assert.True(_client.Join(Generous), "the client did not end");
            Assert.NotNull(_result);
            return _result;
        }

        public void Dispose()
        {
            _raw.Dispose();
            _clientSocket.Dispose();
        }
    }

    // A host endpoint on its own thread, its links over the reference encoder, and a client session in the media
    // format that has not run yet.
    private sealed class Pair : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly LockedLog _log = new();
        private readonly Thread _host;
        private readonly IDatagramSocket _clientSocket;

        public Pair(
            StreamParameters parameters,
            IDatagramSocket hostSocket,
            IDatagramSocket clientSocket,
            IPEndPoint clientTalksTo,
            PairedKeys? keys = null,
            IFrameSink? sink = null,
            Func<IVideoDecoder>? decoders = null
        )
        {
            keys ??= new PairedKeys();
            _clientSocket = clientSocket;
            var endpoint = new HostEndpoint(
                hostSocket,
                () =>
                {
                    var screen = new SimulatedScreen(SystemClock.Instance);
                    return new InProcessWorkerLink(
                        () => new SimulatedCapture(screen),
                        () => new ReferenceEncoder(screen.Clock, TimeSpan.Zero),
                        screen.Clock
                    );
                },
                SystemClock.Instance,
                _log,
                keys.HostSecurity()
            );
            _host = new Thread(() => endpoint.Run(_stop.Token)) { IsBackground = true };
            _host.Start();
            var media = new SimulatedMedia(parameters);
            Session = new ClientSession(
                clientSocket,
                clientTalksTo,
                parameters,
                sink ?? Sink,
                decoders ?? media.Decoder,
                media.Presenter,
                media.Options,
                SystemClock.Instance,
                TimeSpan.FromSeconds(60),
                keys.ClientSecurity()
            )
            { };
        }

        public CountingSink Sink { get; } = new();

        public ClientSession Session { get; }

        public List<string> HostLines() => _log.Lines();

        // The host's line for the end of its media session.
        public string WaitClose(TimeSpan timeout)
        {
            string? close = null;
            Assert.True(
                Wait(
                    () =>
                    {
                        close = _log.Lines()
                            .FirstOrDefault(l =>
                                l.StartsWith("session ", StringComparison.Ordinal)
                                && l.Contains(" close peer ", StringComparison.Ordinal)
                            );
                        return close is not null;
                    },
                    timeout
                ),
                "the host's session did not close: " + string.Join(" | ", _log.Lines())
            );
            return close!;
        }

        public void Dispose()
        {
            _stop.Cancel();
            Assert.True(_host.Join(TimeSpan.FromSeconds(5)));
            _clientSocket.Dispose();
            _stop.Dispose();
        }
    }
}
