using System.Diagnostics;
using System.Globalization;
using System.Net;
using Doment.Core;
using Doment.Core.TestStream;
using Doment.Core.Timing;
using Doment.Core.Transport;
using Doment.Host;
using Doment.Protocol.Media;
using Doment.Simulation;
using Doment.Worker;

namespace Doment.Client.Tests;

[Collection(ClientGroup.Name)]
public sealed class RunSummaryTests
{
    private static readonly IPEndPoint HostAddress = new(IPAddress.Parse("10.0.0.1"), 7000);
    private static readonly IPEndPoint ClientAddress = new(IPAddress.Parse("10.0.0.2"), 40000);
    private static readonly StageStats Empty = new(0, null, null, null, null);

    [Fact]
    public void JsonSummaryCarriesTheTransportFields()
    {
        KeyValuePair<string, long>[] rejected = [new("length", 2)];
        var report = new HarnessReportModel
        {
            Session = 0x0a0b0c0d,
            Peer = "10.0.0.1:7000",
            Width = 64,
            Height = 64,
            Fps = 60,
            RefreshHz = 60,
            DeadlineMs = 33,
            Requested = 600,
            Accepted = true,
            Ended = true,
            ExitCode = 0,
            Rejected = rejected,
            ProbesSent = 0,
            ProbesAnswered = 0,
            Timeline = new TimelineSummary
            {
                Encode = Empty,
                Send = Empty,
                Receive = Empty,
                Decode = Empty,
                Present = Empty,
                EndToEnd = Empty,
                Frames = [],
            },
        };
        var result = new ClientResult(
            0x0a0b0c0d,
            "10.0.0.1:7000",
            600,
            true,
            590,
            4,
            0,
            6,
            0,
            0,
            1,
            rejected,
            true,
            0,
            null,
            report,
            null,
            Transport: "tcp",
            KeyFrames: 2,
            RecoveryFrames: 3,
            FecRecoveredFrames: 4,
            ReferenceLost: 5,
            CongestionSkips: 6
        );

        Assert.Equal(
            "{\"session\":\"0a0b0c0d\",\"peer\":\"10.0.0.1:7000\",\"requested\":600,\"accepted\":true,\"complete\":590,"
                + "\"incomplete\":4,\"late\":0,\"missing\":6,\"corrupt\":0,\"outOfOrder\":0,\"ringDrops\":1,"
                + "\"rejected\":{\"length\":2},\"ended\":true,\"transport\":\"tcp\",\"keyFrames\":2,\"recoveryFrames\":3,"
                + "\"fecRecoveredFrames\":4,\"referenceLost\":5,\"congestionSkips\":6,\"sink\":{\"verified\":0,"
                + "\"corrupt\":0,\"orderBroken\":0,\"timingBroken\":0,\"captureMismatch\":0},\"firstRefusal\":null}",
            result.ToJson()
        );
    }

    [Fact]
    public void DeliveryClassesAreExclusive()
    {
        var parameters = new StreamParameters(600, 120, 64, 64, 8000, 8000);
        var network = new SimulatedDatagramNetwork(SystemClock.Instance, seed: 39);
        LinkProfile lossy = LinkProfile.Default with { Loss = 0.05 };
        network.Link(HostAddress, ClientAddress, lossy);
        network.Link(ClientAddress, HostAddress, lossy);
        var keys = new PairedKeys();
        var log = new LockedLog();
        using var stop = new CancellationTokenSource();
        var endpoint = new HostEndpoint(
            network.Open(HostAddress),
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
            log,
            keys.HostSecurity()
        );
        var host = new Thread(() => endpoint.Run(stop.Token)) { IsBackground = true };
        host.Start();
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
            TimeSpan.FromSeconds(60),
            keys.ClientSecurity()
        );

        ClientResult result = session.Run(CancellationToken.None);
        string? close = null;
        var watch = Stopwatch.StartNew();
        while (close is null && watch.Elapsed < TimeSpan.FromSeconds(20))
        {
            close = log.Lines().FirstOrDefault(l => l.Contains(" close peer ", StringComparison.Ordinal));
            Thread.Sleep(5);
        }

        stop.Cancel();
        Assert.True(host.Join(TimeSpan.FromSeconds(5)));
        Assert.NotNull(close);
        Assert.True(result.Ended, "the stream did not end");

        // The host's own count of the frames it sent, from its close line.
        string[] words = close.Split(' ');
        long sent = long.Parse(words[Array.IndexOf(words, "frames") + 1], CultureInfo.InvariantCulture);
        HarnessReportModel report = result.Report;
        TimelineSummary delivery = report.Timeline;
        long captured = Assert.NotNull(delivery.Captured);
        Assert.Equal<long?>(sent + delivery.RingDrops + delivery.EncodeFailed + report.CongestionSkips, captured);
        Assert.Equal(parameters.Frames, captured + delivery.Skipped);

        // Spec section 10: a frame not shown is in exactly one class, so the classes add up to the frames not shown,
        // and the frames lost in the network are the frames the host sent less those handed to the decoder and those
        // whose reference was lost.
        Assert.Equal<long?>(
            captured - delivery.Shown,
            delivery.RingDrops
                + delivery.EncodeFailed
                + report.CongestionSkips
                + delivery.LostInNetwork
                + report.ReferenceLost
                + delivery.DecodeFailed
                + delivery.Replaced
        );
        Assert.Equal<long?>(sent - result.Complete - result.ReferenceLost, delivery.LostInNetwork);
        Assert.True(delivery.LostInNetwork >= 0, $"lostInNetwork {delivery.LostInNetwork}");
        Assert.True(delivery.LostInNetwork + report.ReferenceLost > 0, "the lossy link lost no frame");
        Assert.Equal(result.ReferenceLost, report.ReferenceLost);
        Assert.Equal(result.CongestionSkips, report.CongestionSkips);
        Assert.Equal("udp", report.Transport);
        Assert.Equal(result.KeyFrames, report.KeyFrames);
        Assert.Equal(result.RecoveryFrames, report.RecoveryFrames);
        Assert.Equal(result.FecRecoveredFrames, report.FecRecoveredFrames);
        Assert.True(report.FecRecoveredFrames > 0, "no frame needed parity");
    }
}
