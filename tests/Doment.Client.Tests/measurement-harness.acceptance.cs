using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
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

/// <summary>
/// Acceptance tests of the measurement harness spec for the client, and the host and client together (A2, A8, A9,
/// A10, A11, A13, A23, A24). The report is read back as JSON from <see cref="HarnessReport.Write"/>, and every
/// expected field name comes from section 9 of the spec.
/// </summary>
[Collection(ClientGroup.Name)]
public sealed class MeasurementHarnessAcceptance
{
    private static readonly IPEndPoint HostAddress = new(IPAddress.Parse("10.0.0.1"), 9300);
    private static readonly IPEndPoint ClientAddress = new(IPAddress.Parse("10.0.0.2"), 40001);
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);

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

    private sealed class RecordingCapture(IFrameCapture inner, List<long> sequences) : IFrameCapture
    {
        public CaptureCapabilities Capabilities => inner.Capabilities;

        public CaptureStatus Start(CaptureFormat format) => inner.Start(format);

        public CaptureStatus WaitFrame(TimeSpan timeout, CancellationToken stop, out CapturedFrame frame)
        {
            CaptureStatus status = inner.WaitFrame(timeout, stop, out frame);
            if (status == CaptureStatus.Ok)
            {
                lock (sequences)
                {
                    sequences.Add(frame.Sequence);
                }
            }

            return status;
        }

        public void Release(in CapturedFrame frame) => inner.Release(in frame);

        public void Stop() => inner.Stop();

        public void Dispose() => inner.Dispose();
    }

    private static Func<IMediaLink> Links(
        ScreenFaults? screenFaults = null,
        CodecFaults? encoderFaults = null,
        List<long>? sequences = null,
        TimeSpan encode = default
    ) =>
        () =>
        {
            var screen = new SimulatedScreen(SystemClock.Instance, screenFaults);
            int created = 0;
            return new InProcessWorkerLink(
                () =>
                    sequences is null
                        ? new SimulatedCapture(screen)
                        : new RecordingCapture(new SimulatedCapture(screen), sequences),
                () => new SimulatedEncoder(screen.Clock, encode, encoderFaults, Interlocked.Increment(ref created) > 1),
                screen.Clock
            );
        };

    private sealed class Media(
        StreamParameters parameters,
        CodecFaults? decoderFaults = null,
        CodecFaults? presenterFaults = null,
        int decodeMs = 0,
        int refreshHz = 0
    )
    {
        private int _decoders;
        private int _presenters;

        public SimulatedVideoFamily Family { get; } = new();

        public PresentOptions Options { get; } = new(refreshHz > 0 ? refreshHz : parameters.FramesPerSecond, 33);

        public int DecodersCreated => Volatile.Read(ref _decoders);

        public int PresentersCreated => Volatile.Read(ref _presenters);

        public SimulatedDecoder Decoder() =>
            new SimulatedDecoder(
                SystemClock.Instance,
                TimeSpan.FromMilliseconds(decodeMs),
                Family,
                decoderFaults,
                Interlocked.Increment(ref _decoders) > 1
            );

        public SimulatedPresenter Presenter() =>
            new SimulatedPresenter(
                SystemClock.Instance,
                Family,
                (uint)(parameters.FramesPerSecond / 2),
                presenterFaults,
                Interlocked.Increment(ref _presenters) > 1
            );
    }

    private sealed class RefusingSink(uint refuse) : IFrameSink
    {
        private readonly VerifyingSink _inner = new(SinkChecks.Integrity);

        public void Start(int framesPerSecond) { }

        public FrameVerdict Frame(uint frameNumber, ReadOnlySpan<byte> bytes) =>
            frameNumber == refuse ? FrameVerdict.Corrupt : _inner.Frame(frameNumber, bytes);
    }

    private sealed class AcceptingSink : IFrameSink
    {
        public void Start(int framesPerSecond) { }

        public FrameVerdict Frame(uint frameNumber, ReadOnlySpan<byte> bytes) => FrameVerdict.Ok;
    }

    private sealed class Pair : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Thread? _thread;
        private SecureRelay? _relay;

        public Pair(Func<IMediaLink>? links)
        {
            if (links is not null)
            {
                var endpoint = new HostEndpoint(Network.Open(HostAddress), links, SystemClock.Instance, Log, Keys.HostSecurity());
                _thread = new Thread(() => endpoint.Run(_stop.Token)) { IsBackground = true };
                _thread.Start();
            }
        }

        public SimulatedDatagramNetwork Network { get; } = new();

        public Log Log { get; } = new();

        public PairedKeys Keys { get; } = new();

        // A drop rule that reads plaintext or counts it: the client then reaches the host through a relay that opens
        // both directions.
        public void Drop(IPEndPoint from, IPEndPoint to, DropRule rule)
        {
            Assert.Equal(from.Equals(HostAddress) ? ClientAddress : HostAddress, to);
            _relay ??= new SecureRelay(Network, ClientAddress, HostAddress, Keys);
            _relay.Drop(from.Equals(HostAddress), rule);
        }

        public ClientResult RunClient(StreamParameters parameters, Media media, IFrameSink? sink = null, TimeSpan? timeout = null)
        {
            using IDatagramSocket socket = Network.Open(_relay is null ? ClientAddress : SecureRelay.ClientAddress);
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
            if (_thread is not null)
            {
                Assert.True(_thread.Join(TimeSpan.FromSeconds(10)), "the host did not return after its stop token was cancelled");
            }

            _stop.Dispose();
        }
    }

    private static JsonElement ReportOf(ClientResult result, bool frames = false)
    {
        using var stream = new MemoryStream();
        HarnessReport.Write(stream, result.Report, frames);
        using var document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();
    }

    private static long Long(JsonElement element, string name) => element.GetProperty(name).GetInt64();

    private static void AssertSums(JsonElement report)
    {
        JsonElement delivery = report.GetProperty("delivery");
        long shown = Long(delivery, "shown");
        Assert.Equal(shown, Long(delivery, "onTime") + Long(delivery, "late") + Long(delivery, "untimed"));
        if (delivery.GetProperty("captured").ValueKind == JsonValueKind.Number)
        {
            long dropped = Long(delivery, "dropped");
            Assert.Equal(Long(delivery, "captured") - shown, dropped);
            Assert.Equal(
                Long(delivery, "ringDrops")
                    + Long(delivery, "encodeFailed")
                    + Long(delivery, "lostInNetwork")
                    + Long(delivery, "decodeFailed")
                    + Long(delivery, "replaced")
                    + Long(report, "congestionSkips")
                    + Long(report, "referenceLost"),
                dropped
            );
        }
    }

    // ---------------------------------------------------------------------------------------------------------
    // A2

    private static readonly string[] TopFields =
    [
        "schema",
        "session",
        "peer",
        "width",
        "height",
        "fps",
        "refreshHz",
        "deadlineMs",
        "requested",
        "accepted",
        "ended",
        "exitCode",
        "busy",
        "rejected",
        "timingsReceived",
        "workerEnd",
        "clock",
        "stages",
        "delivery",
        "transport",
        "keyFrames",
        "recoveryFrames",
        "fecRecoveredFrames",
        "referenceLost",
        "congestionSkips",
        "sink",
        "firstRefusal",
    ];

    private static readonly string[] ClockFields =
    [
        "offsetNs",
        "boundNs",
        "maxBoundNs",
        "probesSent",
        "probesAnswered",
        "minRoundTripNs",
    ];
    private static readonly string[] StageNames =
    [
        "encode",
        "send",
        "receive",
        "decode",
        "present",
        "endToEnd",
        "encodedToReceived",
    ];
    private static readonly string[] StageFields = ["count", "p50Ns", "p99Ns", "minNs", "maxNs"];

    private static readonly string[] DeliveryFields =
    [
        "captured",
        "skipped",
        "shown",
        "onTime",
        "late",
        "untimed",
        "dropped",
        "ringDrops",
        "encodeFailed",
        "lostInNetwork",
        "decodeFailed",
        "replaced",
        "refreshes",
        "duplicated",
    ];

    private static void AssertNames(JsonElement element, IEnumerable<string> expected)
    {
        Assert.Equal(JsonValueKind.Object, element.ValueKind);
        Assert.Equal(
            expected.Order(StringComparer.Ordinal),
            element.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)
        );
    }

    private static void AssertNumberOrNull(JsonElement element, string name)
    {
        JsonValueKind kind = element.GetProperty(name).ValueKind;
        Assert.True(kind is JsonValueKind.Number or JsonValueKind.Null, $"{name} is {kind}");
    }

    private static void AssertSchema(JsonElement report, bool frames)
    {
        AssertNames(report, frames ? [.. TopFields, "frames"] : TopFields);
        Assert.Equal(JsonValueKind.String, report.GetProperty("schema").ValueKind);
        Assert.Equal("doment-harness-report/1", report.GetProperty("schema").GetString());
        Assert.Equal(JsonValueKind.String, report.GetProperty("peer").ValueKind);
        foreach (
            string number in new[]
            {
                "width",
                "height",
                "fps",
                "refreshHz",
                "deadlineMs",
                "requested",
                "exitCode",
                "timingsReceived",
            }
        )
        {
            Assert.Equal(JsonValueKind.Number, report.GetProperty(number).ValueKind);
        }

        Assert.True(report.GetProperty("session").ValueKind is JsonValueKind.String or JsonValueKind.Number);
        Assert.True(report.GetProperty("accepted").ValueKind is JsonValueKind.True or JsonValueKind.False);
        Assert.True(report.GetProperty("ended").ValueKind is JsonValueKind.True or JsonValueKind.False);
        Assert.True(report.GetProperty("busy").ValueKind is JsonValueKind.Null or JsonValueKind.String or JsonValueKind.Number);
        Assert.True(report.GetProperty("workerEnd").ValueKind is JsonValueKind.Null or JsonValueKind.String);
        Assert.Equal(JsonValueKind.Object, report.GetProperty("rejected").ValueKind);
        Assert.All(report.GetProperty("rejected").EnumerateObject(), p => Assert.Equal(JsonValueKind.Number, p.Value.ValueKind));

        JsonElement clock = report.GetProperty("clock");
        AssertNames(clock, ClockFields);
        foreach (string name in new[] { "offsetNs", "boundNs", "maxBoundNs", "minRoundTripNs" })
        {
            AssertNumberOrNull(clock, name);
        }

        Assert.Equal(JsonValueKind.Number, clock.GetProperty("probesSent").ValueKind);
        Assert.Equal(JsonValueKind.Number, clock.GetProperty("probesAnswered").ValueKind);

        JsonElement stages = report.GetProperty("stages");
        AssertNames(stages, StageNames);
        foreach (string stageName in StageNames)
        {
            JsonElement stage = stages.GetProperty(stageName);
            AssertNames(stage, StageFields);
            long count = Long(stage, "count");
            if (count == 0)
            {
                foreach (string name in new[] { "p50Ns", "p99Ns", "minNs", "maxNs" })
                {
                    Assert.Equal(JsonValueKind.Null, stage.GetProperty(name).ValueKind);
                }
            }
            else
            {
                long min = Long(stage, "minNs"),
                    p50 = Long(stage, "p50Ns"),
                    p99 = Long(stage, "p99Ns"),
                    max = Long(stage, "maxNs");
                Assert.True(min <= p50 && p50 <= p99 && p99 <= max, $"{stageName}: {min} {p50} {p99} {max}");
            }
        }

        JsonElement delivery = report.GetProperty("delivery");
        AssertNames(delivery, DeliveryFields);
        foreach (string name in DeliveryFields)
        {
            AssertNumberOrNull(delivery, name);
        }

        foreach (
            string name in new[] { "shown", "onTime", "late", "untimed", "decodeFailed", "replaced", "refreshes", "duplicated" }
        )
        {
            Assert.Equal(JsonValueKind.Number, delivery.GetProperty(name).ValueKind);
        }
    }

    [Fact]
    public void a2_the_report_holds_exactly_the_fields_of_section_9_with_their_types_and_frames_only_with_the_flag()
    {
        var parameters = new StreamParameters(90, 60, 64, 64);
        using var pair = new Pair(Links());
        var media = new Media(parameters);

        ClientResult result = pair.RunClient(parameters, media);

        Assert.Equal(0, result.ExitCode);
        JsonElement without = ReportOf(result, frames: false);
        AssertSchema(without, frames: false);
        JsonElement with = ReportOf(result, frames: true);
        AssertSchema(with, frames: true);
        Assert.Equal(JsonValueKind.Array, with.GetProperty("frames").ValueKind);
        Assert.Equal(0, Long(without, "exitCode"));
        Assert.True(without.GetProperty("accepted").GetBoolean());
        Assert.True(without.GetProperty("ended").GetBoolean());
        Assert.Equal(90, Long(without, "requested"));
        Assert.Equal(64, Long(without, "width"));
        Assert.Equal(64, Long(without, "height"));
        Assert.Equal(60, Long(without, "fps"));
        Assert.Equal(60, Long(without, "refreshHz"));
        Assert.Equal(33, Long(without, "deadlineMs"));
        Assert.Equal("done", without.GetProperty("workerEnd").GetString());
        Assert.Equal(JsonValueKind.Null, without.GetProperty("busy").ValueKind);
        Assert.True(Long(without.GetProperty("stages").GetProperty("endToEnd"), "count") > 0);
        AssertSums(without);
    }

    public static TheoryData<int> ExitCodes => [0, 1, 3, 4, 5, 6];

    private static (ClientResult Result, Media Media) RunExit(int exit)
    {
        var parameters = new StreamParameters(120, 60, 64, 64);
        switch (exit)
        {
            case 0:
            {
                using var pair = new Pair(Links());
                var media = new Media(parameters);
                return (pair.RunClient(parameters, media), media);
            }

            case 1:
            {
                using var pair = new Pair(Links());
                var media = new Media(parameters);
                return (pair.RunClient(parameters, media, new RefusingSink(5)), media);
            }

            case 3:
            {
                using var pair = new Pair(Links());
                pair.Drop(HostAddress, ClientAddress, (_, ordinal) => ordinal >= 60);
                var media = new Media(parameters);
                return (pair.RunClient(parameters, media, timeout: TimeSpan.FromSeconds(2)), media);
            }

            case 4:
            {
                using var pair = new Pair(null);
                var media = new Media(parameters);
                return (pair.RunClient(parameters, media), media);
            }

            case 5:
            {
                using var pair = new Pair(Links(new ScreenFaults(StartUnavailable: true)));
                var media = new Media(parameters);
                return (pair.RunClient(parameters, media), media);
            }

            case 6:
            {
                using var pair = new Pair(Links());
                var media = new Media(parameters, decoderFaults: new CodecFaults { LoseDeviceAlways = true });
                return (pair.RunClient(parameters, media), media);
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(exit), exit, null);
        }
    }

    [Theory]
    [MemberData(nameof(ExitCodes))]
    public void a2_the_report_of_each_exit_has_the_schema_and_an_exit_code_equal_to_the_exit(int exit)
    {
        (ClientResult result, _) = RunExit(exit);

        Assert.Equal(exit, result.ExitCode);
        JsonElement report = ReportOf(result);
        AssertSchema(report, frames: false);
        Assert.Equal(exit, Long(report, "exitCode"));
        AssertSums(report);
        JsonElement delivery = report.GetProperty("delivery");
        JsonElement stages = report.GetProperty("stages");
        switch (exit)
        {
            case 3:
                Assert.False(report.GetProperty("ended").GetBoolean());
                foreach (string name in new[] { "captured", "skipped", "dropped", "ringDrops", "encodeFailed", "lostInNetwork" })
                {
                    Assert.Equal(JsonValueKind.Null, delivery.GetProperty(name).ValueKind);
                }

                Assert.Equal(JsonValueKind.Null, report.GetProperty("workerEnd").ValueKind);
                Assert.True(report.GetProperty("accepted").GetBoolean());
                break;
            case 4:
            case 5:
                Assert.False(report.GetProperty("ended").GetBoolean());
                foreach (string stage in StageNames)
                {
                    Assert.Equal(0, Long(stages.GetProperty(stage), "count"));
                    Assert.Equal(JsonValueKind.Null, stages.GetProperty(stage).GetProperty("p50Ns").ValueKind);
                }

                Assert.Equal(0, Long(delivery, "shown"));
                break;
            case 6:
                Assert.True(report.GetProperty("ended").GetBoolean());
                break;
        }

        if (exit == 5)
        {
            Assert.False(report.GetProperty("accepted").GetBoolean());
            Assert.NotEqual(JsonValueKind.Null, report.GetProperty("busy").ValueKind);
        }
    }

    // ---------------------------------------------------------------------------------------------------------
    // A24

    [Fact]
    public void a24_the_frames_array_has_one_record_per_frame_with_any_instant_and_its_classes_add_up_to_delivery()
    {
        var parameters = new StreamParameters(150, 60, 64, 64);
        using var pair = new Pair(Links());
        // Frame 12 loses every Media packet but keeps its Timing; frames 20 to 25 lose their Timing; frame 7 fails to
        // decode.
        pair.Drop(
            HostAddress,
            ClientAddress,
            (d, _) =>
                MediaParser.Parse(d, out MediaMessage message) == MediaRejection.None
                && (
                    (message.Type == MediaType.Media && message.Frame == 12)
                    || (message.Type == MediaType.Timing && message.Frame is >= 20 and <= 25)
                )
        );
        var media = new Media(parameters, decoderFaults: new CodecFaults { InvalidDataFrom = 7, InvalidDataTo = 7 });

        ClientResult result = pair.RunClient(parameters, media);

        Assert.Equal(0, result.ExitCode);
        JsonElement report = ReportOf(result, frames: true);
        JsonElement delivery = report.GetProperty("delivery");
        List<JsonElement> records = [.. report.GetProperty("frames").EnumerateArray()];
        Assert.NotEmpty(records);

        long previous = -1;
        foreach (JsonElement record in records)
        {
            AssertNames(
                record,
                ["frame", "captureNs", "encodedNs", "sentNs", "receivedNs", "decodedNs", "presentedNs", "offsetNs", "class"]
            );
            long frame = Long(record, "frame");
            Assert.True(frame > previous, $"frame {frame} after {previous}");
            previous = frame;
            Assert.True(
                new[]
                {
                    "onTime",
                    "late",
                    "untimed",
                    "decodeFailed",
                    "replaced",
                    "lostInNetwork",
                    "ringDrops",
                    "encodeFailed",
                }.Contains(record.GetProperty("class").GetString())
            );
        }

        long Count(string cls) => records.Count(r => r.GetProperty("class").GetString() == cls);

        Assert.Equal(Long(delivery, "onTime"), Count("onTime"));
        Assert.Equal(Long(delivery, "late"), Count("late"));
        Assert.Equal(Long(delivery, "untimed"), Count("untimed"));
        Assert.Equal(Long(delivery, "decodeFailed"), Count("decodeFailed"));
        Assert.Equal(Long(delivery, "replaced"), Count("replaced"));
        Assert.True(Count("lostInNetwork") <= Long(delivery, "lostInNetwork") + Long(report, "referenceLost"));
        Assert.Equal(0, Count("ringDrops"));
        Assert.Equal(0, Count("encodeFailed"));

        Assert.Equal("decodeFailed", records.Single(r => Long(r, "frame") == 7).GetProperty("class").GetString());
        Assert.Equal("lostInNetwork", records.Single(r => Long(r, "frame") == 12).GetProperty("class").GetString());
        Assert.Equal(1, Long(delivery, "decodeFailed"));
        Assert.True(Long(delivery, "untimed") >= 1, "frames 20 to 25 lost their Timing and some of them are shown");
        Assert.All(
            records.Where(r => r.GetProperty("class").GetString() == "untimed"),
            r => Assert.Equal(JsonValueKind.Null, r.GetProperty("captureNs").ValueKind)
        );

        long[] endToEnd =
        [
            .. records
                .Where(r => r.GetProperty("class").GetString() is "onTime" or "late")
                .Select(r => Long(r, "presentedNs") - Long(r, "captureNs"))
                .Order(),
        ];
        JsonElement stage = report.GetProperty("stages").GetProperty("endToEnd");
        Assert.NotEmpty(endToEnd);
        Assert.Equal(endToEnd.Length, Long(stage, "count"));
        Assert.Equal(endToEnd[0], Long(stage, "minNs"));
        Assert.Equal(endToEnd[^1], Long(stage, "maxNs"));
        Assert.Equal(endToEnd[(int)Math.Ceiling(0.5 * endToEnd.Length) - 1], Long(stage, "p50Ns"));
        Assert.Equal(endToEnd[(int)Math.Ceiling(0.99 * endToEnd.Length) - 1], Long(stage, "p99Ns"));
        AssertSums(report);
    }

    // ---------------------------------------------------------------------------------------------------------
    // A23

    private static void AssertDecodeOrPresentSums(ClientResult result)
    {
        JsonElement report = ReportOf(result);
        Assert.True(report.GetProperty("ended").GetBoolean(), "the session did not run to its End");
        AssertSums(report);
    }

    [Fact]
    public void a23_invalid_data_for_frame_7_leaves_it_unshown_in_decode_failed_and_the_client_exits_0()
    {
        var parameters = new StreamParameters(120, 60, 64, 64);
        using var pair = new Pair(Links());
        var media = new Media(parameters, decoderFaults: new CodecFaults { InvalidDataFrom = 7, InvalidDataTo = 7 });

        ClientResult result = pair.RunClient(parameters, media);

        Assert.Equal(0, result.ExitCode);
        AssertDecodeOrPresentSums(result);
        FrameRecord seven = result.Report.Timeline.Frames.Single(r => r.Frame == 7);
        Assert.Equal("decodeFailed", seven.Class);
        Assert.Null(seven.PresentedNs);
        Assert.Equal(1, result.Report.Timeline.DecodeFailed);
    }

    [Fact]
    public void a23_a_decoder_lost_once_is_recreated_that_frame_counts_in_decode_failed_and_the_client_exits_0()
    {
        var parameters = new StreamParameters(120, 60, 64, 64);
        using var pair = new Pair(Links());
        var media = new Media(parameters, decoderFaults: new CodecFaults { LoseDeviceOnceAt = 7 });

        ClientResult result = pair.RunClient(parameters, media);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, media.DecodersCreated);
        AssertDecodeOrPresentSums(result);
        Assert.Equal(1, result.Report.Timeline.DecodeFailed);
        Assert.Equal("decodeFailed", result.Report.Timeline.Frames.Single(r => r.Frame == 7).Class);
        Assert.True(result.Report.Timeline.Shown > 50);
    }

    [Fact]
    public void a23_a_decoder_lost_on_every_call_stops_decoding_after_three_the_session_ends_and_the_client_exits_6()
    {
        var parameters = new StreamParameters(120, 60, 64, 64);
        using var pair = new Pair(Links());
        var media = new Media(parameters, decoderFaults: new CodecFaults { LoseDeviceAlways = true });

        ClientResult result = pair.RunClient(parameters, media);

        Assert.Equal(6, result.ExitCode);
        AssertDecodeOrPresentSums(result);
        Assert.Equal(0, result.Report.Timeline.Shown);
        // The decoder refuses three frames and no frame after them; a frame whose reference was never decoded is not
        // given to it (media transport spec, section 4).
        long undecoded = result.Report.Timeline.DecodeFailed + result.ReferenceLost;
        Assert.True(result.Report.Timeline.DecodeFailed >= 3, $"decodeFailed {result.Report.Timeline.DecodeFailed}");
        Assert.True(
            undecoded >= 100,
            $"decodeFailed {result.Report.Timeline.DecodeFailed}, referenceLost {result.ReferenceLost}"
        );
        Assert.Equal(
            result.Report.Timeline.Captured
                - result.Report.CongestionSkips
                - result.Report.Timeline.LostInNetwork
                - result.ReferenceLost,
            result.Report.Timeline.DecodeFailed
        );
    }

    [Fact]
    public void a23_a_presenter_lost_once_is_recreated_and_the_client_exits_0_with_the_sums_intact()
    {
        var parameters = new StreamParameters(150, 60, 64, 64);
        using var pair = new Pair(Links());
        var media = new Media(parameters, presenterFaults: new CodecFaults { LoseDeviceOnceAt = 50 });

        ClientResult result = pair.RunClient(parameters, media);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, media.PresentersCreated);
        AssertDecodeOrPresentSums(result);
        Assert.True(result.Report.Timeline.Shown > 50);
    }

    [Fact]
    public void a23_a_presenter_lost_on_every_refresh_stops_presenting_after_three_the_sums_hold_and_the_client_exits_6()
    {
        var parameters = new StreamParameters(150, 60, 64, 64);
        using var pair = new Pair(Links());
        var media = new Media(parameters, presenterFaults: new CodecFaults { LoseDeviceAlways = true });

        ClientResult result = pair.RunClient(parameters, media);

        Assert.Equal(6, result.ExitCode);
        AssertDecodeOrPresentSums(result);
        Assert.Equal(0, result.Report.Timeline.Shown);
        Assert.True(result.Report.Timeline.Replaced >= 100, $"replaced {result.Report.Timeline.Replaced}");
    }

    [Fact]
    public void a23_a_recreated_decoder_whose_start_is_not_ok_makes_the_client_exit_6_with_the_sums_intact()
    {
        var parameters = new StreamParameters(120, 60, 64, 64);
        using var pair = new Pair(Links());
        var media = new Media(
            parameters,
            decoderFaults: new CodecFaults { LoseDeviceOnceAt = 7, RestartStatus = CodecStatus.Unavailable }
        );

        ClientResult result = pair.RunClient(parameters, media);

        Assert.Equal(6, result.ExitCode);
        AssertDecodeOrPresentSums(result);
        Assert.Equal(2, media.DecodersCreated);
    }

    [Fact]
    public void a23_a_recreated_presenter_whose_start_is_not_ok_makes_the_client_exit_6_with_the_sums_intact()
    {
        var parameters = new StreamParameters(150, 60, 64, 64);
        using var pair = new Pair(Links());
        var media = new Media(
            parameters,
            presenterFaults: new CodecFaults { LoseDeviceOnceAt = 50, RestartStatus = CodecStatus.Unavailable }
        );

        ClientResult result = pair.RunClient(parameters, media);

        Assert.Equal(6, result.ExitCode);
        AssertDecodeOrPresentSums(result);
        Assert.Equal(2, media.PresentersCreated);
    }

    [Theory]
    [InlineData("decoder")]
    [InlineData("presenter")]
    public void a23_a_decoder_or_presenter_whose_start_returns_unavailable_exits_6_naming_it_with_no_datagram_sent(string seam)
    {
        var parameters = new StreamParameters(120, 60, 64, 64);
        using var pair = new Pair(Links());
        int datagrams = 0;
        pair.Network.Drop(ClientAddress, HostAddress, (_, _) => Interlocked.Increment(ref datagrams) > 0 && false);
        var faults = new CodecFaults { StartStatus = CodecStatus.Unavailable };
        var media =
            seam == "decoder" ? new Media(parameters, decoderFaults: faults) : new Media(parameters, presenterFaults: faults);

        ClientResult result = pair.RunClient(parameters, media);

        Assert.Equal(6, result.ExitCode);
        Assert.Equal(0, Volatile.Read(ref datagrams));
        Assert.False(result.Accepted);
        Assert.NotNull(result.Failure);
        Assert.Contains(seam, result.Failure, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Unavailable", result.Failure, StringComparison.OrdinalIgnoreCase);
        JsonElement report = ReportOf(result);
        AssertSchema(report, frames: false);
        Assert.Equal(6, Long(report, "exitCode"));
        foreach (string stage in StageNames)
        {
            Assert.Equal(0, Long(report.GetProperty("stages").GetProperty(stage), "count"));
        }
    }

    // ---------------------------------------------------------------------------------------------------------
    // A8, host and client together

    [Theory]
    [InlineData(CodecStatus.Unsupported, BusyReason.OutOfRange)]
    [InlineData(CodecStatus.InvalidData, BusyReason.OutOfRange)]
    [InlineData(CodecStatus.Unavailable, BusyReason.CaptureUnavailable)]
    [InlineData(CodecStatus.DeviceLost, BusyReason.CaptureUnavailable)]
    public void a8_an_encoder_whose_start_is_not_ok_gives_busy_2_for_unsupported_and_busy_3_for_unavailable(
        CodecStatus start,
        BusyReason expected
    )
    {
        var parameters = new StreamParameters(60, 60, 64, 64);
        using var pair = new Pair(Links(encoderFaults: new CodecFaults { StartStatus = start }));
        var media = new Media(parameters);

        ClientResult result = pair.RunClient(parameters, media);

        Assert.Equal(5, result.ExitCode);
        Assert.Equal(expected, result.Busy);
        Assert.Equal((byte)(expected == BusyReason.OutOfRange ? 2 : 3), (byte)expected);
    }

    [Fact]
    public void a8_an_encoder_that_loses_the_device_once_at_frame_10_ends_done_with_a_clean_stream_and_the_close_line_shows_recreated_1()
    {
        var parameters = new StreamParameters(60, 60, 64, 64);
        using var pair = new Pair(Links(encoderFaults: new CodecFaults { LoseDeviceOnceAt = 10 }));
        var media = new Media(parameters);

        ClientResult result = pair.RunClient(parameters, media);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(0, result.Corrupt);
        string close = pair.Log.WaitForClose(Generous);
        Assert.Contains(" recreated 1 ", close, StringComparison.Ordinal);
        Assert.Contains(" worker done", close, StringComparison.Ordinal);
        Assert.Equal("done", ReportOf(result).GetProperty("workerEnd").GetString());
    }

    [Theory]
    [InlineData("always")]
    [InlineData("restart-fails")]
    public void a8_an_encoder_lost_for_good_ends_the_stream_device_lost(string how)
    {
        var parameters = new StreamParameters(120, 60, 64, 64);
        CodecFaults faults =
            how == "always"
                ? new CodecFaults { LoseDeviceAlways = true }
                : new CodecFaults { LoseDeviceOnceAt = 10, RestartStatus = CodecStatus.Unavailable };
        using var pair = new Pair(Links(encoderFaults: faults));
        var media = new Media(parameters);

        ClientResult result = pair.RunClient(parameters, media);

        Assert.True(result.Ended);
        string close = pair.Log.WaitForClose(Generous);
        Assert.Contains(" worker device-lost", close, StringComparison.Ordinal);
        Assert.Equal("device-lost", ReportOf(result).GetProperty("workerEnd").GetString());
    }

    [Fact]
    public void a8_100_invalid_data_frames_reach_the_client_as_encode_failed_through_end_and_the_close_line()
    {
        var parameters = new StreamParameters(300, 120, 64, 64);
        var sequences = new List<long>();
        using var pair = new Pair(
            Links(encoderFaults: new CodecFaults { InvalidDataFrom = 50, InvalidDataTo = 149 }, sequences: sequences)
        );
        var media = new Media(parameters);

        ClientResult result = pair.RunClient(parameters, media);

        Assert.Equal(0, result.ExitCode);
        string close = pair.Log.WaitForClose(Generous);
        long captured;
        lock (sequences)
        {
            captured = sequences.Count(s => s is >= 50 and <= 149);
        }

        // A frame of 50 to 149 the capture skipped is never encoded, so fewer than 100 can fail (spec section 8);
        // MediaWorkerTests.EncoderFailureOutcomes shows exactly 100 on a manual clock.
        Assert.InRange(captured, 1, 100);
        Assert.Contains($" encodeFailed {captured} ", close, StringComparison.Ordinal);
        JsonElement delivery = ReportOf(result).GetProperty("delivery");
        Assert.Equal(captured, Long(delivery, "encodeFailed"));
        AssertSums(ReportOf(result));
    }

    // ---------------------------------------------------------------------------------------------------------
    // A9, client side

    [Fact]
    public void a9_the_client_receives_exactly_one_timing_per_frame_sent_with_non_decreasing_capture_encoded_and_sent_instants()
    {
        var parameters = new StreamParameters(120, 60, 64, 64);
        using var pair = new Pair(Links(encode: TimeSpan.FromMilliseconds(3)));
        var media = new Media(parameters);

        ClientResult result = pair.RunClient(parameters, media);

        Assert.Equal(0, result.ExitCode);
        string close = pair.Log.WaitForClose(Generous);
        string sentField = close.Split(" frames ")[1].Split(' ')[0];
        long framesSent = long.Parse(sentField, System.Globalization.CultureInfo.InvariantCulture);
        JsonElement report = ReportOf(result, frames: true);
        Assert.Equal(framesSent, Long(report, "timingsReceived"));
        Assert.Equal(
            framesSent,
            Long(report.GetProperty("delivery"), "captured")
                - Long(report.GetProperty("delivery"), "ringDrops")
                - Long(report.GetProperty("delivery"), "encodeFailed")
                - Long(report, "congestionSkips")
        );
        int checkedFrames = 0;
        foreach (JsonElement record in report.GetProperty("frames").EnumerateArray())
        {
            if (record.GetProperty("captureNs").ValueKind != JsonValueKind.Number)
            {
                continue;
            }

            long capture = Long(record, "captureNs"),
                encoded = Long(record, "encodedNs"),
                sent = Long(record, "sentNs");
            Assert.True(capture <= encoded && encoded <= sent, $"frame {Long(record, "frame")}: {capture} {encoded} {sent}");
            Assert.True(encoded - capture >= 3_000_000, $"encoded {encoded - capture} ns after capture, the encoder takes 3 ms");
            checkedFrames++;
        }

        Assert.True(checkedFrames > 50);
    }

    // ---------------------------------------------------------------------------------------------------------
    // A10 and A11 against a scripted host

    private sealed class ScriptedRun : IDisposable
    {
        private readonly SimulatedDatagramNetwork _network = new();
        private readonly IDatagramSocket _clientSocket;
        private readonly CancellationTokenSource _interrupt = new();
        private readonly Thread _thread;
        private readonly StreamParameters _parameters;
        private readonly long _probeOffsetNs;
        private readonly bool _forge;
        private ClientResult? _result;

        // The host's clock reads `probeOffsetNs` ahead of the client's, and its answer to a Probe takes no time.
        public ScriptedRun(StreamParameters parameters, long probeOffsetNs, bool forge)
        {
            _parameters = parameters;
            _probeOffsetNs = probeOffsetNs;
            _forge = forge;
            var keys = new PairedKeys();
            Host = new ScriptedHost(_network.Open(HostAddress), ClientAddress.Serialize(), keys.Host);
            Host.AnswerProbes(probeOffsetNs);
            _clientSocket = _network.Open(ClientAddress);
            var media = new Media(parameters);
            var client = new ClientSession(
                _clientSocket,
                HostAddress,
                parameters,
                new AcceptingSink(),
                media.Decoder,
                media.Presenter,
                media.Options,
                SystemClock.Instance,
                TimeSpan.FromSeconds(20),
                keys.ClientSecurity()
            );
            _thread = new Thread(() => Volatile.Write(ref _result, client.Run(_interrupt.Token))) { IsBackground = true };
            _thread.Start();
        }

        public ScriptedHost Host { get; }

        public long AcceptedAt { get; private set; }

        // Every Probe the host has received was answered once with its own sequence.
        public int Genuine => Host.Count(MediaType.Probe);

        public void WaitAccepted()
        {
            Host.WaitFor(RecordKind.StreamRequest, TimeSpan.FromSeconds(10));
            AcceptedAt = Stopwatch.GetTimestamp();
            Host.Accept(_parameters);
            if (!_forge)
            {
                return;
            }

            // A repeated reply for the first Probe, and replies for sequences never published: each would win the
            // lowest-round-trip filter (a negative round trip) and move the estimate by seconds.
            Received probe = Host.WaitFor(MediaType.Probe, TimeSpan.FromSeconds(10));
            long skewed = probe.T1 + _probeOffsetNs + 3_000_000_000;
            Host.ProbeReply(probe.Sequence, probe.T1, skewed, skewed + 10_000_000_000);
            Host.ProbeReply(9999, probe.T1, skewed, skewed + 10_000_000_000);
            Host.ProbeReply(500, 12345, skewed, skewed + 10_000_000_000);
        }

        public ClientResult Finish()
        {
            Assert.True(_thread.Join(TimeSpan.FromSeconds(30)), "the client session did not end");
            return Volatile.Read(ref _result)!;
        }

        public void Dispose()
        {
            _interrupt.Cancel();
            _thread.Join(TimeSpan.FromSeconds(10));
            _interrupt.Dispose();
            _clientSocket.Dispose();
            Host.Dispose();
        }
    }

    private static long ClientNs() => Nanoseconds.FromTicks(SystemClock.Instance.Now, SystemClock.Instance.Frequency);

    private static void SendFrame(ScriptedHost host, uint number, long hostOffset)
    {
        host.Frame(number);
        long now = ClientNs() + hostOffset;
        host.Timing(number, now - 2_000_000, now - 1_000_000, now);
    }

    // Superseded by the media transport spec, section 12: the media format has no `frame-number` rejection. A Timing
    // for a frame at or above the accepted count joins no frame and is not counted as received; the Timing the parser
    // rejects is the one whose outcome is above 3, counted as `timing-outcome`.
    [Fact]
    public void a10_a_timing_with_a_frame_number_at_or_above_the_accepted_count_is_rejected_as_frame_number_and_counted()
    {
        var parameters = new StreamParameters(10, 20, 1, 1);
        using var run = new ScriptedRun(parameters, 0, forge: false);
        run.WaitAccepted();
        var buffer = new byte[64];
        run.Host.Timing(10, 1, 2, 3);
        run.Host.Timing(4_000_000, 1, 2, 3);
        foreach (byte outcome in new byte[] { 4, 255 })
        {
            int length = MediaWriter.WriteTiming(buffer, 3, TimingOutcome.Sent, 1, 2, 3);
            buffer[8] = outcome;
            run.Host.Raw(buffer.AsSpan(0, length));
        }

        run.Host.Timing(3, 1, 2, 3);
        Thread.Sleep(300);
        run.Host.End(0, 0);

        ClientResult result = run.Finish();

        Assert.Contains(result.Rejected, p => p.Key == "timing-outcome" && p.Value == 2);
        Assert.Equal(1, Long(ReportOf(result), "timingsReceived"));
        Assert.Equal(2, Long(ReportOf(result).GetProperty("rejected"), "timing-outcome"));
    }

    [Fact]
    public void a11_the_client_sends_4_to_6_probes_in_the_first_second_and_ignores_unknown_and_repeated_replies()
    {
        const long offset = 7_000_000_000;
        var parameters = new StreamParameters(60, 20, 1, 1);
        using var run = new ScriptedRun(parameters, offset, forge: true);
        run.WaitAccepted();

        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(1.2))
        {
            Thread.Sleep(10);
        }

        long acceptedAt = run.AcceptedAt;
        int inFirstSecond = run.Host.All(MediaType.Probe).Count(p => (p.At - acceptedAt) / (double)Stopwatch.Frequency <= 1.0);
        Assert.InRange(inFirstSecond, 4, 6);

        for (uint frame = 0; frame < 60; frame++)
        {
            SendFrame(run.Host, frame, offset);
            Thread.Sleep(50);
        }

        run.Host.End(60, 0);
        ClientResult result = run.Finish();

        JsonElement clock = ReportOf(result).GetProperty("clock");
        long reported = Long(clock, "offsetNs");
        long bound = Long(clock, "boundNs");
        Assert.True(Math.Abs(reported - offset) <= bound + 1, $"offset {reported} is not within {bound} of {offset}");
        Assert.True(bound < 50_000_000, $"bound {bound}");
        Assert.True(Long(clock, "probesSent") >= 5);
        long answered = Long(clock, "probesAnswered");
        Assert.InRange(answered, run.Genuine - 2, run.Genuine);
    }

    // ---------------------------------------------------------------------------------------------------------
    // A13: every thread allocates nothing at steady state, over loopback UDP.

    [Fact]
    public void a13_the_host_sender_and_receive_threads_and_the_clients_receive_main_and_present_threads_allocate_nothing_at_steady_state()
    {
        UdpDatagramSocket hostSocket = UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0));
        var hostAddress = (IPEndPoint)new IPEndPoint(IPAddress.Any, 0).Create(hostSocket.LocalAddress);
        var log = new Log();
        using var stop = new CancellationTokenSource();
        var keys = new PairedKeys();
        var endpoint = new HostEndpoint(hostSocket, Links(), SystemClock.Instance, log, keys.HostSecurity());
        var hostThread = new Thread(() => endpoint.Run(stop.Token)) { IsBackground = true };
        hostThread.Start();
        // A fixed rate: a `rate` line, which the sender thread writes when the target moves, is not steady state.
        var parameters = new StreamParameters(1500, 120, 64, 64, 8000, 8000);
        using UdpDatagramSocket clientSocket = UdpDatagramSocket.Open(null);
        var media = new Media(parameters);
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

        ClientResult result = session.Run(CancellationToken.None);
        log.WaitForClose(Generous);
        stop.Cancel();
        Assert.True(hostThread.Join(TimeSpan.FromSeconds(10)));

        Assert.True(result.Ended);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(0, endpoint.SenderSteadyAllocatedBytes);
        Assert.Equal(0, endpoint.ReceiveSteadyAllocatedBytes);
        Assert.Equal(0, session.ReceiveSteadyAllocatedBytes);
        Assert.Equal(0, session.MainSteadyAllocatedBytes);
        Assert.Equal(0, session.PresentSteadyAllocatedBytes);
    }
}
