using System.Net;
using Doment.Core;
using Doment.Core.Seams;
using Doment.Core.Timing;
using Doment.Core.Transport;
using Doment.Host;
using Doment.Protocol.Skeleton;
using Doment.Simulation;
using Doment.Worker;

namespace Doment.Client.Tests;

public enum DropRuleCase
{
    FirstTwoHellosDropped,
    FirstByeDropped,
    EverySecondKeepaliveDropped,
    RingDropsReachTheClient,
    StartUnavailable,
    LoseDeviceAlways,
    TimeoutOnly,
}

public enum MediaFault
{
    DecoderInvalidAt7,
}

[Collection(ClientGroup.Name)]
public sealed class SessionPairTests
{
    private static readonly IPEndPoint HostAddress = new(IPAddress.Parse("10.0.0.1"), 7000);
    private static readonly IPEndPoint ClientAddress = new(IPAddress.Parse("10.0.0.2"), 40000);

    [Theory]
    [InlineData(DropRuleCase.FirstTwoHellosDropped)]
    [InlineData(DropRuleCase.FirstByeDropped)]
    [InlineData(DropRuleCase.EverySecondKeepaliveDropped)]
    [InlineData(DropRuleCase.RingDropsReachTheClient)]
    [InlineData(DropRuleCase.StartUnavailable)]
    [InlineData(DropRuleCase.LoseDeviceAlways)]
    [InlineData(DropRuleCase.TimeoutOnly)]
    public void ScriptedDrops(DropRuleCase rule)
    {
        var network = new SimulatedDatagramNetwork();
        var log = new LockedLog();
        ScreenFaults faults = rule switch
        {
            DropRuleCase.StartUnavailable => new ScreenFaults(StartUnavailable: true),
            DropRuleCase.LoseDeviceAlways => new ScreenFaults(LoseDeviceAlways: true),
            DropRuleCase.TimeoutOnly => new ScreenFaults(TimeoutOnly: true),
            _ => new ScreenFaults(),
        };
        Func<IMediaLink> links = () =>
        {
            var screen = new SimulatedScreen(SystemClock.Instance, faults);
            var link = new InProcessWorkerLink(
                () => new SimulatedCapture(screen),
                () => new SimulatedEncoder(screen.Clock, TimeSpan.Zero),
                screen.Clock
            );
            return rule == DropRuleCase.RingDropsReachTheClient ? new SlowLink(link) : link;
        };
        int seen = 0;
        DropRule? drop = rule switch
        {
            DropRuleCase.FirstTwoHellosDropped => (d, ordinal) => ordinal < 2 && Interlocked.Increment(ref seen) > 0,
            DropRuleCase.FirstByeDropped => (d, _) => IsType(d, MessageType.Bye) && Interlocked.Increment(ref seen) == 1,
            DropRuleCase.EverySecondKeepaliveDropped => (d, _) =>
                IsType(d, MessageType.Keepalive) && Interlocked.Increment(ref seen) % 2 == 0,
            _ => null,
        };
        if (drop is not null)
        {
            network.Drop(ClientAddress, HostAddress, drop);
        }

        var parameters = rule switch
        {
            DropRuleCase.EverySecondKeepaliveDropped => new StreamParameters(600, 60, 64, 64),
            DropRuleCase.RingDropsReachTheClient => new StreamParameters(60, 60, 64, 64),
            _ => new StreamParameters(30, 60, 64, 64),
        };

        using var stop = new CancellationTokenSource();
        var endpoint = new HostEndpoint(network.Open(HostAddress), links, SystemClock.Instance, log);
        var hostThread = new Thread(() => endpoint.Run(stop.Token)) { IsBackground = true };
        hostThread.Start();
        using IDatagramSocket clientSocket = network.Open(ClientAddress);
        var media = new SimulatedMedia(parameters);
        var session = new ClientSession(
            clientSocket,
            HostAddress,
            parameters,
            new VerifyingSink(parameters),
            media.Decoder,
            media.Presenter,
            media.Options,
            SystemClock.Instance,
            TimeSpan.FromSeconds(30)
        );

        ClientResult result = session.Run(CancellationToken.None);
        if (rule != DropRuleCase.StartUnavailable)
        {
            WaitForLine(log, l => l.Contains(" close ", StringComparison.Ordinal));
        }

        stop.Cancel();
        Assert.True(hostThread.Join(TimeSpan.FromSeconds(5)));
        List<string> lines = log.Lines();

        switch (rule)
        {
            case DropRuleCase.StartUnavailable:
                Assert.Equal(5, result.ExitCode);
                Assert.Equal(BusyReason.CaptureUnavailable, result.Busy);
                break;

            case DropRuleCase.RingDropsReachTheClient:
                Assert.True(result.Ended);
                Assert.True(result.RingDrops >= 1, $"ringDrops {result.RingDrops}");
                break;

            case DropRuleCase.LoseDeviceAlways:
                Assert.True(result.Ended);
                Assert.Contains("worker device-lost", lines);
                break;

            case DropRuleCase.TimeoutOnly:
                Assert.True(result.Ended);
                Assert.Contains("worker capture-stalled", lines);
                break;

            default:
                Assert.True(result.Accepted);
                Assert.True(result.Ended);
                Assert.Equal(0, result.ExitCode);
                // Under load the simulated capture skips frames and the ring drops some: both are gaps the spec
                // counts as missing, so only frames that were sent are owed, and every one of them is.
                string close = Assert.Single(lines, l => l.Contains(" close ", StringComparison.Ordinal));
                Assert.Equal(FramesSent(close), result.Complete);
                Assert.True(result.Complete >= parameters.Frames / 2, $"complete {result.Complete}; {close}");
                // The rule fired: two Hellos dropped, or a later Bye or Keepalive sent after the one dropped.
                Assert.True(
                    rule == DropRuleCase.FirstTwoHellosDropped ? Volatile.Read(ref seen) == 2 : Volatile.Read(ref seen) >= 2,
                    $"{rule} saw {Volatile.Read(ref seen)}"
                );
                Assert.Equal(0, result.Corrupt);
                Assert.Equal(0, result.Incomplete);
                Assert.Single(
                    lines,
                    l => l.Contains(" close ", StringComparison.Ordinal) && l.Contains(" end bye ", StringComparison.Ordinal)
                );
                Assert.DoesNotContain(lines, l => l.Contains("client-lost", StringComparison.Ordinal));
                break;
        }
    }

    [Fact]
    public void DeliveryAccounted()
    {
        var parameters = new StreamParameters(120, 60, 64, 64);
        ClientResult result = RunPair(parameters, new SimulatedMedia(parameters));

        Assert.Equal(0, result.ExitCode);
        TimelineSummary timeline = result.Report.Timeline;
        AssertAccounted(timeline);
        Assert.True(timeline.Shown > 0, "no frame was shown");
        Assert.True(timeline.EndToEnd.Count > 0, "no frame was timed");
    }

    [Theory]
    [InlineData(MediaFault.DecoderInvalidAt7)]
    public void FailureOutcomes(MediaFault fault)
    {
        var parameters = new StreamParameters(120, 60, 64, 64);
        SimulatedMedia media = fault switch
        {
            MediaFault.DecoderInvalidAt7 => new SimulatedMedia(
                parameters,
                decoderFaults: new CodecFaults { InvalidDataFrom = 7, InvalidDataTo = 7 }
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(fault), fault, null),
        };

        ClientResult result = RunPair(parameters, media);
        TimelineSummary timeline = result.Report.Timeline;
        AssertAccounted(timeline);
        switch (fault)
        {
            case MediaFault.DecoderInvalidAt7:
                Assert.Equal(0, result.ExitCode);
                Assert.Equal("decodeFailed", Assert.Single(timeline.Frames, r => r.Frame == 7).Class);
                Assert.Equal(1, timeline.DecodeFailed);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(fault), fault, null);
        }
    }

    [Fact]
    public void ReceiveDoesNotAllocate()
    {
        var hostSocket = UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0));
        var hostAddress = (IPEndPoint)new IPEndPoint(IPAddress.Any, 0).Create(hostSocket.LocalAddress);
        var log = new LockedLog();
        using var stop = new CancellationTokenSource();
        var endpoint = new HostEndpoint(
            hostSocket,
            () =>
            {
                var screen = new SimulatedScreen(SystemClock.Instance);
                return new InProcessWorkerLink(
                    () => new SimulatedCapture(screen),
                    () => new SimulatedEncoder(screen.Clock, TimeSpan.Zero),
                    screen.Clock
                );
            },
            SystemClock.Instance,
            log
        );
        var hostThread = new Thread(() => endpoint.Run(stop.Token)) { IsBackground = true };
        hostThread.Start();

        var parameters = new StreamParameters(1500, 120, 64, 64);
        using UdpDatagramSocket clientSocket = UdpDatagramSocket.Open(null);
        var media = new SimulatedMedia(parameters);
        var session = new ClientSession(
            clientSocket,
            hostAddress,
            parameters,
            new VerifyingSink(parameters),
            media.Decoder,
            media.Presenter,
            media.Options,
            SystemClock.Instance,
            TimeSpan.FromSeconds(30)
        );
        using var interrupt = new CancellationTokenSource();
        ClientResult? result = null;
        var clientThread = new Thread(() => result = session.Run(interrupt.Token)) { IsBackground = true };
        clientThread.Start();

        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (session.ReceiveSteadyAllocatedBytes is null && clientThread.IsAlive && watch.Elapsed.TotalSeconds < 30)
        {
            Thread.Sleep(50);
        }

        interrupt.Cancel();
        Assert.True(clientThread.Join(TimeSpan.FromSeconds(5)));
        stop.Cancel();
        Assert.True(hostThread.Join(TimeSpan.FromSeconds(5)));
        Assert.NotNull(result);
        Assert.Equal(0, session.ReceiveSteadyAllocatedBytes);
    }

    // Spec sections 8 and 9: every captured frame is shown or in one drop class, and the stages count the timed shows.
    private static void AssertAccounted(TimelineSummary timeline)
    {
        long captured = Assert.NotNull(timeline.Captured);
        long dropped = Assert.NotNull(timeline.Dropped);
        Assert.Equal(captured, timeline.Shown + dropped);
        Assert.Equal<long?>(
            dropped,
            timeline.RingDrops + timeline.EncodeFailed + timeline.LostInNetwork + timeline.DecodeFailed + timeline.Replaced
        );
        Assert.True(timeline.Refreshes >= timeline.Shown, $"refreshes {timeline.Refreshes}, shown {timeline.Shown}");
        StageStats[] stages =
        [
            timeline.Encode,
            timeline.Send,
            timeline.Receive,
            timeline.Decode,
            timeline.Present,
            timeline.EndToEnd,
        ];
        foreach (StageStats stage in stages)
        {
            Assert.Equal(timeline.OnTime + timeline.Late, stage.Count);
            if (stage.Count > 0)
            {
                Assert.True(stage.MinNs <= stage.P50Ns && stage.P50Ns <= stage.P99Ns && stage.P99Ns <= stage.MaxNs, $"{stage}");
            }
        }
    }

    // A host and a client over SimulatedDatagramNetwork on the system clock, run to the host's close line.
    private static ClientResult RunPair(StreamParameters parameters, SimulatedMedia media)
    {
        var network = new SimulatedDatagramNetwork();
        var log = new LockedLog();
        using var stop = new CancellationTokenSource();
        var endpoint = new HostEndpoint(
            network.Open(HostAddress),
            () =>
            {
                var screen = new SimulatedScreen(SystemClock.Instance);
                return new InProcessWorkerLink(
                    () => new SimulatedCapture(screen),
                    () => new SimulatedEncoder(screen.Clock, TimeSpan.Zero),
                    screen.Clock
                );
            },
            SystemClock.Instance,
            log
        );
        var hostThread = new Thread(() => endpoint.Run(stop.Token)) { IsBackground = true };
        hostThread.Start();
        using IDatagramSocket clientSocket = network.Open(ClientAddress);
        var session = new ClientSession(
            clientSocket,
            HostAddress,
            parameters,
            new VerifyingSink(parameters),
            media.Decoder,
            media.Presenter,
            media.Options,
            SystemClock.Instance,
            TimeSpan.FromSeconds(30)
        );

        ClientResult result = session.Run(CancellationToken.None);
        WaitForLine(log, l => l.Contains(" close ", StringComparison.Ordinal));
        stop.Cancel();
        Assert.True(hostThread.Join(TimeSpan.FromSeconds(5)));
        return result;
    }

    private static long FramesSent(string close)
    {
        string[] words = close.Split(' ');
        return long.Parse(words[Array.IndexOf(words, "frames") + 1], System.Globalization.CultureInfo.InvariantCulture);
    }

    private static bool IsType(ReadOnlySpan<byte> datagram, MessageType type) =>
        SkeletonParser.Parse(datagram, out SkeletonMessage message) == Rejection.None && message.Type == type;

    private static void WaitForLine(LockedLog log, Func<string, bool> match)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!log.Lines().Any(match))
        {
            Assert.True(watch.Elapsed.TotalSeconds < 10, "no matching line in:\n" + string.Join('\n', log.Lines()));
            Thread.Sleep(10);
        }
    }
}
