using System.Diagnostics;
using System.Net;
using System.Text;
using Doment.Core;
using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Core.Timing;
using Doment.Core.Transport;
using Doment.Protocol.Media;
using Doment.Protocol.Secure;
using Doment.Protocol.Skeleton;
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
    RepeatedHelloGetsAcceptAgain,
    OtherIdGetsBusy,
    SameIdOtherAddressGetsBusy,
    OutOfBoundsGetsBusy2,
    UnavailableGetsBusy3,
    UnsupportedGetsBusy2,
    ClosedIdIsIgnored,
}

public enum EndingRule
{
    FiveEndsDropped,
    NoBye,
    ClientLost,
    SameIdOtherAddressIsIgnored,
    KeepalivesKeepStreamOpen,
    StopMidStream,
    WorkerDeviceLost,
    WorkerCaptureStalled,
}

[Collection(HostGroup.Name)]
public sealed class HostEndpointTests
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(10);
    private static readonly IPEndPoint ClientA = new(IPAddress.Parse("10.0.0.2"), 40000);
    private static readonly IPEndPoint ClientB = new(IPAddress.Parse("10.0.0.3"), 40000);
    private static readonly StreamParameters Short = new(30, 60, 64, 64);
    private static readonly StreamParameters Long = new(600, 60, 64, 64);

    [Fact]
    public void OpensStreamsAndCloses()
    {
        using var host = new HostHarness(HostHarness.Simulated());
        using var client = host.Client(ClientA, 0x0a0b0c0d);

        client.Hello(Short);

        Received end = client.WaitFor(r => r.Type == MessageType.End, Generous);
        TimedLine close = host.Log.WaitLine(l => l.Contains(" close ", StringComparison.Ordinal), Generous);
        // WaitFrame skips frames a starved worker collects late (walking skeleton spec, section 8): the floor is
        // A1's 90%, and every frame sent arrives.
        uint sent = end.FramesSent;
        Assert.InRange(sent, 27u, 30u);
        Assert.Equal(
            $"session 0a0b0c0d close peer 10.0.0.2:40000 frames {sent} ringDrops 0 encodeFailed 0 recreated 0 rejected 0 end bye worker done",
            close.Text
        );
        Assert.Contains("session 0a0b0c0d open peer 10.0.0.2:40000 64x64 fps 60 frames 30", host.Log.Texts());
        Assert.Equal(1, client.Count(MessageType.Accept));
        Assert.Equal(EndReason.Done, end.End);
        Dictionary<uint, int> fragments = client.FragmentsPerFrame();
        Assert.Equal((int)sent, fragments.Count);
        Assert.All(fragments.Keys, n => Assert.InRange(n, 0u, 29u));
        Assert.All(fragments.Values, count => Assert.Equal(14, count));
        Assert.InRange(client.MaxFragmentLength, 1, SkeletonLimits.MaxDatagram);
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
        using var client = host.Client(ClientA, 0x0a0b0c0d, keepalive: true);

        client.Hello(new StreamParameters(frames, 60, 64, 64));

        Received end = client.WaitFor(r => r.Type == MessageType.End, TimeSpan.FromSeconds(20));
        TimedLine close = host.Log.WaitLine(l => l.Contains(" close ", StringComparison.Ordinal), Generous);
        Dictionary<uint, byte[]> received = client.CompleteFrames();
        Assert.NotEmpty(received);
        Assert.All(received, f => Assert.True(SyntheticPattern.Verify(f.Key, 64, 64, f.Value), $"frame {f.Key}"));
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
        using var client = host.Client(ClientA, 0x0a0b0c0d);

        client.Hello(Short);

        client.WaitFor(r => r.Type == MessageType.End, Generous);
        List<TimingSeen> timings = client.Timings();
        Assert.Equal(Enumerable.Range(0, 30).Select(n => (uint)n), timings.Select(t => t.Frame));
        long frequency = SystemClock.Instance.Frequency;
        foreach (TimingSeen timing in timings)
        {
            Assert.True(timing.AfterLastFragment, $"frame {timing.Frame}'s Timing came before its last fragment");
            Assert.Equal((ulong)Nanoseconds.FromTicks(FakeMediaLink.CaptureTicksOf(timing.Frame), frequency), timing.CaptureNs);
            Assert.Equal((ulong)Nanoseconds.FromTicks(FakeMediaLink.EncodedTicksOf(timing.Frame), frequency), timing.EncodedNs);
            Assert.True(timing.SentNs >= timing.EncodedNs, $"frame {timing.Frame} sent before it was encoded");
        }
    }

    [Fact]
    public void ProbeReplies()
    {
        using var host = new HostHarness(HostHarness.Simulated());
        using var client = host.Client(ClientA, 0x0a0b0c0d);
        using var other = host.Client(ClientB, 0x0a0b0c0d);

        client.Hello(Long);
        client.WaitFor(r => r.Type == MessageType.Accept, Generous);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        uint sent = 0;
        while (watch.Elapsed < TimeSpan.FromSeconds(5))
        {
            client.Probe(0x0a0b0c0d, sent, 1_000 + sent);
            sent++;
            Thread.Sleep(200);
        }
        client.Probe(0x0a0b0c0e, 1_000, 7);
        other.Probe(0x0a0b0c0d, 1_001, 7);
        Thread.Sleep(300);

        List<ReplySeen> replies = client.Replies();
        Assert.Equal(Enumerable.Range(0, (int)sent).Select(n => (uint)n), replies.Select(r => r.Sequence));
        Assert.All(
            replies,
            r =>
            {
                Assert.Equal(0x0a0b0c0du, r.Session);
                Assert.Equal(1_000 + r.Sequence, r.T1);
                Assert.True(r.T2 <= r.T3, $"probe {r.Sequence}: t2 {r.T2} after t3 {r.T3}");
            }
        );
        Assert.Empty(other.Replies());
        Assert.DoesNotContain(host.Log.Texts(), l => l.Contains(" close ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(HelloRule.RepeatedHelloGetsAcceptAgain)]
    [InlineData(HelloRule.OtherIdGetsBusy)]
    [InlineData(HelloRule.SameIdOtherAddressGetsBusy)]
    [InlineData(HelloRule.OutOfBoundsGetsBusy2)]
    [InlineData(HelloRule.UnavailableGetsBusy3)]
    [InlineData(HelloRule.UnsupportedGetsBusy2)]
    [InlineData(HelloRule.ClosedIdIsIgnored)]
    public void HelloRules(HelloRule rule)
    {
        var fakes = new List<FakeMediaLink>();
        Func<IMediaLink> links = rule switch
        {
            HelloRule.UnavailableGetsBusy3 => Track(fakes, MediaStartStatus.Unavailable),
            HelloRule.UnsupportedGetsBusy2 => Track(fakes, MediaStartStatus.Unsupported),
            _ => HostHarness.Simulated(),
        };
        using var host = new HostHarness(links);
        using var a = host.Client(ClientA, 1);

        switch (rule)
        {
            case HelloRule.RepeatedHelloGetsAcceptAgain:
                a.Hello(Long);
                a.WaitFor(r => r.Type == MessageType.Accept, Generous);
                a.Hello(Long);
                a.WaitFor(r => r.Type == MessageType.Accept, Generous, nth: 2);
                Assert.Single(host.Log.Texts(), IsSessionOpen);
                Assert.Equal(1, host.LinksCreated);
                break;

            case HelloRule.OtherIdGetsBusy:
            {
                using var b = host.Client(ClientB, 2);
                a.Hello(Long);
                a.WaitFor(r => r.Type == MessageType.Accept, Generous);
                b.Hello(Long);
                Assert.Equal(BusyReason.Busy, b.WaitFor(r => r.Type == MessageType.Busy, Generous).Busy);
                host.Log.WaitLine(l => l == "busy 1 peer 10.0.0.3:40000", Generous);
                Assert.Single(host.Log.Texts(), IsSessionOpen);
                break;
            }

            case HelloRule.SameIdOtherAddressGetsBusy:
            {
                using var b = host.Client(ClientB, 1);
                a.Hello(Long);
                a.WaitFor(r => r.Type == MessageType.Accept, Generous);
                b.Hello(Long);
                Assert.Equal(BusyReason.Busy, b.WaitFor(r => r.Type == MessageType.Busy, Generous).Busy);
                host.Log.WaitLine(l => l == "busy 1 peer 10.0.0.3:40000", Generous);
                Assert.Equal(0, b.Count(MessageType.Accept));
                Assert.Equal(1, a.Count(MessageType.Accept));
                break;
            }

            case HelloRule.OutOfBoundsGetsBusy2:
                a.Hello(new StreamParameters(30, 60, 257, 64));
                Assert.Equal(BusyReason.OutOfRange, a.WaitFor(r => r.Type == MessageType.Busy, Generous).Busy);
                host.Log.WaitLine(l => l == "busy 2 peer 10.0.0.2:40000", Generous);
                Assert.Equal(0, host.LinksCreated);
                Assert.DoesNotContain(host.Log.Texts(), IsSessionOpen);
                break;

            case HelloRule.UnavailableGetsBusy3:
                a.Hello(Short);
                Assert.Equal(BusyReason.CaptureUnavailable, a.WaitFor(r => r.Type == MessageType.Busy, Generous).Busy);
                host.Log.WaitLine(l => l == "busy 3 peer 10.0.0.2:40000", Generous);
                Assert.True(Assert.Single(fakes).Disposed);
                Assert.Equal(0, a.Count(MessageType.Accept));
                break;

            case HelloRule.UnsupportedGetsBusy2:
                a.Hello(Short);
                Assert.Equal(BusyReason.OutOfRange, a.WaitFor(r => r.Type == MessageType.Busy, Generous).Busy);
                host.Log.WaitLine(l => l == "busy 2 peer 10.0.0.2:40000", Generous);
                Assert.True(Assert.Single(fakes).Disposed);
                break;

            case HelloRule.ClosedIdIsIgnored:
            {
                using var b = host.Client(ClientB, 2);
                a.Hello(Short);
                host.Log.WaitLine(l => l.StartsWith("session 00000001 close", StringComparison.Ordinal), Generous);
                b.Hello(Long);
                b.WaitFor(r => r.Type == MessageType.Accept, Generous);

                a.Hello(Short);
                Thread.Sleep(300);

                Assert.Equal(1, a.Count(MessageType.Accept));
                Assert.Equal(0, a.Count(MessageType.Busy));
                Assert.DoesNotContain(host.Log.Texts(), l => l.StartsWith("busy", StringComparison.Ordinal));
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
    [InlineData(EndingRule.SameIdOtherAddressIsIgnored)]
    [InlineData(EndingRule.KeepalivesKeepStreamOpen)]
    [InlineData(EndingRule.StopMidStream)]
    [InlineData(EndingRule.WorkerDeviceLost)]
    [InlineData(EndingRule.WorkerCaptureStalled)]
    public void EndingRules(EndingRule rule)
    {
        Func<IMediaLink> links = rule switch
        {
            EndingRule.WorkerDeviceLost => () => new FakeMediaLink(publish: 5, end: EndReason.DeviceLost),
            EndingRule.WorkerCaptureStalled => () => new FakeMediaLink(publish: 5, end: EndReason.CaptureStalled),
            _ => HostHarness.Simulated(),
        };
        using var host = new HostHarness(links);

        switch (rule)
        {
            case EndingRule.FiveEndsDropped:
            {
                int dropped = 0;
                using var a = host.Client(ClientA, 1);
                host.Network.Drop(
                    HostHarness.HostAddress,
                    ClientA,
                    (d, _) =>
                        a.TryPeek(d, out MessageType type) && type == MessageType.End && Interlocked.Increment(ref dropped) <= 5
                );
                a.Hello(Short);
                Assert.EndsWith("end bye worker done", CloseLine(host).Text, StringComparison.Ordinal);
                Assert.True(a.Count(MessageType.End) >= 1);
                Assert.Equal(6, Volatile.Read(ref dropped));
                break;
            }

            case EndingRule.NoBye:
            {
                using var a = host.Client(ClientA, 1, autoBye: false);
                a.Hello(Short);
                Received first = a.WaitFor(r => r.Type == MessageType.End, Generous);
                TimedLine close = CloseLine(host);
                Assert.EndsWith("end no-bye worker done", close.Text, StringComparison.Ordinal);
                Assert.InRange(Seconds(first.At, close.At), 2.0, 3.0);
                Assert.Equal(10, a.Count(MessageType.End));
                break;
            }

            case EndingRule.ClientLost:
            {
                using var a = host.Client(ClientA, 1);
                a.Hello(Long);
                long lastSent = a.LastSent;
                TimedLine close = CloseLine(host);
                Assert.EndsWith("end client-lost worker stopped", close.Text, StringComparison.Ordinal);
                Assert.InRange(Seconds(lastSent, close.At), 3.0, 4.0);

                using var b = host.Client(ClientB, 2);
                b.Hello(Short);
                b.WaitFor(r => r.Type == MessageType.Accept, Generous);
                break;
            }

            case EndingRule.SameIdOtherAddressIsIgnored:
            {
                // B carries A's id from another address: its Bye must not close A's session, nor its keepalives
                // keep it open.
                using var a = host.Client(ClientA, 1);
                using var b = host.Client(ClientB, 1, keepalive: true);
                a.Hello(Long);
                a.WaitFor(r => r.Type == MessageType.Accept, Generous);
                long lastSent = a.LastSent;
                b.Bye();
                TimedLine close = CloseLine(host);
                Assert.EndsWith("end client-lost worker stopped", close.Text, StringComparison.Ordinal);
                Assert.InRange(Seconds(lastSent, close.At), 3.0, 4.0);
                break;
            }

            case EndingRule.KeepalivesKeepStreamOpen:
            {
                using var a = host.Client(ClientA, 1, keepalive: true);
                a.Hello(Long);
                Received end = a.WaitFor(r => r.Type == MessageType.End, TimeSpan.FromSeconds(20));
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
                using var a = host.Client(ClientA, 1, keepalive: true);
                a.Hello(Long);
                var streaming = Stopwatch.StartNew();
                while (a.Count(MessageType.Fragment) < 14 * 5 && streaming.Elapsed < Generous)
                {
                    Thread.Sleep(5);
                }

                Assert.True(a.Count(MessageType.Fragment) >= 14 * 5, "the stream did not start");

                var watch = Stopwatch.StartNew();
                Assert.True(host.Stop(TimeSpan.FromSeconds(1)), "Run did not return within 1 s");
                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"Run returned after {watch.Elapsed}");

                Received end = a.WaitFor(r => r.Type == MessageType.End, Generous);
                Assert.Equal(EndReason.Stopped, end.End);
                Assert.Contains(" end stopped ", CloseLine(host).Text, StringComparison.Ordinal);
                Thread.Sleep(300);
                Assert.Equal(1, a.Count(MessageType.End));
                break;
            }

            case EndingRule.WorkerDeviceLost:
            case EndingRule.WorkerCaptureStalled:
            {
                EndReason reason = rule == EndingRule.WorkerDeviceLost ? EndReason.DeviceLost : EndReason.CaptureStalled;
                using var a = host.Client(ClientA, 1, keepalive: true);
                a.Hello(Short);
                Assert.Equal(reason, a.WaitFor(r => r.Type == MessageType.End, Generous).End);
                TimedLine close = CloseLine(host);
                Assert.EndsWith($"end bye worker {reason.Identifier()}", close.Text, StringComparison.Ordinal);
                List<string> lines = host.Log.Texts();
                int worker = lines.IndexOf($"worker {reason.Identifier()}");
                Assert.InRange(worker, 0, lines.IndexOf(close.Text) - 1);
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
        using var a = host.Client(ClientA, 1, autoBye: false, keepalive: true);
        a.Hello(Long);
        a.WaitFor(r => r.Type == MessageType.Accept, Generous);

        var datagram = new byte[16];
        int n = SkeletonWriter.WriteBye(datagram, 1);
        a.SendRaw(datagram.AsSpan(0, n + 1));
        n = SkeletonWriter.WriteKeepalive(datagram, 1);
        datagram[0] ^= 0xFF;
        a.SendRaw(datagram.AsSpan(0, n));
        a.Bye();

        TimedLine close = CloseLine(host);
        Assert.Contains(" rejected 2 end bye ", close.Text, StringComparison.Ordinal);
        Assert.Equal(["rejected length 1", "rejected magic 1"], LinesAfter(host, close).Order());

        using var b = host.Client(ClientB, 2);
        b.SendRaw([1, 2, 3]);
        b.Hello(Short);
        TimedLine second = host.Log.WaitLine(l => l.StartsWith("session 00000002 close", StringComparison.Ordinal), Generous);
        Assert.Contains(" rejected 1 end bye ", second.Text, StringComparison.Ordinal);
        Assert.Equal("rejected short 1", Assert.Single(LinesAfter(host, second)));
    }

    [Theory]
    [InlineData(MessageType.Fragment, 20)]
    [InlineData(MessageType.Accept, 2)]
    public void SendFailureClosesTheSessionAndLeavesRun(MessageType failOn, int nth)
    {
        var fakes = new List<FakeMediaLink>();
        var network = new SimulatedDatagramNetwork();
        var failing = new FailingSocket(network.Open(HostHarness.HostAddress), failOn, nth);
        using var host = new HostHarness(Track(fakes, MediaStartStatus.Ok, publish: 30), failing, network);
        using var a = host.Client(ClientA, 1, keepalive: true);
        failing.Classify = a.TryPeek;
        a.Hello(Short);
        if (failOn == MessageType.Accept)
        {
            a.WaitFor(r => r.Type == MessageType.Accept, Generous);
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
        var failing = new FailingSocket(network.Open(HostHarness.HostAddress), MessageType.Fragment, 20);
        using var host = new HostHarness(() => link, failing, network);
        using var a = host.Client(ClientA, 1, keepalive: true);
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
        using var a = host.Client(ClientA, 1);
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
            7,
            autoBye: true,
            keepalive: true
        );

        client.Hello(new StreamParameters(1500, 120, 64, 64));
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
}

internal readonly record struct TimedLine(string Text, long At);

internal sealed record TimingSeen(uint Frame, ulong CaptureNs, ulong EncodedNs, ulong SentNs, bool AfterLastFragment);

internal sealed record ReplySeen(uint Session, uint Sequence, ulong T1, ulong T2, ulong T3);

internal sealed record Received(
    MessageType Type,
    uint Session,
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

    public ScriptedClient Client(IPEndPoint address, uint session, bool autoBye = true, bool keepalive = false) =>
        Client(Network.Open(address), HostAddress.Serialize(), session, autoBye, keepalive);

    public ScriptedClient Client(
        IDatagramSocket socket,
        SocketAddress host,
        uint session,
        bool autoBye = true,
        bool keepalive = false
    )
    {
        string peer = SecureHost.PeerText(socket.LocalAddress);
        return new ScriptedClient(
            socket,
            host,
            session,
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

// A client scripted from SkeletonWriter over a real handshake: it connects through SecureRawClient with a paired key
// on its first send from the test, and again once the host has closed that connection; it seals what it sends, opens
// what the host sends, records it, optionally answers each End with a Bye and sends a Keepalive every 500 ms.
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
    private readonly Dictionary<uint, int> _fragments = [];
    private readonly Dictionary<uint, SortedDictionary<ushort, byte[]>> _payloads = [];
    private readonly Dictionary<uint, ushort> _fragmentCounts = [];
    private readonly List<TimingSeen> _timings = [];
    private readonly List<ReplySeen> _replies = [];
    private readonly Dictionary<string, byte[]> _peeked = [];
    private readonly Thread _receiver;
    private SecureRawClient? _raw;
    private byte[]? _hostHello;
    private volatile bool _handshaking;
    private volatile bool _disposed;
    private int _maxFragmentLength;
    private long _lastSent;

    // closed tells, from the host's log, whether the host has closed the connection with this id.
    public ScriptedClient(
        IDatagramSocket socket,
        SocketAddress host,
        uint session,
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
        Session = session;
        _autoBye = autoBye;
        _keepalive = keepalive;
        _receiver = new Thread(Receive) { IsBackground = true };
        _receiver.Start();
    }

    public uint Session { get; }

    public long LastSent => Volatile.Read(ref _lastSent);

    public int MaxFragmentLength
    {
        get
        {
            lock (_gate)
            {
                return _maxFragmentLength;
            }
        }
    }

    public void Hello(StreamParameters parameters)
    {
        var datagram = new byte[SkeletonLimits.MaxDatagram];
        SendRaw(datagram.AsSpan(0, SkeletonWriter.WriteHello(datagram, Session, parameters)));
    }

    public void Bye()
    {
        var datagram = new byte[SkeletonLimits.MaxDatagram];
        SendRaw(datagram.AsSpan(0, SkeletonWriter.WriteBye(datagram, Session)));
    }

    // Seals plaintext on this client's connection, connecting first when it has none or the host closed it.
    public void SendRaw(ReadOnlySpan<byte> plaintext)
    {
        lock (_crypto)
        {
            if (_raw is not null && !_closed(_raw.ConnectionId))
            {
                Seal(plaintext);
                return;
            }
        }

        Connect();
        lock (_crypto)
        {
            Seal(plaintext);
        }
    }

    // The type of a datagram the host sends to this client, read by opening it under the connection's keys; the
    // receive thread takes the plaintext from here, since the record layer opens each datagram only once.
    public bool TryPeek(ReadOnlySpan<byte> datagram, out MessageType type)
    {
        type = default;
        lock (_crypto)
        {
            var plaintext = new byte[SkeletonLimits.MaxDatagram];
            if (_raw is null || _raw.Open(datagram, plaintext, out int length) != OpenStatus.Opened)
            {
                return false;
            }

            _peeked[Convert.ToHexString(datagram)] = plaintext[..length];
            if (SkeletonParser.Parse(plaintext.AsSpan(0, length), out SkeletonMessage message) != Rejection.None)
            {
                return false;
            }

            type = message.Type;
            return true;
        }
    }

    public int Count(MessageType type)
    {
        lock (_gate)
        {
            return type == MessageType.Fragment ? _fragments.Values.Sum() : _received.Count(r => r.Type == type);
        }
    }

    public Dictionary<uint, int> FragmentsPerFrame()
    {
        lock (_gate)
        {
            return new Dictionary<uint, int>(_fragments);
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

    public void Probe(uint session, uint sequence, ulong t1)
    {
        var datagram = new byte[SkeletonLimits.MaxDatagram];
        SendRaw(datagram.AsSpan(0, SkeletonWriter.WriteProbe(datagram, session, sequence, t1)));
    }

    // Each frame whose every fragment arrived, its payloads joined in fragment order.
    public Dictionary<uint, byte[]> CompleteFrames()
    {
        lock (_gate)
        {
            return _payloads
                .Where(p => p.Value.Count == _fragmentCounts[p.Key])
                .ToDictionary(p => p.Key, p => p.Value.Values.SelectMany(b => b).ToArray());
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
                Assert.Fail("the client did not receive the expected datagram");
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

    private void Seal(ReadOnlySpan<byte> plaintext)
    {
        _raw!.Send(plaintext);
        Volatile.Write(ref _lastSent, Stopwatch.GetTimestamp());
    }

    // The receive thread sends only on a connection the test opened, and never connects.
    private void SendIfConnected(ReadOnlySpan<byte> plaintext)
    {
        lock (_crypto)
        {
            if (_raw is not null)
            {
                Seal(plaintext);
            }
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
        var buffer = new byte[SkeletonLimits.MaxDatagram * 2];
        var plaintext = new byte[SkeletonLimits.MaxDatagram * 2];
        var from = new SocketAddress(_host.Family);
        var keepalive = new byte[SkeletonLimits.HeaderBytes];
        long lastKeepalive = Stopwatch.GetTimestamp();
        while (!_disposed)
        {
            if (_keepalive && Stopwatch.GetElapsedTime(lastKeepalive) >= TimeSpan.FromMilliseconds(500))
            {
                SendIfConnected(keepalive.AsSpan(0, SkeletonWriter.WriteKeepalive(keepalive, Session)));
                lastKeepalive = Stopwatch.GetTimestamp();
            }

            if (!_socket.TryReceive(buffer, from, TimeSpan.FromMilliseconds(20), out int received))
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

            if (!TryOpen(datagram, plaintext, out int length))
            {
                continue;
            }

            if (SkeletonParser.Parse(plaintext.AsSpan(0, length), out SkeletonMessage message) != Rejection.None)
            {
                continue;
            }

            lock (_gate)
            {
                if (message.Type == MessageType.Fragment)
                {
                    _fragments[message.FrameNumber] = _fragments.GetValueOrDefault(message.FrameNumber) + 1;
                    if (!_payloads.TryGetValue(message.FrameNumber, out var payloads))
                    {
                        payloads = [];
                        _payloads[message.FrameNumber] = payloads;
                    }
                    payloads[message.FragmentIndex] = message.Payload.ToArray();
                    _fragmentCounts[message.FrameNumber] = message.FragmentCount;
                    _maxFragmentLength = Math.Max(_maxFragmentLength, length);
                    continue;
                }

                if (message.Type == MessageType.Timing)
                {
                    bool complete =
                        _fragmentCounts.TryGetValue(message.FrameNumber, out ushort count)
                        && _payloads[message.FrameNumber].Count == count;
                    _timings.Add(
                        new TimingSeen(message.FrameNumber, message.CaptureNs, message.EncodedNs, message.SentNs, complete)
                    );
                    continue;
                }

                if (message.Type == MessageType.ProbeReply)
                {
                    _replies.Add(new ReplySeen(message.Session, message.ProbeSequence, message.T1, message.T2, message.T3));
                    continue;
                }

                _received.Add(
                    new Received(
                        message.Type,
                        message.Session,
                        message.Busy,
                        message.End,
                        message.FramesSent,
                        message.EncodeFailures,
                        Stopwatch.GetTimestamp()
                    )
                );
            }

            if (message.Type == MessageType.End && _autoBye)
            {
                var bye = new byte[SkeletonLimits.MaxDatagram];
                SendIfConnected(bye.AsSpan(0, SkeletonWriter.WriteBye(bye, Session)));
            }
        }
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
