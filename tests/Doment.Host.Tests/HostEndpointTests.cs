using System.Buffers.Binary;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text;
using Doment.Core;
using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Core.TestStream;
using Doment.Core.Timing;
using Doment.Core.Transport;
using Doment.Core.Transport.ErrorCorrection;
using Doment.Protocol.Media;
using Doment.Protocol.Secure;
using Doment.Simulation;
using Doment.Worker;

namespace Doment.Host.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class HostGroup
{
    public const string Name = "Host";
}

public enum HelloRule
{
    RepeatedRequestGetsBusy,
    OtherConnectionGetsBusy,
    OutOfBoundsGetsBusy2,
    UnavailableGetsBusy3,
    UnsupportedGetsBusy2,
    ThrowingStartGetsBusy3,
}

public enum EndingRule
{
    FiveEndsDropped,
    NoBye,
    ClientLost,
    OtherConnectionIsIgnored,
    KeepalivesKeepStreamOpen,
    StopMidStream,
    WorkerDeviceLost,
    WorkerCaptureStalled,
    WorkerFailed,
}

[Collection(HostGroup.Name)]
public sealed class HostEndpointTests
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(10);
    private static readonly IPEndPoint ClientA = new(IPAddress.Parse("10.0.0.2"), 40000);
    private static readonly IPEndPoint ClientB = new(IPAddress.Parse("10.0.0.3"), 40000);
    private static readonly StreamParameters Short = new(30, 60, 64, 64, 8000, 8000);
    private static readonly StreamParameters Long = new(600, 60, 64, 64, 8000, 8000);

    [Fact]
    public void OpensStreamsAndCloses()
    {
        using var host = new HostHarness(HostHarness.Simulated());
        using var client = host.Client(ClientA);

        client.Hello(Short);

        Received end = client.WaitFor(r => r.Kind == RecordKind.StreamEnd, Generous);
        TimedLine close = host.Log.WaitLine(l => l.Contains(" close ", StringComparison.Ordinal), Generous);
        // WaitFrame skips frames a starved worker collects late (walking skeleton spec, section 8): the floor is
        // A1's 90%, and every frame sent arrives.
        uint sent = end.FramesSent;
        Assert.InRange(sent, 27u, 30u);
        Assert.Equal(
            $"session {client.Id:x8} close peer 10.0.0.2:40000 frames {sent} ringDrops 0 encodeFailed 0 recreated 0 rejected 0 end bye worker done",
            close.Text
        );
        Assert.Contains($"session {client.Id:x8} open peer 10.0.0.2:40000 64x64 fps 60 frames 30", host.Log.Texts());
        Assert.Equal(1, client.Count(RecordKind.StreamAccept));
        Assert.Equal(EndReason.Done, end.End);
        Dictionary<uint, int> packets = client.PacketsPerFrame();
        Assert.Equal((int)sent, packets.Count);
        Assert.All(packets.Keys, n => Assert.InRange(n, 0u, 29u));
        Dictionary<uint, byte[]> frames = client.CompleteFrames();
        Assert.Equal(packets.Keys.Order(), frames.Keys.Order());
        Assert.All(frames, f => Assert.True(ReferenceFrames.Verify(f.Key, f.Value), $"frame {f.Key}"));
        Assert.InRange(client.MaxPacketLength, 1, MediaLimits.MaxPlaintext);
    }

    [Theory]
    [InlineData("lost-once")]
    [InlineData("invalid-data")]
    public void EncoderFaultsReachClient(string fault)
    {
        CodecFaults faults =
            fault == "lost-once"
                ? new CodecFaults { LoseDeviceOnceAt = 10 }
                : new CodecFaults { InvalidDataFrom = 0, InvalidDataTo = 99 };
        uint frames = fault == "lost-once" ? 30u : 200u;
        using var host = new HostHarness(() =>
        {
            var screen = new SimulatedScreen(SystemClock.Instance);
            int created = 0;
            return new InProcessWorkerLink(
                () => new SimulatedCapture(screen),
                () => new SimulatedEncoder(screen.Clock, TimeSpan.Zero, faults, recreated: created++ > 0),
                screen.Clock
            );
        });
        using var client = host.Client(ClientA, keepalive: true);

        client.Hello(new StreamParameters(frames, 60, 64, 64, 8000, 8000));

        Received end = client.WaitFor(r => r.Kind == RecordKind.StreamEnd, TimeSpan.FromSeconds(20));
        TimedLine close = host.Log.WaitLine(l => l.Contains(" close ", StringComparison.Ordinal), Generous);
        Dictionary<uint, byte[]> received = client.CompleteFrames();
        Assert.NotEmpty(received);
        Assert.All(received, f => Assert.True(ReferenceFrames.Verify(f.Key, f.Value), $"frame {f.Key}"));
        if (fault == "lost-once")
        {
            Assert.Contains(" recreated 1 ", close.Text, StringComparison.Ordinal);
            Assert.Contains(" end bye worker done", close.Text, StringComparison.Ordinal);
        }
        else
        {
            // A frame of 0 to 99 the capture skipped is never encoded, so fewer than 100 can fail (section 8).
            long failed = Counter(close, "encodeFailed");
            Assert.InRange(failed, 90, 100);
            Assert.Equal((uint)failed, end.EncodeFailures);
            Assert.All(received.Keys, n => Assert.InRange(n, 100u, 199u));
        }
    }

    [Fact]
    public void TimingPerFrame()
    {
        using var host = new HostHarness(() => new FakeMediaLink(publish: 30));
        using var client = host.Client(ClientA);

        client.Hello(Short);

        client.WaitFor(r => r.Kind == RecordKind.StreamEnd, Generous);
        List<TimingSeen> timings = client.Timings();
        Assert.Equal(Enumerable.Range(0, 30).Select(n => (uint)n), timings.Select(t => t.Frame));
        long frequency = SystemClock.Instance.Frequency;
        foreach (TimingSeen timing in timings)
        {
            Assert.Equal(TimingOutcome.Sent, timing.Outcome);
            Assert.True(timing.AfterLastPacket, $"frame {timing.Frame}'s Timing came before its last packet");
            Assert.Equal(Nanoseconds.FromTicks(FakeMediaLink.CaptureTicksOf(timing.Frame), frequency), timing.CaptureNs);
            Assert.Equal(Nanoseconds.FromTicks(FakeMediaLink.EncodedTicksOf(timing.Frame), frequency), timing.EncodedNs);
            Assert.True(timing.SentNs >= timing.EncodedNs, $"frame {timing.Frame} sent before it was encoded");
        }
    }

    [Fact]
    public void ProbeReplies()
    {
        using var host = new HostHarness(HostHarness.Simulated());
        using var client = host.Client(ClientA);
        using var other = host.Client(ClientB);

        client.Hello(Long);
        client.WaitFor(r => r.Kind == RecordKind.StreamAccept, Generous);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        uint sent = 0;
        while (watch.Elapsed < TimeSpan.FromSeconds(5))
        {
            client.Probe(sent, 1_000 + sent);
            sent++;
            Thread.Sleep(200);
        }
        // A probe names no session: another connection's probe reaches nobody else.
        other.Probe(1_001, 7);
        Thread.Sleep(300);

        List<ReplySeen> replies = client.Replies();
        Assert.Equal(Enumerable.Range(0, (int)sent).Select(n => (uint)n), replies.Select(r => r.Sequence));
        Assert.All(
            replies,
            r =>
            {
                Assert.Equal(1_000 + r.Sequence, r.T1);
                Assert.True(r.T2 <= r.T3, $"probe {r.Sequence}: t2 {r.T2} after t3 {r.T3}");
            }
        );
        Assert.DoesNotContain(host.Log.Texts(), l => l.Contains(" close ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(HelloRule.RepeatedRequestGetsBusy)]
    [InlineData(HelloRule.OtherConnectionGetsBusy)]
    [InlineData(HelloRule.OutOfBoundsGetsBusy2)]
    [InlineData(HelloRule.UnavailableGetsBusy3)]
    [InlineData(HelloRule.UnsupportedGetsBusy2)]
    [InlineData(HelloRule.ThrowingStartGetsBusy3)]
    public void HelloRules(HelloRule rule)
    {
        var fakes = new List<FakeMediaLink>();
        Func<IMediaLink> links = rule switch
        {
            HelloRule.UnavailableGetsBusy3 => Track(fakes, MediaStartStatus.Unavailable),
            HelloRule.UnsupportedGetsBusy2 => Track(fakes, MediaStartStatus.Unsupported),
            HelloRule.ThrowingStartGetsBusy3 => FirstThrows(atFrame: null),
            _ => HostHarness.Simulated(),
        };
        using var host = new HostHarness(links);
        using var a = host.Client(ClientA);

        switch (rule)
        {
            case HelloRule.RepeatedRequestGetsBusy:
                // The control stream delivers a request once, so a second one on the connection that streams is a
                // new request, and the host has its one stream.
                a.Hello(Long);
                a.WaitFor(r => r.Kind == RecordKind.StreamAccept, Generous);
                a.Hello(Long);
                Assert.Equal(BusyReason.Busy, a.WaitFor(r => r.Kind == RecordKind.StreamBusy, Generous).Busy);
                host.Log.WaitLine(l => l == "busy 1 peer 10.0.0.2:40000", Generous);
                Assert.Equal(1, a.Count(RecordKind.StreamAccept));
                Assert.Single(host.Log.Texts(), IsSessionOpen);
                Assert.Equal(1, host.LinksCreated);
                break;

            case HelloRule.OtherConnectionGetsBusy:
            {
                using var b = host.Client(ClientB);
                a.Hello(Long);
                a.WaitFor(r => r.Kind == RecordKind.StreamAccept, Generous);
                b.Hello(Long);
                Assert.Equal(BusyReason.Busy, b.WaitFor(r => r.Kind == RecordKind.StreamBusy, Generous).Busy);
                host.Log.WaitLine(l => l == "busy 1 peer 10.0.0.3:40000", Generous);
                Assert.Single(host.Log.Texts(), IsSessionOpen);
                Assert.Equal(0, b.Count(RecordKind.StreamAccept));
                Assert.Equal(1, a.Count(RecordKind.StreamAccept));
                break;
            }

            case HelloRule.OutOfBoundsGetsBusy2:
                a.Hello(new StreamParameters(30, 60, 7681, 64, 8000, 8000));
                Assert.Equal(BusyReason.OutOfRange, a.WaitFor(r => r.Kind == RecordKind.StreamBusy, Generous).Busy);
                host.Log.WaitLine(l => l == "busy 2 peer 10.0.0.2:40000", Generous);
                Assert.Equal(0, host.LinksCreated);
                Assert.DoesNotContain(host.Log.Texts(), IsSessionOpen);
                break;

            case HelloRule.UnavailableGetsBusy3:
                a.Hello(Short);
                Assert.Equal(BusyReason.CaptureUnavailable, a.WaitFor(r => r.Kind == RecordKind.StreamBusy, Generous).Busy);
                host.Log.WaitLine(l => l == "busy 3 peer 10.0.0.2:40000", Generous);
                Assert.True(Assert.Single(fakes).Disposed);
                Assert.Equal(0, a.Count(RecordKind.StreamAccept));
                break;

            case HelloRule.UnsupportedGetsBusy2:
                a.Hello(Short);
                Assert.Equal(BusyReason.OutOfRange, a.WaitFor(r => r.Kind == RecordKind.StreamBusy, Generous).Busy);
                host.Log.WaitLine(l => l == "busy 2 peer 10.0.0.2:40000", Generous);
                Assert.True(Assert.Single(fakes).Disposed);
                break;

            case HelloRule.ThrowingStartGetsBusy3:
            {
                a.Hello(Short);
                Assert.Equal(BusyReason.CaptureUnavailable, a.WaitFor(r => r.Kind == RecordKind.StreamBusy, Generous).Busy);
                host.Log.WaitLine(l => l == "busy 3 peer 10.0.0.2:40000", Generous);
                Assert.Single(host.Log.Texts(), IsScriptedFailure);

                a.Hello(Short);
                a.WaitFor(r => r.Kind == RecordKind.StreamAccept, Generous);
                break;
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(rule), rule, null);
        }
    }

    [Theory]
    [InlineData(EndingRule.FiveEndsDropped)]
    [InlineData(EndingRule.NoBye)]
    [InlineData(EndingRule.ClientLost)]
    [InlineData(EndingRule.OtherConnectionIsIgnored)]
    [InlineData(EndingRule.KeepalivesKeepStreamOpen)]
    [InlineData(EndingRule.StopMidStream)]
    [InlineData(EndingRule.WorkerDeviceLost)]
    [InlineData(EndingRule.WorkerCaptureStalled)]
    [InlineData(EndingRule.WorkerFailed)]
    public void EndingRules(EndingRule rule)
    {
        Func<IMediaLink> links = rule switch
        {
            EndingRule.WorkerDeviceLost => () => new FakeMediaLink(publish: 5, end: EndReason.DeviceLost),
            EndingRule.WorkerCaptureStalled => () => new FakeMediaLink(publish: 5, end: EndReason.CaptureStalled),
            EndingRule.WorkerFailed => FirstThrows(atFrame: 5),
            _ => HostHarness.Simulated(),
        };
        using var host = new HostHarness(links);

        switch (rule)
        {
            case EndingRule.FiveEndsDropped:
            {
                int dropped = 0;
                // The keepalives hold the connection open while the control stream resends the StreamEnd.
                using var a = host.Client(ClientA, keepalive: true);
                host.Network.Drop(
                    HostHarness.HostAddress,
                    ClientA,
                    (d, _) => a.CarriesEnd(d) && Interlocked.Increment(ref dropped) <= 5
                );
                a.Hello(Short);
                Assert.EndsWith("end bye worker done", CloseLine(host).Text, StringComparison.Ordinal);
                Assert.True(a.Count(RecordKind.StreamEnd) >= 1);
                Assert.Equal(6, Volatile.Read(ref dropped));
                break;
            }

            case EndingRule.NoBye:
            {
                using var a = host.Client(ClientA, autoBye: false);
                a.Hello(Short);
                Received first = a.WaitFor(r => r.Kind == RecordKind.StreamEnd, Generous);
                TimedLine close = CloseLine(host);
                Assert.EndsWith("end no-bye worker done", close.Text, StringComparison.Ordinal);
                Assert.InRange(Seconds(first.At, close.At), 2.0, 3.0);
                // The control stream delivers the one StreamEnd record once.
                Assert.Equal(1, a.Count(RecordKind.StreamEnd));
                break;
            }

            case EndingRule.ClientLost:
            {
                using var a = host.Client(ClientA);
                a.Hello(Long);
                TimedLine close = CloseLine(host);
                Assert.EndsWith("end client-lost worker stopped", close.Text, StringComparison.Ordinal);
                // The client's last datagram is its ack of the StreamAccept.
                Assert.InRange(Seconds(a.LastSent, close.At), 3.0, 4.0);

                using var b = host.Client(ClientB);
                b.Hello(Short);
                b.WaitFor(r => r.Kind == RecordKind.StreamAccept, Generous);
                break;
            }

            case EndingRule.OtherConnectionIsIgnored:
            {
                // B is another connection: its Bye must not close A's session, nor its keepalives keep it open.
                using var a = host.Client(ClientA);
                using var b = host.Client(ClientB, keepalive: true);
                a.Hello(Long);
                a.WaitFor(r => r.Kind == RecordKind.StreamAccept, Generous);
                b.Bye();
                // B's connection closes on its Bye; the line awaited is A's session's.
                string session = $"session {a.Id:x8} close ";
                TimedLine close = host.Log.WaitLine(
                    l => l.StartsWith(session, StringComparison.Ordinal),
                    TimeSpan.FromSeconds(20)
                );
                Assert.EndsWith("end client-lost worker stopped", close.Text, StringComparison.Ordinal);
                Assert.InRange(Seconds(a.LastSent, close.At), 3.0, 4.0);
                break;
            }

            case EndingRule.KeepalivesKeepStreamOpen:
            {
                using var a = host.Client(ClientA, keepalive: true);
                a.Hello(Long);
                Received end = a.WaitFor(r => r.Kind == RecordKind.StreamEnd, TimeSpan.FromSeconds(20));
                Assert.Equal(EndReason.Done, end.End);
                TimedLine close = CloseLine(host);
                // WaitFrame skips frames a starved worker collects late (walking skeleton spec, section 8), so
                // the floor is A1's 90% rather than every requested frame.
                Assert.InRange(Counter(close, "frames"), 540, 600);
                Assert.EndsWith("end bye worker done", close.Text, StringComparison.Ordinal);
                break;
            }

            case EndingRule.StopMidStream:
            {
                using var a = host.Client(ClientA, keepalive: true);
                a.Hello(Long);
                var streaming = Stopwatch.StartNew();
                while (a.CompleteFrames().Count < 5 && streaming.Elapsed < Generous)
                {
                    Thread.Sleep(5);
                }

                Assert.True(a.CompleteFrames().Count >= 5, "the stream did not start");

                var watch = Stopwatch.StartNew();
                Assert.True(host.Stop(TimeSpan.FromSeconds(1)), "Run did not return within 1 s");
                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"Run returned after {watch.Elapsed}");

                Received end = a.WaitFor(r => r.Kind == RecordKind.StreamEnd, Generous);
                Assert.Equal(EndReason.Stopped, end.End);
                Assert.Contains(" end stopped ", CloseLine(host).Text, StringComparison.Ordinal);
                Thread.Sleep(300);
                Assert.Equal(1, a.Count(RecordKind.StreamEnd));
                break;
            }

            case EndingRule.WorkerDeviceLost:
            case EndingRule.WorkerCaptureStalled:
            {
                EndReason reason = rule == EndingRule.WorkerDeviceLost ? EndReason.DeviceLost : EndReason.CaptureStalled;
                using var a = host.Client(ClientA, keepalive: true);
                a.Hello(Short);
                Assert.Equal(reason, a.WaitFor(r => r.Kind == RecordKind.StreamEnd, Generous).End);
                TimedLine close = CloseLine(host);
                Assert.EndsWith($"end bye worker {reason.Identifier()}", close.Text, StringComparison.Ordinal);
                List<string> lines = host.Log.Texts();
                int worker = lines.IndexOf($"worker {reason.Identifier()}");
                Assert.InRange(worker, 0, lines.IndexOf(close.Text) - 1);
                break;
            }

            case EndingRule.WorkerFailed:
            {
                using var a = host.Client(ClientA, keepalive: true);
                a.Hello(Short);
                Assert.Equal(EndReason.Failed, a.WaitFor(r => r.Kind == RecordKind.StreamEnd, Generous).End);
                Assert.EndsWith("end bye worker failed", CloseLine(host).Text, StringComparison.Ordinal);
                Assert.Single(host.Log.Texts(), IsScriptedFailure);

                using var b = host.Client(ClientB, keepalive: true);
                b.Hello(Short);
                Assert.Equal(EndReason.Done, b.WaitFor(r => r.Kind == RecordKind.StreamEnd, Generous).End);
                break;
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(rule), rule, null);
        }
    }

    [Fact]
    public void RejectionsAreCounted()
    {
        using var host = new HostHarness(HostHarness.Simulated());
        using var a = host.Client(ClientA, autoBye: false, keepalive: true);
        a.Hello(Long);
        a.WaitFor(r => r.Kind == RecordKind.StreamAccept, Generous);

        // A Keepalive one byte too long, and a Timing, which only the host sends.
        var datagram = new byte[MediaLimits.MaxPlaintext];
        int n = MediaWriter.WriteKeepalive(datagram);
        a.SendRaw(datagram.AsSpan(0, n + 1));
        a.SendRaw(datagram.AsSpan(0, MediaWriter.WriteTiming(datagram, 3, TimingOutcome.Sent, 1, 2, 3)));
        a.Bye();

        TimedLine close = CloseLine(host);
        Assert.Contains(" rejected 2 end bye ", close.Text, StringComparison.Ordinal);
        Assert.Equal(["rejected length 1", "rejected type 1"], LinesAfter(host, close).Order());

        using var b = host.Client(ClientB);
        n = MediaWriter.WriteProbe(datagram, 1, 1);
        b.SendRaw(datagram.AsSpan(0, n - 1));
        b.Hello(Short);
        string session = $"session {b.Id:x8} close";
        TimedLine second = host.Log.WaitLine(l => l.StartsWith(session, StringComparison.Ordinal), Generous);
        Assert.Contains(" rejected 1 end bye ", second.Text, StringComparison.Ordinal);
        Assert.Equal("rejected length 1", Assert.Single(LinesAfter(host, second)));
    }

    [Theory]
    [InlineData(MediaType.Media, 20)]
    [InlineData(MediaType.Control, 2)]
    public void SendFailureClosesTheSessionAndLeavesRun(MediaType failOn, int nth)
    {
        var fakes = new List<FakeMediaLink>();
        var network = new SimulatedDatagramNetwork();
        var failing = new FailingSocket(network.Open(HostHarness.HostAddress), failOn, nth);
        using var host = new HostHarness(Track(fakes, MediaStartStatus.Ok, publish: 30), failing, network);
        using var a = host.Client(ClientA, keepalive: true);
        failing.Classify = a.TryPeek;
        a.Hello(Short);
        if (failOn == MediaType.Control)
        {
            // The host's second Control datagram answers this second request.
            a.WaitFor(r => r.Kind == RecordKind.StreamAccept, Generous);
            a.Hello(Short);
        }

        Assert.True(host.WaitEnded(Generous), "Run did not return");
        Assert.IsType<System.Net.Sockets.SocketException>(host.TakeRunFailure());
        Assert.Contains(" end stopped ", CloseLine(host).Text, StringComparison.Ordinal);
        FakeMediaLink link = Assert.Single(fakes);
        Assert.True(link.StopCalled);
        Assert.True(link.Disposed);
    }

    [Fact]
    public void SendFailureOutlivesAFailingClose()
    {
        var network = new SimulatedDatagramNetwork();
        var link = new FakeMediaLink(publish: 30, stopThrows: true);
        var failing = new FailingSocket(network.Open(HostHarness.HostAddress), MediaType.Media, 20);
        using var host = new HostHarness(() => link, failing, network);
        using var a = host.Client(ClientA, keepalive: true);
        failing.Classify = a.TryPeek;
        a.Hello(Short);

        Assert.True(host.WaitEnded(Generous), "Run did not return");
        Assert.IsType<System.Net.Sockets.SocketException>(host.TakeRunFailure());
        Assert.True(link.Disposed);
    }

    [Fact]
    public void RecreatedCountOverInProcessLink()
    {
        using var host = new HostHarness(HostHarness.Simulated(new ScreenFaults(LoseDeviceOnceAt: 10)));
        using var a = host.Client(ClientA);
        a.Hello(Short);

        TimedLine close = CloseLine(host);
        Assert.Contains(" recreated 1 ", close.Text, StringComparison.Ordinal);
        Assert.EndsWith("end bye worker done", close.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void SenderDoesNotAllocate()
    {
        var socket = UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0));
        SocketAddress hostAddress = socket.LocalAddress;
        using var host = new HostHarness(HostHarness.Simulated(), socket);
        using ScriptedClient client = host.Client(
            UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0)),
            hostAddress,
            autoBye: true,
            keepalive: true
        );

        client.Hello(new StreamParameters(1500, 120, 64, 64, 8000, 8000));
        var watch = Stopwatch.StartNew();
        while (host.Endpoint.SenderSteadyAllocatedBytes is null && watch.Elapsed < TimeSpan.FromSeconds(30))
        {
            Thread.Sleep(50);
        }

        Assert.Equal(0, host.Endpoint.SenderSteadyAllocatedBytes);
    }

    private static Func<IMediaLink> Track(List<FakeMediaLink> fakes, MediaStartStatus start, uint publish = 5) =>
        () =>
        {
            var fake = new FakeMediaLink(start, publish);
            lock (fakes)
            {
                fakes.Add(fake);
            }

            return fake;
        };

    // The first link's capture throws, in Start or when it is asked for frame `atFrame`; the later ones work.
    private static Func<IMediaLink> FirstThrows(int? atFrame)
    {
        int made = 0;
        return () =>
        {
            if (made++ > 0)
            {
                return HostHarness.Simulated()();
            }

            var screen = new SimulatedScreen(SystemClock.Instance);
            return new InProcessWorkerLink(
                () => new ThrowingCapture(new SimulatedCapture(screen), atFrame),
                () => new SimulatedEncoder(screen.Clock, TimeSpan.Zero),
                screen.Clock
            );
        };
    }

    private static bool IsScriptedFailure(string line) =>
        line.StartsWith("worker failed System.InvalidOperationException: scripted capture failure ", StringComparison.Ordinal);

    private static TimedLine CloseLine(HostHarness host) =>
        host.Log.WaitLine(l => l.Contains(" close ", StringComparison.Ordinal), TimeSpan.FromSeconds(20));

    private static List<string> LinesAfter(HostHarness host, TimedLine line)
    {
        List<string> lines = host.Log.Texts();
        return [.. lines.Skip(lines.IndexOf(line.Text) + 1).TakeWhile(l => l.StartsWith("rejected ", StringComparison.Ordinal))];
    }

    // Connections log open lines too; these suites count sessions.
    private static bool IsSessionOpen(string line) =>
        line.StartsWith("session ", StringComparison.Ordinal) && line.Contains(" open ", StringComparison.Ordinal);

    private static double Seconds(long from, long to) => (double)(to - from) / Stopwatch.Frequency;

    // The close line's "<name> <value>" counter, such as frames or encodeFailed.
    private static long Counter(TimedLine close, string name)
    {
        string[] words = close.Text.Split(' ');
        int at = Array.IndexOf(words, name);
        Assert.True(at >= 0 && at + 1 < words.Length, $"no {name} in {close.Text}");
        return long.Parse(words[at + 1], System.Globalization.CultureInfo.InvariantCulture);
    }

    private sealed class ThrowingCapture(IFrameCapture inner, int? atFrame) : IFrameCapture
    {
        private int _asked;

        public CaptureCapabilities Capabilities => inner.Capabilities;

        public CaptureStatus Start(CaptureFormat format) => atFrame is null ? throw Scripted() : inner.Start(format);

        public CaptureStatus WaitFrame(TimeSpan timeout, CancellationToken stop, out CapturedFrame frame) =>
            _asked++ == atFrame ? throw Scripted() : inner.WaitFrame(timeout, stop, out frame);

        public void Release(in CapturedFrame frame) => inner.Release(frame);

        public void Stop() => inner.Stop();

        public void Dispose() => inner.Dispose();

        private static InvalidOperationException Scripted() => new("scripted capture failure");
    }
}

internal readonly record struct TimedLine(string Text, long At);

internal sealed record TimingSeen(
    uint Frame,
    TimingOutcome Outcome,
    long CaptureNs,
    long EncodedNs,
    long SentNs,
    bool AfterLastPacket
);

internal sealed record ReplySeen(uint Sequence, long T1, long T2, long T3);

internal sealed record Received(
    RecordKind Kind,
    StreamParameters Parameters,
    BusyReason Busy,
    EndReason End,
    uint FramesSent,
    uint EncodeFailures,
    long At
);

internal sealed class LogWriter : TextWriter
{
    private readonly Lock _gate = new();
    private readonly StringBuilder _partial = new();
    private readonly List<TimedLine> _lines = [];

    public override Encoding Encoding => Encoding.UTF8;

    public override void Write(char value)
    {
        lock (_gate)
        {
            if (value == '\n')
            {
                _lines.Add(new TimedLine(_partial.ToString().TrimEnd('\r'), Stopwatch.GetTimestamp()));
                _partial.Clear();
            }
            else
            {
                _partial.Append(value);
            }
        }
    }

    public override void Write(string? value)
    {
        foreach (char c in value ?? string.Empty)
        {
            Write(c);
        }
    }

    public List<string> Texts()
    {
        lock (_gate)
        {
            return [.. _lines.Select(l => l.Text)];
        }
    }

    public TimedLine WaitLine(Func<string, bool> match, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            lock (_gate)
            {
                foreach (TimedLine line in _lines)
                {
                    if (match(line.Text))
                    {
                        return line;
                    }
                }
            }

            if (watch.Elapsed > timeout)
            {
                Assert.Fail("no matching log line in:\n" + string.Join('\n', Texts()));
            }

            Thread.Sleep(5);
        }
    }
}

internal sealed class HostHarness : IDisposable
{
    public static readonly IPEndPoint HostAddress = new(IPAddress.Parse("10.0.0.1"), 7000);

    private readonly CancellationTokenSource _stop = new();
    private readonly Thread _thread;
    private int _linksCreated;
    private int _clients;
    private Exception? _runFailure;

    public HostHarness(
        Func<IMediaLink> links,
        IDatagramSocket? socket = null,
        SimulatedDatagramNetwork? network = null,
        HostSecurity? security = null,
        IMonotonicClock? clock = null
    )
    {
        Network = network ?? new SimulatedDatagramNetwork();
        Security = security ?? SecureHost.Security();
        Endpoint = new HostEndpoint(
            socket ?? Network.Open(HostAddress),
            () =>
            {
                Interlocked.Increment(ref _linksCreated);
                return links();
            },
            clock ?? SystemClock.Instance,
            Log,
            Security
        );
        _thread = new Thread(() =>
        {
            try
            {
                Endpoint.Run(_stop.Token);
            }
#pragma warning disable CA1031 // Recorded for the test to assert on.
            catch (Exception e)
#pragma warning restore CA1031
            {
                Volatile.Write(ref _runFailure, e);
            }
        })
        {
            IsBackground = true,
        };
        _thread.Start();
    }

    public SimulatedDatagramNetwork Network { get; }

    // Clients from Client connect only when this holds their keys, as SecureHost.Security's list does.
    public HostSecurity Security { get; }

    // Taking the failure marks it as expected; Dispose fails the test on any failure left untaken.
    public Exception? TakeRunFailure() => Interlocked.Exchange(ref _runFailure, null);

    public LogWriter Log { get; } = new();

    public HostEndpoint Endpoint { get; }

    public int LinksCreated => Volatile.Read(ref _linksCreated);

    public static Func<IMediaLink> Simulated(ScreenFaults? faults = null) =>
        () =>
        {
            var screen = new SimulatedScreen(SystemClock.Instance, faults);
            return new InProcessWorkerLink(
                () => new SimulatedCapture(screen),
                () => new SimulatedEncoder(screen.Clock, TimeSpan.Zero),
                screen.Clock
            );
        };

    public ScriptedClient Client(IPEndPoint address, bool autoBye = true, bool keepalive = false) =>
        Client(Network.Open(address), HostAddress.Serialize(), autoBye, keepalive);

    public ScriptedClient Client(IDatagramSocket socket, SocketAddress host, bool autoBye = true, bool keepalive = false)
    {
        string peer = SecureHost.PeerText(socket.LocalAddress);
        return new ScriptedClient(
            socket,
            host,
            autoBye,
            keepalive,
            Security.Key.PublicKey,
            SecureHost.ClientKey(_clients++),
            id => SecureHost.Closed(Log.Texts(), id, peer)
        );
    }

    public bool WaitEnded(TimeSpan within) => _thread.Join(within);

    public bool Stop(TimeSpan within)
    {
        _stop.Cancel();
        return _thread.Join(within);
    }

    public void Dispose()
    {
        bool stopped = Stop(TimeSpan.FromSeconds(10));
        _stop.Dispose();
        Log.Dispose();
        Assert.True(stopped, "Run did not return within 10 s of the stop");
        Assert.Null(Volatile.Read(ref _runFailure));
    }
}

// A client scripted from the media format's writers and cores over a real handshake: it connects through
// SecureRawClient with a paired key on its first send from the test, and again once the host has closed that
// connection; it seals what it sends, opens what the host sends, acknowledges the control stream, assembles frames,
// records what arrives and optionally answers each StreamEnd with a Bye. With keepalive it is a client that plays the
// stream: it reports arrivals in Feedback and sends a Keepalive every 500 ms. Without, it sends nothing of its own, so
// that a test decides when the host last heard from it; the host then takes its packets for lost and lowers its rate.
internal sealed class ScriptedClient : IDisposable
{
    private static readonly TimeSpan HandshakeWithin = TimeSpan.FromSeconds(10);

    private readonly IDatagramSocket _socket;
    private readonly SocketAddress _host;
    private readonly ReadOnlyMemory<byte> _hostKey;
    private readonly IDeviceKey _key;
    private readonly Func<uint, bool> _closed;
    private readonly bool _autoBye;
    private readonly bool _keepalive;
    private readonly Lock _gate = new();
    private readonly Lock _crypto = new();
    private readonly List<Received> _received = [];
    private readonly Dictionary<uint, int> _packets = [];
    private readonly Dictionary<uint, byte[]> _frames = [];
    private readonly List<TimingSeen> _timings = [];
    private readonly List<ReplySeen> _replies = [];
    private readonly Dictionary<string, byte[]> _peeked = [];
    private readonly byte[] _record = new byte[MediaLimits.MaxPlaintext];
    private readonly byte[] _control = new byte[MediaLimits.MaxPlaintext];
    private readonly FeedbackBuilder _feedback = new(Stopwatch.Frequency);
    private readonly Thread _receiver;
    private SecureRawClient? _raw;
    private FrameAssembler? _assembler;
    private byte[]? _hostHello;
    private volatile bool _handshaking;
    private volatile bool _disposed;
    private int _maxPacketLength;
    private long _lastSent;

    // closed tells, from the host's log, whether the host has closed the connection with this id.
    public ScriptedClient(
        IDatagramSocket socket,
        SocketAddress host,
        bool autoBye,
        bool keepalive,
        ReadOnlyMemory<byte> hostKey,
        IDeviceKey key,
        Func<uint, bool> closed
    )
    {
        _socket = socket;
        _host = host;
        _hostKey = hostKey;
        _key = key;
        _closed = closed;
        _autoBye = autoBye;
        _keepalive = keepalive;
        _receiver = new Thread(Receive) { IsBackground = true };
        _receiver.Start();
    }

    // The id of this client's connection, which the host prints as its session's id.
    public uint Id
    {
        get
        {
            lock (_crypto)
            {
                return _raw?.ConnectionId ?? throw new InvalidOperationException("the client has not connected");
            }
        }
    }

    public long LastSent => Volatile.Read(ref _lastSent);

    // The longest Media plaintext received.
    public int MaxPacketLength
    {
        get
        {
            lock (_gate)
            {
                return _maxPacketLength;
            }
        }
    }

    // Every Media packet received, of any frame.
    public int Packets
    {
        get
        {
            lock (_gate)
            {
                return _packets.Values.Sum();
            }
        }
    }

    public void Hello(StreamParameters parameters)
    {
        lock (_gate)
        {
            _assembler ??= new FrameAssembler(
                new ReedSolomon(),
                4 * (int)(parameters.MaxBitrateKbps * 125 / parameters.FramesPerSecond),
                Stopwatch.Frequency
            );
        }

        var record = new byte[MediaLimits.MaxPlaintext];
        int length = MediaWriter.WriteRecord(record, RecordKind.StreamRequest, parameters);
        SendRecord(RecordKind.StreamRequest, record.AsSpan(3, length - 3));
    }

    public void Bye() => SendRecord(RecordKind.Bye, default);

    public void Probe(uint sequence, long t1)
    {
        var datagram = new byte[MediaLimits.MaxPlaintext];
        SendRaw(datagram.AsSpan(0, MediaWriter.WriteProbe(datagram, sequence, t1)));
    }

    // Seals plaintext on this client's connection, connecting first when it has none or the host closed it.
    public void SendRaw(ReadOnlySpan<byte> plaintext)
    {
        Connected();
        SendIfConnected(plaintext);
    }

    // The type of a datagram the host sends to this client, read by opening it under the connection's keys; the
    // receive thread takes the plaintext from here, since the record layer opens each datagram only once.
    public bool TryPeek(ReadOnlySpan<byte> datagram, out MediaType type)
    {
        type = default;
        if (
            !Peek(datagram, out byte[]? plaintext)
            || MediaParser.Parse(plaintext, out MediaMessage message) != MediaRejection.None
        )
        {
            return false;
        }

        type = message.Type;
        return true;
    }

    // True for a Control datagram the host sends to this client that carries a StreamEnd record.
    public bool CarriesEnd(ReadOnlySpan<byte> datagram)
    {
        if (
            !Peek(datagram, out byte[]? plaintext)
            || MediaParser.Parse(plaintext, out MediaMessage message) != MediaRejection.None
            || message.Type != MediaType.Control
        )
        {
            return false;
        }

        var reader = new RecordReader(message.Records);
        while (reader.Next(out ControlRecord record, out bool done) == MediaRejection.None && !done)
        {
            if (record.Kind == RecordKind.StreamEnd)
            {
                return true;
            }
        }

        return false;
    }

    public int Count(RecordKind kind)
    {
        lock (_gate)
        {
            return _received.Count(r => r.Kind == kind);
        }
    }

    public Dictionary<uint, int> PacketsPerFrame()
    {
        lock (_gate)
        {
            return new Dictionary<uint, int>(_packets);
        }
    }

    public List<TimingSeen> Timings()
    {
        lock (_gate)
        {
            return [.. _timings];
        }
    }

    public List<ReplySeen> Replies()
    {
        lock (_gate)
        {
            return [.. _replies];
        }
    }

    // Each frame the assembler completed, as the encoder wrote it.
    public Dictionary<uint, byte[]> CompleteFrames()
    {
        lock (_gate)
        {
            return new Dictionary<uint, byte[]>(_frames);
        }
    }

    public Received WaitFor(Func<Received, bool> match, TimeSpan timeout, int nth = 1)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            lock (_gate)
            {
                Received[] found = [.. _received.Where(match)];
                if (found.Length >= nth)
                {
                    return found[nth - 1];
                }
            }

            if (watch.Elapsed > timeout)
            {
                Assert.Fail("the client did not receive the expected record");
            }

            Thread.Sleep(5);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _receiver.Join();
        _raw?.Dispose();
        _socket.Dispose();
    }

    private void SendRecord(RecordKind kind, ReadOnlySpan<byte> body)
    {
        Connected();
        lock (_crypto)
        {
            Assert.True(_raw!.Control.Enqueue(kind, body), "64 control datagrams are unacknowledged");
        }

        PumpControl();
    }

    private void Connected()
    {
        lock (_crypto)
        {
            if (_raw is not null && !_closed(_raw.ConnectionId))
            {
                return;
            }
        }

        Connect();
    }

    // Runs a handshake on the test's thread; the receive thread hands over the HostHello.
    private void Connect()
    {
        var raw = new SecureRawClient(_socket, _host, _hostKey, _key, ownsSocket: false);
        Volatile.Write(ref _hostHello, null);
        _handshaking = true;
        raw.SendClientHello();
        var watch = Stopwatch.StartNew();
        byte[]? hostHello;
        while ((hostHello = Volatile.Read(ref _hostHello)) is null)
        {
            Assert.True(watch.Elapsed < HandshakeWithin, "the host sent no HostHello");
            Thread.Sleep(1);
        }

        _handshaking = false;
        Assert.Equal(HostHelloResult.Accepted, raw.Finish(hostHello));
        lock (_crypto)
        {
            _raw?.Dispose();
            _raw = raw;
        }
    }

    // Seals on the connection the test opened, and never connects. The datagram leaves outside the lock: the network
    // runs a drop rule, which may peek under the lock, while it holds its own.
    private void SendIfConnected(ReadOnlySpan<byte> plaintext)
    {
        byte[] datagram;
        lock (_crypto)
        {
            if (_raw is null)
            {
                return;
            }

            datagram = _raw.Seal(plaintext);
        }

        _socket.Send(datagram, _host);
        Volatile.Write(ref _lastSent, Stopwatch.GetTimestamp());
    }

    // The control stream's new records, acks and resends that are due; the time of the last one is LastSent.
    private void PumpControl()
    {
        while (true)
        {
            byte[] datagram;
            lock (_crypto)
            {
                if (_raw is null || !_raw.Control.TryWrite(Stopwatch.GetTimestamp(), _control, out int length))
                {
                    return;
                }

                datagram = _raw.Seal(_control.AsSpan(0, length));
            }

            _socket.Send(datagram, _host);
            Volatile.Write(ref _lastSent, Stopwatch.GetTimestamp());
        }
    }

    private bool Peek(ReadOnlySpan<byte> datagram, [NotNullWhen(true)] out byte[]? plaintext)
    {
        lock (_crypto)
        {
            var opened = new byte[SecureLimits.MaxDatagram];
            if (_raw is null || _raw.Open(datagram, opened, out int length) != OpenStatus.Opened)
            {
                plaintext = null;
                return false;
            }

            plaintext = opened[..length];
            _peeked[Convert.ToHexString(datagram)] = plaintext;
            return true;
        }
    }

    private bool TryOpen(ReadOnlySpan<byte> datagram, Span<byte> plaintext, out int length)
    {
        lock (_crypto)
        {
            if (_peeked.Count > 0 && _peeked.Remove(Convert.ToHexString(datagram), out byte[]? peeked))
            {
                peeked.CopyTo(plaintext);
                length = peeked.Length;
                return true;
            }

            length = 0;
            return _raw is not null && _raw.Open(datagram, plaintext, out length) == OpenStatus.Opened;
        }
    }

    private void Receive()
    {
        var buffer = new byte[SecureLimits.MaxDatagram * 2];
        var plaintext = new byte[SecureLimits.MaxDatagram * 2];
        var from = new SocketAddress(_host.Family);
        var keepalive = new byte[MediaLimits.MaxPlaintext];
        var report = new byte[MediaLimits.MaxPlaintext];
        uint? newest = null;
        long lastKeepalive = Stopwatch.GetTimestamp();
        while (!_disposed)
        {
            if (_keepalive && Stopwatch.GetElapsedTime(lastKeepalive) >= TimeSpan.FromMilliseconds(500))
            {
                SendIfConnected(keepalive.AsSpan(0, MediaWriter.WriteKeepalive(keepalive)));
                lastKeepalive = Stopwatch.GetTimestamp();
            }

            PumpControl();
            while (_keepalive && _feedback.TryWrite(Stopwatch.GetTimestamp(), report, out int reported))
            {
                SendIfConnected(report.AsSpan(0, reported));
            }

            if (!_socket.TryReceive(buffer, from, TimeSpan.FromMilliseconds(5), out int received))
            {
                continue;
            }

            ReadOnlySpan<byte> datagram = buffer.AsSpan(0, received);
            if (
                _handshaking
                && SecureParser.Parse(datagram, out SecureMessage secure) == SecureRejection.None
                && secure.Type == SecureType.HostHello
            )
            {
                Volatile.Write(ref _hostHello, datagram.ToArray());
                continue;
            }

            if (
                !TryOpen(datagram, plaintext, out int length)
                || MediaParser.Parse(plaintext.AsSpan(0, length), out MediaMessage message) != MediaRejection.None
            )
            {
                continue;
            }

            long now = Stopwatch.GetTimestamp();
            ulong number = BinaryPrimitives.ReadUInt64BigEndian(datagram[(SecureLimits.SealedHeaderBytes - sizeof(ulong))..]);
            if (_keepalive)
            {
                _feedback.Arrived(number, now);
            }

            switch (message.Type)
            {
                case MediaType.Media:
                    lock (_gate)
                    {
                        _packets[message.Frame] = _packets.GetValueOrDefault(message.Frame) + 1;
                        _maxPacketLength = Math.Max(_maxPacketLength, length);
                        _assembler!.Add(message, number, now);
                        while (_assembler.TryTakeComplete(out AssembledFrame frame))
                        {
                            _frames[frame.Frame] = frame.Bytes.ToArray();
                            newest = frame.Frame;
                            _assembler.Release(frame.Frame);
                        }

                        _feedback.SetLossTimer(_assembler.LossTimerTicks);
                        _feedback.SetNewestDecoded(newest);
                    }

                    break;

                case MediaType.Timing:
                    lock (_gate)
                    {
                        _assembler!.OnTiming(message.Frame, now);
                        _timings.Add(
                            new TimingSeen(
                                message.Frame,
                                message.Outcome,
                                message.CaptureNs,
                                message.EncodedNs,
                                message.SentNs,
                                _frames.ContainsKey(message.Frame)
                            )
                        );
                    }

                    break;

                case MediaType.ProbeReply:
                    lock (_gate)
                    {
                        _replies.Add(new ReplySeen(message.Sequence, message.T1, message.T2, message.T3));
                    }

                    break;

                case MediaType.Control:
                    Records(message, now);
                    break;

                default:
                    break;
            }
        }
    }

    // Gives a Control datagram to the control stream, which acknowledges it, and records each record it releases.
    private void Records(in MediaMessage message, long now)
    {
        bool ended = false;
        lock (_crypto)
        {
            if (_raw is null)
            {
                return;
            }

            _raw.Control.OnControl(message, now);
            while (_raw.Control.TryTakeRecord(_record, out _, out int length))
            {
                var reader = new RecordReader(_record.AsSpan(0, length));
                if (reader.Next(out ControlRecord record, out bool done) != MediaRejection.None || done)
                {
                    continue;
                }

                ended |= record.Kind == RecordKind.StreamEnd;
                lock (_gate)
                {
                    _received.Add(
                        new Received(
                            record.Kind,
                            record.Parameters,
                            record.Busy,
                            record.End,
                            record.FramesSent,
                            record.EncodeFailures,
                            Stopwatch.GetTimestamp()
                        )
                    );
                }
            }

            if (ended && _autoBye)
            {
                _raw.Control.Enqueue(RecordKind.Bye, default);
            }
        }

        PumpControl();
    }
}

// A host with a key and a paired list holding every client key below, so that the M1 suites' scripted clients run
// over a real handshake with simulated keys (spec section 12).
internal static class SecureHost
{
    private const int ClientKeys = 8;

    private static readonly Lazy<IDeviceKey[]> Keys = new(() =>
        [
            .. Enumerable
                .Range(1, ClientKeys)
                .Select(seed =>
                {
                    new SimulatedKeyStore(seed).Open(out IDeviceKey? key);
                    return key!;
                }),
        ]
    );

    public static IDeviceKey ClientKey(int index) =>
        index < ClientKeys ? Keys.Value[index] : throw new InvalidOperationException($"no more than {ClientKeys} clients");

    public static HostSecurity Security()
    {
        new SimulatedKeyStore().Open(out IDeviceKey? key);
        var devices = new SimulatedPairedDevices();
        foreach (IDeviceKey client in Keys.Value)
        {
            devices.Put(new PairedEntry(client.Id, "client", client.PublicKey.ToArray(), DateTimeOffset.UnixEpoch, null));
        }

        return new HostSecurity(key!, DeviceName.FromText("host"), devices);
    }

    // True once the log shows the connection closed, or a session of its peer closed after the connection opened: the
    // host closes a connection with its session, writing the session's line first.
    public static bool Closed(IReadOnlyList<string> log, uint connectionId, string peer)
    {
        string connection = $"connection {connectionId:x8} ";
        bool opened = false;
        foreach (string line in log)
        {
            if (line.StartsWith(connection + "open ", StringComparison.Ordinal))
            {
                opened = true;
            }
            else if (
                opened
                && (
                    line.StartsWith(connection + "close ", StringComparison.Ordinal)
                    || (
                        line.StartsWith("session ", StringComparison.Ordinal)
                        && line.Contains($" close peer {peer} ", StringComparison.Ordinal)
                    )
                )
            )
            {
                return true;
            }
        }

        return false;
    }

    public static string PeerText(SocketAddress address) => new IPEndPoint(IPAddress.Any, 0).Create(address).ToString()!;
}
