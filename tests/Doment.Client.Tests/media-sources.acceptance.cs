using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Doment.Core;
using Doment.Core.Seams;
using Doment.Core.TestStream;
using Doment.Core.Timing;
using Doment.Core.Transport;
using Doment.Protocol.Media;
using Doment.Simulation;

namespace Doment.Client.Tests;

/// <summary>
/// Acceptance tests of the media sources spec on the client: a real client session, built with the sink `connect`
/// uses, against a raw host that scripts its frames.
/// </summary>
[Collection(ClientGroup.Name)]
public sealed class MediaSourcesClientAcceptance
{
    private static readonly StreamParameters Two = new(2, 120, 64, 64);
    private static readonly StreamParameters Twenty = new(20, 120, 64, 64);

    // Delta 1's transport reference is 0, so the client's recovery tracker hands it to decode; its header names 7.
    [Fact]
    public void a10_connect_refuses_out_of_order_frame()
    {
        using var rig = new Rig(Two);
        rig.Accept();
        rig.Host.Frame(0, captureNs: 0);
        rig.Host.Frame(1, reference: 0, headerReference: 7, captureNs: Grid(1));

        ClientResult result = rig.End(() => rig.Sink.Verified + rig.Sink.OrderBroken >= 2);

        Assert.Equal(1, rig.Sink.OrderBroken);
        Assert.Equal("delta-reference", rig.Sink.FirstRefusal?.Rule);
        Assert.Equal(1, result.ExitCode);
    }

    [Fact]
    public void a10_connect_refuses_off_grid_frame()
    {
        using var rig = new Rig(Two);
        rig.Accept();
        rig.Host.Frame(0, captureNs: 0);
        rig.Host.Frame(1, captureNs: Grid(1) + 2_000_000);

        ClientResult result = rig.End(() => rig.Sink.Verified + rig.Sink.TimingBroken >= 2);

        Assert.Equal(1, rig.Sink.TimingBroken);
        Assert.Equal("capture-grid", rig.Sink.FirstRefusal?.Rule);
        Assert.Equal(1, result.ExitCode);
    }

    // The key frame goes out before the accept record and has time to reach the decoding thread first.
    [Fact]
    public void frame_before_stream_accept_is_verified()
    {
        using var rig = new Rig(Two);
        rig.AwaitRequest();
        rig.Host.Frame(0, captureNs: 0);
        Thread.Sleep(200);
        rig.SendAccept();
        rig.Host.Frame(1, captureNs: Grid(1));

        ClientResult result = rig.End(() => rig.Sink.Verified >= 2);

        Assert.Equal(2, rig.Sink.Verified);
        Assert.Equal(0, rig.Sink.OrderBroken);
        Assert.Equal(0, rig.Sink.TimingBroken);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public void a11_capture_mismatch_fails_connect()
    {
        using var rig = new Rig(Two);
        rig.Accept();
        long start = Rig.HostNs() - 1_000_000_000;
        rig.Host.Frame(0, captureNs: start);
        rig.Timing(0, start);
        rig.Host.Frame(1, captureNs: start + Grid(1));
        rig.Timing(1, start + Grid(1) + 1_000);

        ClientResult result = rig.End(() => rig.Sink.Verified >= 2);

        Assert.Equal(2, rig.Sink.Verified);
        Assert.Equal(1, result.Report.Timeline.CaptureMismatch);
        using JsonDocument summary = JsonDocument.Parse(result.ToJson());
        Assert.Equal(1, summary.RootElement.GetProperty("sink").GetProperty("captureMismatch").GetInt64());
        Assert.Equal(1, result.ExitCode);
    }

    // Frames 5 and 9 carry a changed content byte; recovery frames 6 and 10 skip over them, so every other frame reaches
    // the sink in order.
    [Fact]
    public void a17_report_carries_sink_and_stage()
    {
        using var rig = new Rig(Twenty);
        rig.Accept();
        rig.AnswerProbe();
        long start = Rig.HostNs() - 1_000_000_000;
        for (uint f = 0; f < 20; f++)
        {
            long capture = start + Grid(f);
            if (f is 6 or 10)
            {
                rig.Host.Frame(f, kind: FrameKind.Recovery, reference: f - 2, captureNs: capture);
            }
            else
            {
                rig.Host.Frame(f, corruptByte: f is 5 or 9 ? 100 : null, captureNs: capture);
            }

            rig.Timing(f, capture);

            // As a host paces its frames: a burst would outrun the client's eight frame buffers.
            rig.Until(() => rig.Sink.Verified + rig.Sink.Corrupt > f);
        }

        ClientResult result = rig.End(() => rig.Sink.Verified + rig.Sink.Corrupt >= 20, 20);

        using JsonDocument summary = JsonDocument.Parse(result.ToJson());
        JsonElement root = summary.RootElement;
        JsonElement sink = root.GetProperty("sink");
        Assert.Equal(18, sink.GetProperty("verified").GetInt64());
        Assert.Equal(2, sink.GetProperty("corrupt").GetInt64());
        Assert.Equal(0, sink.GetProperty("orderBroken").GetInt64());
        Assert.Equal(0, sink.GetProperty("timingBroken").GetInt64());
        Assert.Equal(0, sink.GetProperty("captureMismatch").GetInt64());
        Assert.Equal(0, root.GetProperty("referenceLost").GetInt64());
        Assert.Equal(2, root.GetProperty("corrupt").GetInt64());
        JsonElement refusal = root.GetProperty("firstRefusal");
        Assert.Equal(5, refusal.GetProperty("frame").GetInt64());
        Assert.Equal("content", refusal.GetProperty("rule").GetString());
        Assert.Equal(1, result.ExitCode);

        string[] refusals =
        [
            .. rig.Log.ToString().Split('\n').Where(l => l.StartsWith("sink refused", StringComparison.Ordinal)),
        ];
        Assert.StartsWith("sink refused frame 5 content expected ", Assert.Single(refusals), StringComparison.Ordinal);

        using var written = new MemoryStream();
        HarnessReport.Write(written, result.Report, frames: true);
        using JsonDocument report = JsonDocument.Parse(written.ToArray());
        JsonElement[] frames = [.. report.RootElement.GetProperty("frames").EnumerateArray()];
        string ClassOf(uint frame) =>
            frames.Single(f => f.GetProperty("frame").GetUInt32() == frame).GetProperty("class").GetString()!;
        Assert.Equal("corrupt", ClassOf(5));
        Assert.Equal("corrupt", ClassOf(9));

        var spans = new List<long>();
        foreach (JsonElement frame in frames)
        {
            string cls = frame.GetProperty("class").GetString()!;
            if (cls is "corrupt" || frame.GetProperty("encodedNs").ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            long encoded = frame.GetProperty("encodedNs").GetInt64();
            long received = frame.GetProperty("receivedNs").GetInt64();
            if (frame.GetProperty("presentedNs").ValueKind != JsonValueKind.Null)
            {
                long sent = frame.GetProperty("sentNs").GetInt64();
                Assert.Equal(received - encoded, (sent - encoded) + (received - sent));
            }

            spans.Add(received - encoded);
        }

        JsonElement stage = report.RootElement.GetProperty("stages").GetProperty("encodedToReceived");
        StageStats expected = Percentiles.Of(spans.ToArray());
        Assert.Equal(18, spans.Count);
        Assert.Equal(18, stage.GetProperty("count").GetInt64());
        Assert.Equal(expected.P50Ns, stage.GetProperty("p50Ns").GetInt64());
        Assert.Equal(expected.P99Ns, stage.GetProperty("p99Ns").GetInt64());
        Assert.Equal(expected.MinNs, stage.GetProperty("minNs").GetInt64());
        Assert.Equal(expected.MaxNs, stage.GetProperty("maxNs").GetInt64());
    }

    [Theory]
    [InlineData("2560x1440", true)]
    [InlineData("7680x7680", true)]
    [InlineData("7681x1440", false)]
    [InlineData("1440x7681", false)]
    public void a15_connect_side_bounds(string size, bool parses)
    {
        Assert.Equal(
            parses,
            ConnectOptions.TryParse(["127.0.0.1:9000", "--frames", "600", "--size", size], out ConnectOptions? options)
        );
        if (parses)
        {
            Assert.Equal(size, $"{options!.Parameters.Width}x{options.Parameters.Height}");
        }
    }

    private static long Grid(uint frame) => frame * 1_000_000_000L / Two.FramesPerSecond;

    private sealed class Rig : IDisposable
    {
        private const int RecordHeaderBytes = 3;
        private static readonly IPEndPoint HostAddress = new(IPAddress.Parse("10.0.0.1"), 7000);
        private static readonly IPEndPoint ClientAddress = new(IPAddress.Parse("10.0.0.2"), 40000);
        private static readonly TimeSpan Generous = TimeSpan.FromSeconds(20);

        private readonly IDatagramSocket _clientSocket;
        private readonly StreamParameters _parameters;
        private readonly Thread _client;
        private readonly byte[] _buffer = new byte[MediaLimits.MaxPlaintext];
        private readonly byte[] _out = new byte[MediaLimits.MaxPlaintext];
        private ClientResult? _result;

        public Rig(StreamParameters parameters)
        {
            _parameters = parameters;
            var network = new SimulatedDatagramNetwork();
            var keys = new PairedKeys();
            Host = new SecureRawHost(network.Open(HostAddress), ClientAddress.Serialize(), keys.Host);
            Host.ServeMedia();
            _clientSocket = network.Open(ClientAddress);
            var media = new SimulatedMedia(parameters);
            var session = new ClientSession(
                _clientSocket,
                HostAddress,
                parameters,
                Sink,
                media.Decoder,
                media.Presenter,
                media.Options,
                SystemClock.Instance,
                TimeSpan.FromSeconds(30),
                keys.ClientSecurity()
            )
            {
                Log = Log,
            };

            _client = new Thread(() => _result = session.Run(CancellationToken.None)) { IsBackground = true };
            _client.Start();
        }

        public SecureRawHost Host { get; }

        public VerifyingSink Sink { get; } = ClientSession.ConnectSink();

        public StringWriter Log { get; } = new();

        // The host's clock is the client's, so the clock offset the client estimates is near 0.
        public static long HostNs() => Nanoseconds.FromTicks(Stopwatch.GetTimestamp(), Stopwatch.Frequency);

        public void Timing(uint frame, long captureNs)
        {
            int n = MediaWriter.WriteTiming(
                _out,
                frame,
                TimingOutcome.Sent,
                captureNs,
                captureNs + 1_000_000,
                captureNs + 2_000_000
            );
            Host.Sealed(_out.AsSpan(0, n));
        }

        // Waits for the client's first Probe and answers it, so the client has a clock estimate.
        public void AnswerProbe()
        {
            var watch = Stopwatch.StartNew();
            while (!Answered(TimeSpan.FromMilliseconds(20)))
            {
                Assert.True(watch.Elapsed < Generous, "no Probe arrived");
            }
        }

        // Takes one message from the client and answers it when it is a Probe; true when it was one.
        private bool Answered(TimeSpan wait)
        {
            if (!Host.TryReceiveMedia(wait, out MediaMessage message) || message.Type != MediaType.Probe)
            {
                return false;
            }

            long hostNs = Nanoseconds.FromTicks(Host.ReceivedAt, Stopwatch.Frequency);
            Host.Sealed(_out.AsSpan(0, MediaWriter.WriteProbeReply(_out, message.Sequence, message.T1, hostNs, hostNs)));
            return true;
        }

        // Takes the client's StreamRequest and accepts it as asked.
        public void Accept()
        {
            AwaitRequest();
            SendAccept();
        }

        public void AwaitRequest()
        {
            var kinds = new List<RecordKind>();
            var watch = Stopwatch.StartNew();
            while (!kinds.Contains(RecordKind.StreamRequest))
            {
                Assert.True(watch.Elapsed < Generous, "no StreamRequest arrived");
                if (Host.TryReceiveMedia(TimeSpan.FromMilliseconds(20), out _))
                {
                    while (Host.Control.TryTakeRecord(_buffer, out RecordKind kind, out _))
                    {
                        kinds.Add(kind);
                    }
                }
            }
        }

        public void SendAccept()
        {
            int n = MediaWriter.WriteRecord(_buffer, RecordKind.StreamAccept, _parameters);
            Host.SendRecord(RecordKind.StreamAccept, _buffer.AsSpan(RecordHeaderBytes, n - RecordHeaderBytes));
        }

        // Answers the client's Probes until the sink has seen the frames.
        public void Until(Func<bool> seen)
        {
            var watch = Stopwatch.StartNew();
            while (!seen())
            {
                Assert.True(watch.Elapsed < Generous, "the sink did not see the frames");
                Answered(TimeSpan.FromMilliseconds(5));
            }
        }

        // Waits until the sink has seen the frames, then sends StreamEnd and returns the session's result.
        public ClientResult End(Func<bool> seen, uint framesSent = 2)
        {
            Until(seen);
            int n = MediaWriter.WriteRecord(_buffer, RecordKind.StreamEnd, framesSent, 0, 0, 0, EndReason.Done);
            Host.SendRecord(RecordKind.StreamEnd, _buffer.AsSpan(RecordHeaderBytes, n - RecordHeaderBytes));
            var watch = Stopwatch.StartNew();
            while (_client.IsAlive && watch.Elapsed < Generous)
            {
                Answered(TimeSpan.FromMilliseconds(20));
            }

            Assert.True(_client.Join(Generous), "the client did not end");
            Assert.NotNull(_result);
            return _result;
        }

        public void Dispose()
        {
            Host.Dispose();
            _clientSocket.Dispose();
        }
    }
}
