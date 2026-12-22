using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Doment.Core;
using Doment.Core.Seams;
using Doment.Core.TestStream;
using Doment.Core.Timing;
using Doment.Core.Transport;
using Doment.Protocol.Media;
using Doment.Simulation;

namespace Doment.Client.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ClientGroup
{
    public const string Name = "Client";
}

public enum ExitCase
{
    Done,
    Corrupt,
    Interrupted,
    NoAnswer,
    Busy,
}

public enum StartFailure
{
    Decoder,
    Presenter,
}

public enum StallRule
{
    HostSilentAfterTenFrames,
    TimeoutOnLongerStream,
    InterruptBeforeAccept,
}

[Collection(ClientGroup.Name)]
public sealed class ClientSessionTests
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(10);
    private static readonly StreamParameters Three = new(3, 60, 64, 64);

    [Theory]
    [InlineData(StartFailure.Decoder)]
    [InlineData(StartFailure.Presenter)]
    public void StartFailureExits6(StartFailure seam)
    {
        var unavailable = new CodecFaults { StartStatus = CodecStatus.Unavailable };
        var media = new SimulatedMedia(
            Three,
            decoderFaults: seam == StartFailure.Decoder ? unavailable : null,
            presenterFaults: seam == StartFailure.Presenter ? unavailable : null
        );
        using var pair = new ScriptedPair(Three, media: media);
        ClientResult result = pair.Finish(Generous);
        Thread.Sleep(300);

        Assert.Equal(6, result.ExitCode);
        Assert.Equal(seam == StartFailure.Decoder ? "decoder Unavailable" : "presenter Unavailable", result.Failure);
        Assert.Equal(0, pair.Host.Datagrams);
        Assert.Equal(6, result.Report.ExitCode);
        Assert.False(result.Report.Accepted);
    }

    [Theory]
    [InlineData(ExitCase.Done, 0)]
    [InlineData(ExitCase.Corrupt, 1)]
    [InlineData(ExitCase.Interrupted, 3)]
    [InlineData(ExitCase.NoAnswer, 4)]
    [InlineData(ExitCase.Busy, 5)]
    public void ReportOnEveryExit(ExitCase exit, int code)
    {
        using var pair = new ScriptedPair(Three);
        pair.Host.WaitFor(RecordKind.StreamRequest, Generous);
        switch (exit)
        {
            case ExitCase.Done:
            case ExitCase.Corrupt:
                pair.Host.AnswerProbes(0);
                pair.Host.Accept(Three);
                for (uint f = 0; f < Three.Frames; f++)
                {
                    pair.Host.Frame(f, corruptByte: exit == ExitCase.Corrupt && f == 1 ? 100 : null);
                }

                pair.Host.End(Three.Frames, 0);
                break;

            case ExitCase.Interrupted:
                pair.Host.Accept(Three);
                pair.Host.Frame(0);
                Thread.Sleep(300);
                pair.Interrupt();
                break;

            case ExitCase.Busy:
                pair.Host.Busy(BusyReason.Busy);
                break;

            default:
                break;
        }

        ClientResult result = pair.Finish(TimeSpan.FromSeconds(15));

        Assert.Equal(code, result.ExitCode);
        HarnessReportModel report = result.Report;
        Assert.Equal(code, report.ExitCode);
        Assert.Equal(result.Accepted, report.Accepted);
        Assert.Equal(result.Ended, report.Ended);
        TimelineSummary timeline = report.Timeline;
        if (exit == ExitCase.Interrupted)
        {
            Assert.Null(report.WorkerEnd);
            Assert.Null(timeline.Captured);
            Assert.Null(timeline.Skipped);
            Assert.Null(timeline.Dropped);
            Assert.Null(timeline.RingDrops);
            Assert.Null(timeline.EncodeFailed);
            Assert.Null(timeline.LostInNetwork);
        }

        if (exit is ExitCase.Done or ExitCase.Corrupt)
        {
            Assert.Equal(EndReason.Done, report.WorkerEnd);
            Assert.Equal<long?>(Three.Frames, timeline.Captured);
        }

        if (exit is ExitCase.NoAnswer or ExitCase.Busy)
        {
            StageStats[] stages =
            [
                timeline.Encode,
                timeline.Send,
                timeline.Receive,
                timeline.Decode,
                timeline.Present,
                timeline.EndToEnd,
            ];
            Assert.All(stages, stage => Assert.Equal(new StageStats(0, null, null, null, null), stage));
        }
    }

    [Fact]
    public void SendsProbes()
    {
        var parameters = new StreamParameters(600, 60, 64, 64);
        using var pair = new ScriptedPair(parameters);
        pair.Host.WaitFor(RecordKind.StreamRequest, Generous);
        Thread.Sleep(300);
        Assert.Equal(0, pair.Host.Count(MediaType.Probe));
        long accepted = Stopwatch.GetTimestamp();
        pair.Host.Accept(parameters);
        Thread.Sleep(1300);
        pair.Interrupt();
        pair.Finish(Generous);

        List<Received> probes = pair.Host.All(MediaType.Probe);
        Assert.InRange(probes.Count(p => ScriptedHost.Seconds(accepted, p.At) <= 1.0), 4, 6);
        for (int i = 0; i < probes.Count; i++)
        {
            Assert.True(i == 0 || probes[i].Sequence > probes[i - 1].Sequence, $"probe {i} reuses a sequence");
            long receivedNs = Nanoseconds.FromTicks(probes[i].At, Stopwatch.Frequency);
            Assert.InRange(receivedNs - probes[i].T1, 0, 50_000_000);
        }
    }

    [Fact]
    public void ProbesStopAfterEnd()
    {
        var parameters = new StreamParameters(600, 60, 64, 64);
        using var pair = new ScriptedPair(parameters);
        pair.Host.WaitFor(RecordKind.StreamRequest, Generous);
        pair.Host.Accept(parameters);
        Thread.Sleep(500);
        Assert.True(pair.Host.Count(MediaType.Probe) > 0, "no Probe before the End");
        pair.Host.End(0, 0);
        pair.Host.WaitFor(RecordKind.Bye, Generous);
        int probes = pair.Host.Count(MediaType.Probe);
        ClientResult result = pair.Finish(Generous);

        Assert.True(result.Ended);
        // One Probe may already be on its way when the End arrives; the 500 ms Bye window would hold two more.
        Assert.InRange(pair.Host.Count(MediaType.Probe) - probes, 0, 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProbeRepliesFeedEstimate(bool unpublishedAndRepeated)
    {
        const long Offset = 5_000_000_000;
        var parameters = new StreamParameters(30, 60, 64, 64);
        using var pair = new ScriptedPair(parameters);
        pair.Host.WaitFor(RecordKind.StreamRequest, Generous);
        pair.Host.AnswerProbes(Offset);
        pair.Host.Accept(parameters);
        Received probe = pair.Host.WaitFor(MediaType.Probe, Generous, nth: 2);
        if (unpublishedAndRepeated)
        {
            // Holding each for 1 s at the host makes its round trip negative, so either would win the window if taken.
            long t2 = probe.T1 + Offset;
            pair.Host.ProbeReply(probe.Sequence + 1000, probe.T1, t2, t2 + 1_000_000_000);
            pair.Host.ProbeReply(probe.Sequence, probe.T1, t2, t2 + 1_000_000_000);
        }

        for (uint f = 0; f < parameters.Frames; f++)
        {
            pair.Host.Frame(f);
            long sent = NowNs() + Offset;
            pair.Host.Timing(f, sent - 2_000_000, sent - 1_000_000, sent);
        }

        pair.Host.End(parameters.Frames, 0);
        ClientResult result = pair.Finish(Generous);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(30, result.Complete);
        OffsetEstimate estimate = Assert.NotNull(pair.Session.Timeline.Summarize(null, parameters.Frames).FinalEstimate);
        Assert.InRange(estimate.OffsetNs - (Offset - (estimate.RoundTripNs / 2)), -1, 1);
        Assert.InRange(estimate.BoundNs - (estimate.RoundTripNs / 2), -1, 1);
        // Plus 1 ns: the sample and the bound each halve in integers.
        Assert.InRange(Math.Abs(estimate.OffsetNs - Offset), 0, estimate.BoundNs + 1);
    }

    [Fact]
    public void TimingJoinsFrames()
    {
        const long Encode = 1_000_000;
        const long Send = 2_000_000;
        const long Later = 500_000_000;
        using var pair = new ScriptedPair(Three);
        pair.Host.WaitFor(RecordKind.StreamRequest, Generous);
        long origin = NowNs();
        long[] captures = [origin, origin + 16_000_000, origin + 32_000_000];

        pair.Host.Timing(0, captures[0], captures[0] + Encode, captures[0] + Send);
        Thread.Sleep(300);
        Assert.Equal(0, pair.Host.Count(MediaType.Keepalive));
        Assert.Equal(0, pair.Host.Count(MediaType.Probe));

        pair.Host.AnswerProbes(0);
        pair.Host.Accept(Three);
        pair.Host.WaitFor(MediaType.Probe, Generous);
        pair.Host.Frame(0);
        pair.Host.Frame(1);
        pair.Host.Timing(1, captures[1], captures[1] + Encode, captures[1] + Send);
        pair.Host.Frame(2);
        pair.Host.Timing(2, captures[2], captures[2] + Encode, captures[2] + Send);
        pair.Host.Timing(2, captures[2] + Later, captures[2] + Encode + Later, captures[2] + Send + Later);
        pair.Host.Timing(Three.Frames, origin, origin, origin);

        // Timing alone, then ProbeReply alone, each for longer than the 3-second stall rule.
        pair.Host.AnswerProbes(null);
        for (int i = 0; i < 9; i++)
        {
            Thread.Sleep(400);
            pair.Host.Timing(0, captures[0] + Later, captures[0] + Later, captures[0] + Later);
        }

        pair.Host.AnswerProbes(0);
        Thread.Sleep(3600);
        pair.Host.End(Three.Frames, 0);
        ClientResult result = pair.Finish(Generous);

        Assert.Equal(0, result.ExitCode);
        Assert.True(result.Ended);
        Assert.Equal(3, result.Complete);
        Assert.Empty(result.Rejected);
        TimelineSummary summary = pair.Session.Timeline.Summarize(null, Three.Frames);
        Assert.Equal(3, summary.TimingsReceived);
        long bound = Assert.NotNull(summary.MaxBoundNs);
        for (uint f = 0; f < Three.Frames; f++)
        {
            FrameRecord record = Assert.Single(summary.Frames, r => r.Frame == f);
            long offset = Assert.NotNull(record.OffsetNs);
            Assert.InRange(offset, -bound, bound);
            Assert.Equal<long?>(captures[f] - offset, record.CaptureNs);
            Assert.Equal<long?>(captures[f] + Encode - offset, record.EncodedNs);
            Assert.Equal<long?>(captures[f] + Send - offset, record.SentNs);
        }
    }

    [Fact]
    public void BusyEndsSession()
    {
        using var pair = new ScriptedPair(Three);
        pair.Host.WaitFor(RecordKind.StreamRequest, Generous);
        pair.Host.Busy(BusyReason.Busy);

        ClientResult result = pair.Finish(Generous);
        Thread.Sleep(300);

        Assert.Equal(5, result.ExitCode);
        Assert.Equal(BusyReason.Busy, result.Busy);
        Assert.False(result.Accepted);
        Assert.Equal(0, pair.Host.Count(MediaType.Keepalive));
        Assert.Equal(0, pair.Host.Count(RecordKind.Bye));
    }

    [Fact]
    public void IgnoresAndRejects()
    {
        using var pair = new ScriptedPair(Three);
        pair.Host.WaitFor(RecordKind.StreamRequest, Generous);
        var buffer = new byte[MediaLimits.MaxPlaintext];

        // A datagram from another address, a record only a client sends, an accept of other parameters and a Media
        // packet that contradicts itself.
        pair.Rogue.Send(buffer.AsSpan(0, MediaWriter.WriteKeepalive(buffer)), pair.ClientAddress);
        pair.Host.Bye();
        pair.Host.Accept(Three with { Frames = 4 });
        pair.Host.Accept(Three);
        pair.Host.Raw(InconsistentPacket());
        for (uint f = 0; f < 3; f++)
        {
            pair.Host.Frame(f);
        }

        pair.Host.End(3, 0);
        ClientResult result = pair.Finish(Generous);

        Assert.Equal(0, result.ExitCode);
        Assert.True(result.Ended);
        Assert.Equal(3, result.Complete);
        Assert.Equal(
            [
                new KeyValuePair<string, long>("control-record-kind", 1),
                new KeyValuePair<string, long>("media-inconsistent", 1),
                new KeyValuePair<string, long>("accept-mismatch", 1),
            ],
            result.Rejected
        );
    }

    [Fact]
    public void ReasonsOutsideTheirRangeAreRejected()
    {
        using var pair = new ScriptedPair(Three);
        pair.Host.WaitFor(RecordKind.StreamRequest, Generous);

        // Reason bytes no version-1 host sends, as a later version's host might: neither record ends the session.
        pair.Host.Busy(0);
        pair.Host.Accept(Three);
        for (uint f = 0; f < 3; f++)
        {
            pair.Host.Frame(f);
        }

        pair.Host.End(3, 0, (EndReason)9);
        pair.Host.End(3, 0);
        ClientResult result = pair.Finish(Generous);

        Assert.Equal(0, result.ExitCode);
        Assert.True(result.Ended);
        Assert.Null(result.Busy);
        Assert.Equal(EndReason.Done, result.Report.WorkerEnd);
        Assert.Equal(
            [new KeyValuePair<string, long>("busy-reason", 1), new KeyValuePair<string, long>("end-reason", 1)],
            result.Rejected
        );
    }

    [Fact]
    public void NullSecurityThrows()
    {
        var media = new SimulatedMedia(Three);
        var network = new SimulatedDatagramNetwork();
        using IDatagramSocket socket = network.Open(new IPEndPoint(IPAddress.Parse("10.0.0.9"), 40000));

        ArgumentNullException thrown = Assert.Throws<ArgumentNullException>(() =>
            new ClientSession(
                socket,
                new IPEndPoint(IPAddress.Parse("10.0.0.1"), 7000),
                Three,
                new VerifyingSink(SinkChecks.Integrity),
                media.Decoder,
                media.Presenter,
                media.Options,
                SystemClock.Instance,
                Generous,
                null!
            )
        );

        Assert.Equal("security", thrown.ParamName);
    }

    [Fact]
    public void FailedEndIsReported()
    {
        using var pair = new ScriptedPair(Three);
        pair.Host.WaitFor(RecordKind.StreamRequest, Generous);
        pair.Host.Accept(Three);
        pair.Host.Frame(0);
        pair.Host.End(1, 0, EndReason.Failed);
        ClientResult result = pair.Finish(Generous);

        Assert.True(result.Ended);
        Assert.Equal(EndReason.Failed, result.Report.WorkerEnd);
        Assert.Equal("failed", EndReason.Failed.Identifier());
        Assert.Empty(result.Rejected);
    }

    [Fact]
    public void EndWithoutAcceptEnds()
    {
        using var pair = new ScriptedPair(Three);
        pair.Host.WaitFor(RecordKind.StreamRequest, Generous);
        pair.Host.End(0, 0);
        ClientResult result = pair.Finish(Generous);
        Thread.Sleep(300);

        Assert.True(result.Ended);
        Assert.False(result.Accepted);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(1, pair.Host.Count(RecordKind.StreamRequest));
    }

    [Fact]
    public void KeepalivesAndEnd()
    {
        using var pair = new ScriptedPair(Three);
        pair.Host.WaitFor(RecordKind.StreamRequest, Generous);
        Thread.Sleep(1800);
        pair.Host.End(0, 0);
        ClientResult result = pair.Finish(Generous);

        Assert.True(result.Ended);
        Assert.False(result.Accepted);
        List<long> keepalives = pair.Host.Times(MediaType.Keepalive);
        Assert.True(keepalives.Count >= 3, $"{keepalives.Count} keepalives");
        for (int i = 1; i < keepalives.Count; i++)
        {
            Assert.InRange(ScriptedHost.Seconds(keepalives[i - 1], keepalives[i]), 0.4, 0.6);
        }
    }

    [Theory]
    [InlineData(StallRule.HostSilentAfterTenFrames)]
    [InlineData(StallRule.TimeoutOnLongerStream)]
    [InlineData(StallRule.InterruptBeforeAccept)]
    public void StallTimeoutAndInterrupt(StallRule rule)
    {
        var parameters = new StreamParameters(600, 60, 64, 64);
        TimeSpan timeout = rule == StallRule.TimeoutOnLongerStream ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(30);
        using var pair = new ScriptedPair(parameters, timeout);
        pair.Host.WaitFor(RecordKind.StreamRequest, Generous);
        ClientResult result;
        switch (rule)
        {
            case StallRule.HostSilentAfterTenFrames:
            {
                pair.Host.Accept(parameters);
                // Read before the last frame goes out: the host waits a moment after each frame.
                long last = 0;
                for (uint f = 0; f < 10; f++)
                {
                    last = Stopwatch.GetTimestamp();
                    pair.Host.Frame(f);
                }

                result = pair.Finish(Generous);
                Received bye = pair.Host.WaitFor(RecordKind.Bye, Generous);
                Assert.InRange(ScriptedHost.Seconds(last, bye.At), 3.0, 4.0);
                Assert.True(result.Accepted);
                Assert.Equal(10, result.Complete);
                break;
            }

            case StallRule.TimeoutOnLongerStream:
            {
                pair.Host.Accept(parameters);
                var feeding = Stopwatch.StartNew();
                for (uint f = 0; !pair.Done && feeding.Elapsed < Generous; f++)
                {
                    pair.Host.Frame(f);
                    Thread.Sleep(50);
                }

                result = pair.Finish(Generous);
                Assert.InRange(feeding.Elapsed.TotalSeconds, 0.9, 2.0);
                break;
            }

            case StallRule.InterruptBeforeAccept:
                Thread.Sleep(300);
                pair.Interrupt();
                result = pair.Finish(Generous);
                Assert.False(result.Accepted);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(rule), rule, null);
        }

        Thread.Sleep(300);
        Assert.Equal(3, result.ExitCode);
        Assert.False(result.Ended);
        Assert.Equal(rule == StallRule.InterruptBeforeAccept ? 0 : 1, pair.Host.Count(RecordKind.Bye));
    }

    [Fact]
    public void JsonLine()
    {
        using (var silent = new ScriptedPair(Three))
        {
            silent.Host.WaitFor(RecordKind.StreamRequest, Generous);
            silent.Interrupt();
            ClientResult interrupted = silent.Finish(Generous);
            string line = interrupted.ToJson();
            Assert.DoesNotContain('\n', line);
            using JsonDocument document = JsonDocument.Parse(line);
            JsonElement root = document.RootElement;
            Assert.Equal(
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
                ],
                root.EnumerateObject().Select(p => p.Name)
            );
            Assert.Matches("^[0-9a-f]{8}$", root.GetProperty("session").GetString());
            Assert.Equal("10.0.0.1:7000", root.GetProperty("peer").GetString());
            Assert.Equal(3, root.GetProperty("requested").GetInt64());
            Assert.Equal(JsonValueKind.False, root.GetProperty("accepted").ValueKind);
            Assert.Equal(3, root.GetProperty("missing").GetInt64());
            Assert.Equal(0, root.GetProperty("ringDrops").GetInt64());
            Assert.Equal("{}", root.GetProperty("rejected").GetRawText());
            Assert.Equal(JsonValueKind.False, root.GetProperty("ended").ValueKind);
        }

        using var pair = new ScriptedPair(Three);
        pair.Host.WaitFor(RecordKind.StreamRequest, Generous);
        pair.Host.Accept(Three);
        pair.Host.Raw(InconsistentPacket());
        pair.Host.Frame(0);
        pair.Host.Frame(1, corruptByte: 100);
        pair.Host.Frame(2);
        pair.Host.End(3, 2);
        ClientResult result = pair.Finish(Generous);

        Assert.Equal(1, result.Corrupt);
        Assert.True(result.Ended);
        Assert.Equal(1, result.ExitCode);
        using JsonDocument json = JsonDocument.Parse(result.ToJson());
        Assert.Equal("{\"media-inconsistent\":1}", json.RootElement.GetProperty("rejected").GetRawText());
        Assert.Equal(2, json.RootElement.GetProperty("ringDrops").GetInt64());
        Assert.Equal(JsonValueKind.True, json.RootElement.GetProperty("accepted").ValueKind);
    }

    // A first packet whose four data shards of 1,000 bytes cannot hold the frame bytes it names (spec section 12).
    private static byte[] InconsistentPacket()
    {
        var packet = new byte[MediaLimits.MediaHeaderBytes + 1000];
        MediaWriter.WriteMediaHead(packet, 0, 0, 1, 0, 4, 1, true, false, 0, SecureRawHost.KeyBytes, 1000);
        return packet;
    }

    private static long NowNs() => Nanoseconds.FromTicks(Stopwatch.GetTimestamp(), Stopwatch.Frequency);
}

// The simulated decoder and presenter of one family, on the system clock, as connect builds them: refresh at the
// stream's rate, deadline 33 ms, anchor fps / 2. Instances after the first are created as recreated.
internal sealed class SimulatedMedia(
    StreamParameters parameters,
    CodecFaults? decoderFaults = null,
    CodecFaults? presenterFaults = null,
    CodecFaults[]? decoderSeries = null,
    CodecFaults[]? presenterSeries = null
)
{
    private int _decoders;
    private int _presenters;

    public SimulatedVideoFamily Family { get; } = new();

    public PresentOptions Options { get; } = new(parameters.FramesPerSecond, 33);

    public int DecodersCreated => Volatile.Read(ref _decoders);

    public int PresentersCreated => Volatile.Read(ref _presenters);

    public IVideoDecoder Decoder()
    {
        int n = Interlocked.Increment(ref _decoders);
        return new SimulatedDecoder(
            SystemClock.Instance,
            TimeSpan.Zero,
            Family,
            Nth(decoderSeries, n) ?? decoderFaults,
            recreated: n > 1
        );
    }

    public IFramePresenter Presenter()
    {
        int n = Interlocked.Increment(ref _presenters);
        return new SimulatedPresenter(
            SystemClock.Instance,
            Family,
            (uint)(parameters.FramesPerSecond / 2),
            Nth(presenterSeries, n) ?? presenterFaults,
            recreated: n > 1
        );
    }

    // Instance n (from 1) takes the series' n-th faults, or none past its end.
    private static CodecFaults? Nth(CodecFaults[]? series, int n) =>
        series is not null && n <= series.Length ? series[n - 1] : null;
}

// What the scripted host received: a message of the media format, or one record of a Control message (Record set).
internal sealed record Received(MediaType Type, RecordKind? Record, long At, uint Sequence, long T1);

// A client running ClientSession on its own thread against a host scripted from MediaWriter.
internal sealed class ScriptedPair : IDisposable
{
    public static readonly IPEndPoint HostAddress = new(IPAddress.Parse("10.0.0.1"), 7000);
    private static readonly IPEndPoint ClientEndpoint = new(IPAddress.Parse("10.0.0.2"), 40000);
    private static readonly IPEndPoint RogueEndpoint = new(IPAddress.Parse("10.0.0.9"), 7000);

    private readonly SimulatedDatagramNetwork _network = new();
    private readonly IDatagramSocket _clientSocket;
    private readonly CancellationTokenSource _interrupt = new();
    private readonly Thread _thread;
    private ClientResult? _result;

    public ScriptedPair(StreamParameters parameters, TimeSpan? timeout = null, SimulatedMedia? media = null)
    {
        media ??= new SimulatedMedia(parameters);
        new SimulatedKeyStore().Open(out IDeviceKey? hostKey);
        new SimulatedKeyStore().Open(out IDeviceKey? clientKey);
        Host = new ScriptedHost(_network.Open(HostAddress), ClientAddress, hostKey!);
        Rogue = _network.Open(RogueEndpoint);
        _clientSocket = _network.Open(ClientEndpoint);
        Session = new ClientSession(
            _clientSocket,
            HostAddress,
            parameters,
            new VerifyingSink(SinkChecks.Integrity),
            media.Decoder,
            media.Presenter,
            media.Options,
            SystemClock.Instance,
            timeout ?? TimeSpan.FromSeconds(30),
            new ClientSecurity(clientKey!, hostKey!.PublicKey)
        );
        _thread = new Thread(() => Volatile.Write(ref _result, Session.Run(_interrupt.Token))) { IsBackground = true };
        _thread.Start();
    }

    public ScriptedHost Host { get; }

    public ClientSession Session { get; }

    public IDatagramSocket Rogue { get; }

    public SocketAddress ClientAddress { get; } = ClientEndpoint.Serialize();

    public bool Done => !_thread.IsAlive;

    public void Interrupt() => _interrupt.Cancel();

    public ClientResult Finish(TimeSpan within)
    {
        Assert.True(_thread.Join(within), "the client session did not end");
        return Volatile.Read(ref _result)!;
    }

    public void Dispose()
    {
        _interrupt.Cancel();
        _thread.Join(TimeSpan.FromSeconds(10));
        _interrupt.Dispose();
        _clientSocket.Dispose();
        Rogue.Dispose();
        Host.Dispose();
    }
}

// A host scripted from MediaWriter over a real handshake: SecureRawHost answers the client's handshake with the
// host's key and opens what the client seals; this seals what it sends, keeps the host's side of the control stream
// and records what it receives: each message, and each record of a Control message as an entry of its own.
internal sealed class ScriptedHost : IDisposable
{
    private const long Silent = long.MinValue;
    private const int RecordHeaderBytes = 3;

    // Longer than a pass of the client's main thread, so a run of frames never finds the eight frame buffers in use.
    private static readonly TimeSpan FrameGap = TimeSpan.FromMilliseconds(4);

    private readonly SecureRawHost _raw;
    private readonly Lock _gate = new();
    private readonly Lock _controlGate = new();
    private readonly List<Received> _received = [];
    private readonly ControlStream _control = new(Stopwatch.Frequency);
    private readonly byte[] _buffer = new byte[MediaLimits.MaxPlaintext];
    private readonly byte[] _replyBuffer = new byte[MediaLimits.MaxPlaintext];
    private readonly byte[] _record = new byte[MediaLimits.MaxPlaintext];
    private long _probeOffsetNs = Silent;

    public ScriptedHost(IDatagramSocket socket, SocketAddress client, IDeviceKey key)
    {
        _raw = new SecureRawHost(socket, client, key) { Serve = Handle };
    }

    // Every datagram that reached the socket, parsed or not.
    public int Datagrams => _raw.Received().Count;

    public static double Seconds(long from, long to) => (double)(to - from) / Stopwatch.Frequency;

    // Seals plaintext on the connection the client opened.
    public void Raw(ReadOnlySpan<byte> plaintext) => _raw.Sealed(plaintext);

    public void Accept(StreamParameters parameters) =>
        Record(RecordKind.StreamAccept, MediaWriter.WriteRecord(_buffer, RecordKind.StreamAccept, parameters));

    public void Busy(BusyReason reason) =>
        Record(RecordKind.StreamBusy, MediaWriter.WriteRecord(_buffer, RecordKind.StreamBusy, reason));

    public void End(uint framesSent, uint ringDrops, EndReason reason = EndReason.Done) =>
        Record(RecordKind.StreamEnd, MediaWriter.WriteRecord(_buffer, RecordKind.StreamEnd, framesSent, ringDrops, 0, 0, reason));

    // A record only a client sends, which the client counts and drops.
    public void Bye() => Record(RecordKind.Bye, MediaWriter.WriteRecord(_buffer, RecordKind.Bye));

    public void Timing(uint frame, long captureNs, long encodedNs, long sentNs) =>
        Raw(_buffer.AsSpan(0, MediaWriter.WriteTiming(_buffer, frame, TimingOutcome.Sent, captureNs, encodedNs, sentNs)));

    public void ProbeReply(uint sequence, long t1, long t2, long t3) =>
        Raw(_buffer.AsSpan(0, MediaWriter.WriteProbeReply(_buffer, sequence, t1, t2, t3)));

    // With an offset, the receive thread answers each Probe at once with t2 = t3 = t1 + the offset; null stops it.
    public void AnswerProbes(long? offsetNs) => Volatile.Write(ref _probeOffsetNs, offsetNs ?? Silent);

    // One reference frame as the host's packetiser writes it: frame 0 a key frame, every other a delta over the frame
    // before it.
    public void Frame(uint number, int? corruptByte = null)
    {
        foreach (byte[] packet in SecureRawHost.FramePackets(number, corruptByte))
        {
            Raw(packet);
        }

        Thread.Sleep(FrameGap);
    }

    public int Count(MediaType type) => All(type).Count;

    public int Count(RecordKind kind) => All(kind).Count;

    public List<Received> All(MediaType type)
    {
        lock (_gate)
        {
            return [.. _received.Where(r => r.Record is null && r.Type == type)];
        }
    }

    public List<Received> All(RecordKind kind)
    {
        lock (_gate)
        {
            return [.. _received.Where(r => r.Record == kind)];
        }
    }

    public List<long> Times(MediaType type) => [.. All(type).Select(r => r.At)];

    public Received WaitFor(MediaType type, TimeSpan timeout, int nth = 1) => WaitFor(() => All(type), $"{type}", timeout, nth);

    public Received WaitFor(RecordKind kind, TimeSpan timeout, int nth = 1) => WaitFor(() => All(kind), $"{kind}", timeout, nth);

    public void Dispose() => _raw.Dispose();

    private static Received WaitFor(Func<List<Received>> all, string what, TimeSpan timeout, int nth)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            List<Received> found = all();
            if (found.Count >= nth)
            {
                return found[nth - 1];
            }

            if (watch.Elapsed > timeout)
            {
                Assert.Fail($"the host did not receive {what} #{nth}");
            }

            Thread.Sleep(5);
        }
    }

    // The record MediaWriter left in the buffer goes on the control stream, and what the stream has due goes out.
    private void Record(RecordKind kind, int written)
    {
        List<byte[]> due;
        lock (_controlGate)
        {
            Assert.True(_control.Enqueue(kind, _buffer.AsSpan(RecordHeaderBytes, written - RecordHeaderBytes)));
            due = Due();
        }

        Send(due);
    }

    // Under the control gate: new records, resends and acknowledgements that are due now. They are sent after the gate
    // is released, since the receive thread takes it while it holds the raw host's own lock.
    private List<byte[]> Due()
    {
        var due = new List<byte[]>();
        var plaintext = new byte[MediaLimits.MaxPlaintext];
        while (_control.TryWrite(Stopwatch.GetTimestamp(), plaintext, out int length))
        {
            due.Add(plaintext[..length]);
        }

        return due;
    }

    private void Send(List<byte[]> plaintexts)
    {
        foreach (byte[] plaintext in plaintexts)
        {
            Raw(plaintext);
        }
    }

    private void Handle(ReadOnlySpan<byte> plaintext, long at)
    {
        if (MediaParser.Parse(plaintext, out MediaMessage message) != MediaRejection.None)
        {
            return;
        }

        // Answered before it is recorded, so a test that saw the Probe knows its reply is already sent.
        long offset = Volatile.Read(ref _probeOffsetNs);
        if (message.Type == MediaType.Probe && offset != Silent)
        {
            long t = message.T1 + offset;
            Raw(_replyBuffer.AsSpan(0, MediaWriter.WriteProbeReply(_replyBuffer, message.Sequence, message.T1, t, t)));
        }

        var records = new List<RecordKind>();
        List<byte[]> due;
        lock (_controlGate)
        {
            if (message.Type == MediaType.Control)
            {
                _control.OnControl(message, at);
                while (_control.TryTakeRecord(_record, out RecordKind kind, out _))
                {
                    records.Add(kind);
                }
            }

            due = Due();
        }

        Send(due);
        lock (_gate)
        {
            if (message.Type != MediaType.Control)
            {
                _received.Add(new Received(message.Type, null, at, message.Sequence, message.T1));
            }

            foreach (RecordKind kind in records)
            {
                _received.Add(new Received(MediaType.Control, kind, at, 0, 0));
            }
        }
    }
}

internal sealed class LockedLog : TextWriter
{
    private readonly Lock _gate = new();
    private readonly StringBuilder _text = new();

    public override Encoding Encoding => Encoding.UTF8;

    public override void Write(char value)
    {
        lock (_gate)
        {
            _text.Append(value);
        }
    }

    public List<string> Lines()
    {
        lock (_gate)
        {
            return [.. _text.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)];
        }
    }
}
