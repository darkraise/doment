using System.Diagnostics;
using System.Net;
using Doment.Core;
using Doment.Core.Seams;
using Doment.Core.TestStream;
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
            );
            _client = new Thread(() => _result = session.Run(CancellationToken.None)) { IsBackground = true };
            _client.Start();
        }

        public SecureRawHost Host { get; }

        public VerifyingSink Sink { get; } = ClientSession.ConnectSink();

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

        // Waits until the sink has seen the frames, then sends StreamEnd and returns the session's result.
        public ClientResult End(Func<bool> seen)
        {
            var watch = Stopwatch.StartNew();
            while (!seen())
            {
                Assert.True(watch.Elapsed < Generous, "the sink did not see the frames");
                Host.TryReceiveMedia(TimeSpan.FromMilliseconds(20), out _);
            }

            int n = MediaWriter.WriteRecord(_buffer, RecordKind.StreamEnd, 2, 0, 0, 0, EndReason.Done);
            Host.SendRecord(RecordKind.StreamEnd, _buffer.AsSpan(RecordHeaderBytes, n - RecordHeaderBytes));
            watch.Restart();
            while (_client.IsAlive && watch.Elapsed < Generous)
            {
                Host.TryReceiveMedia(TimeSpan.FromMilliseconds(20), out _);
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
