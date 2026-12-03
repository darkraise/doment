using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Doment.Core;
using Doment.Core.Seams;
using Doment.Core.Timing;
using Doment.Core.Transport;
using Doment.Protocol.Skeleton;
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
        uint id = pair.Host.WaitFor(MessageType.Hello, Generous).Session;
        switch (exit)
        {
            case ExitCase.Done:
            case ExitCase.Corrupt:
                pair.Host.AnswerProbes(0);
                pair.Host.Accept(id, Three);
                for (uint f = 0; f < Three.Frames; f++)
                {
                    pair.Host.Frame(id, f, Three, corruptByte: exit == ExitCase.Corrupt && f == 1 ? 100 : null);
                }

                pair.Host.End(id, Three.Frames, 0);
                break;

            case ExitCase.Interrupted:
                pair.Host.Accept(id, Three);
                pair.Host.Frame(id, 0, Three);
                Thread.Sleep(300);
                pair.Interrupt();
                break;

            case ExitCase.Busy:
                pair.Host.Busy(id, BusyReason.Busy);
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
        uint id = pair.Host.WaitFor(MessageType.Hello, Generous).Session;
        Thread.Sleep(300);
        Assert.Equal(0, pair.Host.Count(MessageType.Probe));
        long accepted = Stopwatch.GetTimestamp();
        pair.Host.Accept(id, parameters);
        Thread.Sleep(1300);
        pair.Interrupt();
        pair.Finish(Generous);

        List<Received> probes = pair.Host.All(MessageType.Probe);
        Assert.InRange(probes.Count(p => ScriptedHost.Seconds(accepted, p.At) <= 1.0), 4, 6);
        for (int i = 0; i < probes.Count; i++)
        {
            Assert.Equal(id, probes[i].Session);
            Assert.True(i == 0 || probes[i].Sequence > probes[i - 1].Sequence, $"probe {i} reuses a sequence");
            long receivedNs = Nanoseconds.FromTicks(probes[i].At, Stopwatch.Frequency);
            Assert.InRange(receivedNs - (long)probes[i].T1, 0, 50_000_000);
        }
    }

    [Fact]
    public void ProbesStopAfterEnd()
    {
        var parameters = new StreamParameters(600, 60, 64, 64);
        using var pair = new ScriptedPair(parameters);
        uint id = pair.Host.WaitFor(MessageType.Hello, Generous).Session;
        pair.Host.Accept(id, parameters);
        Thread.Sleep(500);
        Assert.True(pair.Host.Count(MessageType.Probe) > 0, "no Probe before the End");
        pair.Host.End(id, 0, 0);
        pair.Host.WaitFor(MessageType.Bye, Generous);
        int probes = pair.Host.Count(MessageType.Probe);
        ClientResult result = pair.Finish(Generous);

        Assert.True(result.Ended);
        // One Probe may already be on its way when the End arrives; the 500 ms Bye window would hold two more.
        Assert.InRange(pair.Host.Count(MessageType.Probe) - probes, 0, 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProbeRepliesFeedEstimate(bool unpublishedAndRepeated)
    {
        const long Offset = 5_000_000_000;
        var parameters = new StreamParameters(30, 60, 64, 64);
        using var pair = new ScriptedPair(parameters);
        uint id = pair.Host.WaitFor(MessageType.Hello, Generous).Session;
        pair.Host.AnswerProbes(Offset);
        pair.Host.Accept(id, parameters);
        Received probe = pair.Host.WaitFor(MessageType.Probe, Generous, nth: 2);
        if (unpublishedAndRepeated)
        {
            // Holding each for 1 s at the host makes its round trip negative, so either would win the window if taken.
            ulong t2 = probe.T1 + Offset;
            pair.Host.ProbeReply(id, probe.Sequence + 1000, probe.T1, t2, t2 + 1_000_000_000);
            pair.Host.ProbeReply(id, probe.Sequence, probe.T1, t2, t2 + 1_000_000_000);
        }

        for (uint f = 0; f < parameters.Frames; f++)
        {
            pair.Host.Frame(id, f, parameters);
            long sent = NowNs() + Offset;
            pair.Host.Timing(id, f, sent - 2_000_000, sent - 1_000_000, sent);
        }

        pair.Host.End(id, parameters.Frames, 0);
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
        uint id = pair.Host.WaitFor(MessageType.Hello, Generous).Session;
        long origin = NowNs();
        long[] captures = [origin, origin + 16_000_000, origin + 32_000_000];

        pair.Host.Timing(id, 0, captures[0], captures[0] + Encode, captures[0] + Send);
        Thread.Sleep(300);
        Assert.Equal(0, pair.Host.Count(MessageType.Keepalive));
        Assert.Equal(0, pair.Host.Count(MessageType.Probe));

        pair.Host.AnswerProbes(0);
        pair.Host.Accept(id, Three);
        pair.Host.WaitFor(MessageType.Probe, Generous);
        pair.Host.Frame(id, 0, Three);
        pair.Host.Frame(id, 1, Three);
        pair.Host.Timing(id, 1, captures[1], captures[1] + Encode, captures[1] + Send);
        pair.Host.Frame(id, 2, Three);
        pair.Host.Timing(id, 2, captures[2], captures[2] + Encode, captures[2] + Send);
        pair.Host.Timing(id, 2, captures[2] + Later, captures[2] + Encode + Later, captures[2] + Send + Later);
        pair.Host.Timing(id, Three.Frames, origin, origin, origin);

        // Timing alone, then ProbeReply alone, each for longer than the 3-second stall rule.
        pair.Host.AnswerProbes(null);
        for (int i = 0; i < 9; i++)
        {
            Thread.Sleep(400);
            pair.Host.Timing(id, 0, captures[0] + Later, captures[0] + Later, captures[0] + Later);
        }

        pair.Host.AnswerProbes(0);
        Thread.Sleep(3600);
        pair.Host.End(id, Three.Frames, 0);
        ClientResult result = pair.Finish(Generous);

        Assert.Equal(0, result.ExitCode);
        Assert.True(result.Ended);
        Assert.Equal(3, result.Complete);
        Assert.Equal([new KeyValuePair<string, long>("frame-number", 1)], result.Rejected);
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
        Received hello = pair.Host.WaitFor(MessageType.Hello, Generous);
        pair.Host.Busy(hello.Session, BusyReason.Busy);

        ClientResult result = pair.Finish(Generous);
        Thread.Sleep(300);

        Assert.Equal(5, result.ExitCode);
        Assert.Equal(BusyReason.Busy, result.Busy);
        Assert.False(result.Accepted);
        Assert.Equal(0, pair.Host.Count(MessageType.Keepalive));
        Assert.Equal(0, pair.Host.Count(MessageType.Bye));
    }

    [Fact]
    public void IgnoresAndRejects()
    {
        using var pair = new ScriptedPair(Three);
        uint id = pair.Host.WaitFor(MessageType.Hello, Generous).Session;
        var buffer = new byte[SkeletonLimits.MaxDatagram];

        pair.Rogue.Send(buffer.AsSpan(0, SkeletonWriter.WriteEnd(buffer, id, 0, 0, 0, EndReason.Done)), pair.ClientAddress);
        pair.Host.Raw(buffer.AsSpan(0, SkeletonWriter.WriteEnd(buffer, id + 1, 0, 0, 0, EndReason.Done)));
        pair.Host.Raw(buffer.AsSpan(0, SkeletonWriter.WriteBye(buffer, id)));
        pair.Host.Raw(buffer.AsSpan(0, SkeletonWriter.WriteAccept(buffer, id, Three with { Frames = 4 })));
        pair.Host.Accept(id, Three);
        pair.Host.Raw(buffer.AsSpan(0, Fragmenter.Write(buffer, id, 0, new byte[Three.FrameBytes - 4], 0)));
        for (uint f = 0; f < 3; f++)
        {
            pair.Host.Frame(id, f, Three);
        }

        pair.Host.End(id, 3, 0);
        ClientResult result = pair.Finish(Generous);

        Assert.Equal(0, result.ExitCode);
        Assert.True(result.Ended);
        Assert.Equal(3, result.Complete);
        Assert.Equal(
            [new KeyValuePair<string, long>("frame-size", 1), new KeyValuePair<string, long>("accept-mismatch", 1)],
            result.Rejected
        );
    }

    [Fact]
    public void EndWithoutAcceptStopsHellos()
    {
        using var pair = new ScriptedPair(Three);
        uint id = pair.Host.WaitFor(MessageType.Hello, Generous).Session;
        pair.Host.End(id, 0, 0);
        pair.Host.WaitFor(MessageType.Bye, Generous);
        int hellos = pair.Host.Count(MessageType.Hello);
        ClientResult result = pair.Finish(Generous);

        Assert.True(result.Ended);
        Assert.Equal(0, result.ExitCode);
        // One Hello may already be on its way when the End arrives; the 500 ms Bye window would hold two more.
        Assert.InRange(pair.Host.Count(MessageType.Hello) - hellos, 0, 1);
    }

    [Fact]
    public void KeepalivesAndBye()
    {
        using var pair = new ScriptedPair(Three);
        uint id = pair.Host.WaitFor(MessageType.Hello, Generous).Session;
        pair.Host.Frame(id, 0, Three);
        Thread.Sleep(1800);
        pair.Host.End(id, 1, 0);
        pair.Host.WaitFor(MessageType.Bye, Generous);
        Thread.Sleep(200);
        pair.Host.End(id, 1, 0);
        pair.Host.WaitFor(MessageType.Bye, Generous, nth: 2);
        ClientResult result = pair.Finish(Generous);

        Assert.True(result.Ended);
        Assert.False(result.Accepted);
        List<long> keepalives = pair.Host.Times(MessageType.Keepalive);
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
        uint id = pair.Host.WaitFor(MessageType.Hello, Generous).Session;
        ClientResult result;
        switch (rule)
        {
            case StallRule.HostSilentAfterTenFrames:
            {
                pair.Host.Accept(id, parameters);
                for (uint f = 0; f < 10; f++)
                {
                    pair.Host.Frame(id, f, parameters);
                }

                long last = Stopwatch.GetTimestamp();
                result = pair.Finish(Generous);
                Received bye = pair.Host.WaitFor(MessageType.Bye, Generous);
                Assert.InRange(ScriptedHost.Seconds(last, bye.At), 3.0, 4.0);
                Assert.True(result.Accepted);
                Assert.Equal(10, result.Complete);
                break;
            }

            case StallRule.TimeoutOnLongerStream:
            {
                pair.Host.Accept(id, parameters);
                var feeding = Stopwatch.StartNew();
                for (uint f = 0; !pair.Done && feeding.Elapsed < Generous; f++)
                {
                    pair.Host.Frame(id, f, parameters);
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
        Assert.Equal(rule == StallRule.InterruptBeforeAccept ? 0 : 1, pair.Host.Count(MessageType.Bye));
    }

    [Fact]
    public void JsonLine()
    {
        using (var silent = new ScriptedPair(Three))
        {
            silent.Host.WaitFor(MessageType.Hello, Generous);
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
        uint id = pair.Host.WaitFor(MessageType.Hello, Generous).Session;
        var buffer = new byte[SkeletonLimits.MaxDatagram];
        pair.Host.Accept(id, Three);
        pair.Host.Raw(buffer.AsSpan(0, Fragmenter.Write(buffer, id, 0, new byte[Three.FrameBytes - 4], 0)));
        pair.Host.Frame(id, 0, Three);
        pair.Host.Frame(id, 1, Three, corruptByte: 100);
        pair.Host.Frame(id, 2, Three);
        pair.Host.End(id, 3, 2);
        ClientResult result = pair.Finish(Generous);

        Assert.Equal(1, result.Corrupt);
        Assert.True(result.Ended);
        Assert.Equal(1, result.ExitCode);
        using JsonDocument json = JsonDocument.Parse(result.ToJson());
        Assert.Equal("{\"frame-size\":1}", json.RootElement.GetProperty("rejected").GetRawText());
        Assert.Equal(2, json.RootElement.GetProperty("ringDrops").GetInt64());
        Assert.Equal(JsonValueKind.True, json.RootElement.GetProperty("accepted").ValueKind);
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

internal sealed record Received(MessageType Type, uint Session, long At, uint Sequence, ulong T1);

// A client running ClientSession on its own thread against a host scripted from SkeletonWriter.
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
        Host = new ScriptedHost(_network.Open(HostAddress), ClientAddress);
        Rogue = _network.Open(RogueEndpoint);
        _clientSocket = _network.Open(ClientEndpoint);
        Session = new ClientSession(
            _clientSocket,
            HostAddress,
            parameters,
            new VerifyingSink(parameters),
            media.Decoder,
            media.Presenter,
            media.Options,
            SystemClock.Instance,
            timeout ?? TimeSpan.FromSeconds(30)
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

internal sealed class ScriptedHost : IDisposable
{
    private readonly IDatagramSocket _socket;
    private readonly SocketAddress _client;
    private readonly Lock _gate = new();
    private readonly List<Received> _received = [];
    private readonly Thread _receiver;
    private const long Silent = long.MinValue;

    private readonly byte[] _buffer = new byte[SkeletonLimits.MaxDatagram];
    private readonly byte[] _replyBuffer = new byte[SkeletonLimits.MaxDatagram];
    private volatile bool _disposed;
    private long _probeOffsetNs = Silent;
    private int _datagrams;

    public ScriptedHost(IDatagramSocket socket, SocketAddress client)
    {
        _socket = socket;
        _client = client;
        _receiver = new Thread(Receive) { IsBackground = true };
        _receiver.Start();
    }

    // Every datagram that reached the socket, parsed or not.
    public int Datagrams => Volatile.Read(ref _datagrams);

    public static double Seconds(long from, long to) => (double)(to - from) / Stopwatch.Frequency;

    public void Raw(ReadOnlySpan<byte> datagram) => _socket.Send(datagram, _client);

    public void Accept(uint id, StreamParameters parameters) =>
        Raw(_buffer.AsSpan(0, SkeletonWriter.WriteAccept(_buffer, id, parameters)));

    public void Busy(uint id, BusyReason reason) => Raw(_buffer.AsSpan(0, SkeletonWriter.WriteBusy(_buffer, id, reason)));

    public void End(uint id, uint framesSent, uint ringDrops) =>
        Raw(_buffer.AsSpan(0, SkeletonWriter.WriteEnd(_buffer, id, framesSent, ringDrops, 0, EndReason.Done)));

    public void Timing(uint id, uint frame, long captureNs, long encodedNs, long sentNs) =>
        Raw(_buffer.AsSpan(0, SkeletonWriter.WriteTiming(_buffer, id, frame, (ulong)captureNs, (ulong)encodedNs, (ulong)sentNs)));

    public void ProbeReply(uint id, uint sequence, ulong t1, ulong t2, ulong t3) =>
        Raw(_buffer.AsSpan(0, SkeletonWriter.WriteProbeReply(_buffer, id, sequence, t1, t2, t3)));

    // With an offset, the receive thread answers each Probe at once with t2 = t3 = t1 + the offset; null stops it.
    public void AnswerProbes(long? offsetNs) => Volatile.Write(ref _probeOffsetNs, offsetNs ?? Silent);

    public void Frame(uint id, uint number, StreamParameters parameters, int? corruptByte = null)
    {
        var frame = new byte[parameters.FrameBytes];
        SyntheticPattern.Fill(number, parameters.Width, parameters.Height, frame);
        if (corruptByte is int at)
        {
            frame[at] ^= 0xFF;
        }

        for (int i = 0; i < Fragmenter.Count(frame.Length); i++)
        {
            Raw(_buffer.AsSpan(0, Fragmenter.Write(_buffer, id, number, frame, i)));
        }
    }

    public int Count(MessageType type)
    {
        lock (_gate)
        {
            return _received.Count(r => r.Type == type);
        }
    }

    public List<Received> All(MessageType type)
    {
        lock (_gate)
        {
            return [.. _received.Where(r => r.Type == type)];
        }
    }

    public List<long> Times(MessageType type)
    {
        lock (_gate)
        {
            return [.. _received.Where(r => r.Type == type).Select(r => r.At)];
        }
    }

    public Received WaitFor(MessageType type, TimeSpan timeout, int nth = 1)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            lock (_gate)
            {
                Received[] found = [.. _received.Where(r => r.Type == type)];
                if (found.Length >= nth)
                {
                    return found[nth - 1];
                }
            }

            if (watch.Elapsed > timeout)
            {
                Assert.Fail($"the host did not receive {type} #{nth}");
            }

            Thread.Sleep(5);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _receiver.Join();
        _socket.Dispose();
    }

    private void Receive()
    {
        var buffer = new byte[SkeletonLimits.MaxDatagram * 2];
        var from = new SocketAddress(_client.Family);
        while (!_disposed)
        {
            if (!_socket.TryReceive(buffer, from, TimeSpan.FromMilliseconds(20), out int length))
            {
                continue;
            }

            long at = Stopwatch.GetTimestamp();
            Interlocked.Increment(ref _datagrams);
            if (SkeletonParser.Parse(buffer.AsSpan(0, length), out SkeletonMessage message) != Rejection.None)
            {
                continue;
            }

            // Answered before it is recorded, so a test that saw the Probe knows its reply is already sent.
            long offset = Volatile.Read(ref _probeOffsetNs);
            if (message.Type == MessageType.Probe && offset != Silent)
            {
                ulong t = message.T1 + (ulong)offset;
                int n = SkeletonWriter.WriteProbeReply(_replyBuffer, message.Session, message.ProbeSequence, message.T1, t, t);
                _socket.Send(_replyBuffer.AsSpan(0, n), _client);
            }

            lock (_gate)
            {
                _received.Add(new Received(message.Type, message.Session, at, message.ProbeSequence, message.T1));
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
