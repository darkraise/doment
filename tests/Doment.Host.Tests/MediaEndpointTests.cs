using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Doment.Core;
using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Core.TestStream;
using Doment.Core.Transport;
using Doment.Core.Transport.ErrorCorrection;
using Doment.Protocol.Control;
using Doment.Protocol.Media;
using Doment.Protocol.Secure;
using Doment.Simulation;
using Doment.Worker;

namespace Doment.Host.Tests;

[Collection(HostGroup.Name)]
public sealed partial class MediaEndpointTests
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(300);
    private static readonly StreamParameters Stream = new(120, 60, 64, 64, 8000, 8000);
    private static readonly StreamParameters Short = new(30, 60, 64, 64, 8000, 8000);

    [Fact]
    public void StreamsMedia()
    {
        using var rig = new Rig();
        SecureRawClient client = rig.Connect(0);
        var viewer = new Viewer(client, Stream);

        viewer.Request(Stream);
        viewer.Probe(7, 1000);
        Assert.True(viewer.Run(() => viewer.End is not null, Generous), "no StreamEnd arrived");

        Assert.Equal(Stream, Assert.Single(viewer.Records, r => r.Kind == RecordKind.StreamAccept).Parameters);
        Assert.Equal(Enumerable.Range(0, 120).Select(i => ((uint)i, TimingOutcome.Sent)), viewer.Timings);
        Assert.Equal(0, viewer.Lost);
        Assert.Equal(Enumerable.Range(0, 120).Select(i => (uint)i), viewer.Frames);
        Assert.Equal(0, viewer.Unverified);
        Assert.Equal(new Got(RecordKind.StreamEnd, default, default, 120, 0, 0, 0, EndReason.Done), viewer.End);
        ProbeAnswer answer = Assert.Single(viewer.ProbeReplies);
        Assert.Equal((7u, 1000L), (answer.Sequence, answer.T1));
        Assert.InRange(answer.T2, 1, answer.T3);

        client.SendRecord(RecordKind.Bye, default);
        Assert.True(viewer.Run(() => client.Control.AllAcknowledged, Generous), "the Bye was not acknowledged");
        string id = client.ConnectionId.ToString("x8", CultureInfo.InvariantCulture);
        rig.Host.Log.WaitLine(l => l.StartsWith($"connection {id} close ", StringComparison.Ordinal), Generous);
        List<string> log = rig.Host.Log.Texts();
        Assert.Contains($"session {id} open peer {Rig.Client(0)} 64x64 fps 60 frames 120", log);
        Assert.Contains(
            $"session {id} close peer {Rig.Client(0)} frames 120 ringDrops 0 encodeFailed 0 recreated 0 rejected 0 end bye worker done",
            log
        );
        Assert.Contains(
            log,
            l =>
                l.StartsWith($"connection {id} close ", StringComparison.Ordinal)
                && l.EndsWith(" end bye", StringComparison.Ordinal)
        );
        Assert.Equal(1, rig.Host.LinksCreated);
    }

    [Fact]
    public void ByeThroughLoss()
    {
        using var rig = new Rig();
        SecureRawClient client = rig.Connect(0);
        var random = new Random(5);
        int dropped = 0;
        rig.Network.Drop(
            Rig.Client(0),
            Rig.HostAddress,
            (_, _) =>
            {
                bool drop = random.NextDouble() < 0.2;
                dropped += drop ? 1 : 0;
                return drop;
            }
        );
        var viewer = new Viewer(client, Short);

        viewer.Request(Short);
        Assert.True(viewer.Run(() => viewer.End is not null, Generous), "no StreamEnd arrived");
        client.SendRecord(RecordKind.Bye, default);
        Assert.True(viewer.Run(() => client.Control.AllAcknowledged, Generous), "the Bye was not acknowledged");

        string id = client.ConnectionId.ToString("x8", CultureInfo.InvariantCulture);
        TimedLine close = rig.Host.Log.WaitLine(l => l.StartsWith($"connection {id} close ", StringComparison.Ordinal), Generous);
        Assert.EndsWith(" end bye", close.Text, StringComparison.Ordinal);
        Assert.Contains(
            rig.Host.Log.Texts(),
            l =>
                l.StartsWith($"session {id} close ", StringComparison.Ordinal)
                && l.Contains(" end bye worker done", StringComparison.Ordinal)
        );
        Assert.DoesNotContain(rig.Host.Log.Texts(), l => l.Contains("no-bye", StringComparison.Ordinal));
        Assert.True(Volatile.Read(ref dropped) > 0, "the rule dropped nothing");
    }

    [Fact]
    public void BusyAndDenied()
    {
        using var rig = new Rig(
            clients: 2,
            capabilities: (device, channel) => channel != Channel.Video || device != Rig.Key(1).Id
        );
        var buffer = new byte[MediaLimits.MaxPlaintext];

        // A device without Video: the record is acknowledged and answered with Denied naming the channel.
        SecureRawClient refused = rig.Connect(1);
        var refusedViewer = new Viewer(refused, Stream);
        refusedViewer.Request(Stream);
        Assert.True(
            refusedViewer.Run(() => refused.Control.AllAcknowledged && refused.Other.Count > 0, Generous),
            "the denied StreamRequest was not acknowledged and answered"
        );
        Assert.False(refusedViewer.Run(() => refused.Other.Count > 1 || refusedViewer.Records.Count > 0, Quiet));
        Assert.Equal(SecureRejection.None, SecureParser.Parse(Assert.Single(refused.Other), out SecureMessage denied));
        Assert.Equal((SecureType.Denied, (byte)Channel.Video), (denied.Type, denied.Channel));
        Assert.Equal(0, rig.Host.LinksCreated);

        // Out of bounds.
        SecureRawClient client = rig.Connect(0);
        var viewer = new Viewer(client, Stream);
        viewer.Request(Stream with { BitrateKbps = 499 });
        Assert.True(viewer.Run(() => viewer.Records.Count > 0, Generous), "no answer to the out-of-bounds request");
        Assert.Equal(
            new Got(RecordKind.StreamBusy, default, BusyReason.OutOfRange, 0, 0, 0, 0, default),
            Assert.Single(viewer.Records)
        );
        Assert.Equal(0, rig.Host.LinksCreated);

        // What only the host sends: no reply beyond the control stream's ack, no link, the connection stays open.
        client.SendRecord(
            RecordKind.StreamAccept,
            Body(buffer, MediaWriter.WriteRecord(buffer, RecordKind.StreamAccept, Stream))
        );
        client.Send(buffer.AsSpan(0, MediaWriter.WriteTiming(buffer, 3, TimingOutcome.Sent, 1, 2, 3)));
        Assert.True(viewer.Run(() => client.Control.AllAcknowledged, Generous), "the StreamAccept record was not acknowledged");
        Assert.False(viewer.Run(() => viewer.Records.Count > 1 || client.Other.Count > 0, Quiet));
        Assert.Equal(0, rig.Host.LinksCreated);
        string id = client.ConnectionId.ToString("x8", CultureInfo.InvariantCulture);
        Assert.DoesNotContain(rig.Host.Log.Texts(), l => l.StartsWith($"connection {id} close ", StringComparison.Ordinal));

        // 216,000 frames are in bounds, and the request is answered as it would be without what came before it.
        StreamParameters hour = Stream with
        {
            Frames = 216_000,
        };
        viewer.Request(hour);
        Assert.True(viewer.Run(() => viewer.Records.Count > 1, Generous), "no answer to the 216,000-frame request");
        Assert.Equal(new Got(RecordKind.StreamAccept, hour, default, 0, 0, 0, 0, default), viewer.Records[1]);
        Assert.Equal(1, rig.Host.LinksCreated);
        Assert.Empty(client.Other);

        // A stop ends the stream with one StreamEnd, reason stopped, and prints what was rejected.
        Assert.True(viewer.Run(() => viewer.Frames.Count > 5, Generous), "no frames arrived");
        Assert.True(rig.Host.Stop(Generous));
        Assert.True(viewer.Run(() => viewer.End is not null, Generous), "no StreamEnd arrived at the stop");
        Assert.Equal(EndReason.Stopped, viewer.End!.End);
        List<string> log = rig.Host.Log.Texts();
        Assert.Contains(
            log,
            l =>
                l.StartsWith($"session {id} close ", StringComparison.Ordinal)
                && l.EndsWith(" rejected 2 end stopped worker stopped", StringComparison.Ordinal)
        );
        Assert.Contains("rejected type 1", log);
        Assert.Contains("rejected control-record-kind 1", log);
        Assert.Contains(
            log,
            l =>
                l.StartsWith($"connection {refused.ConnectionId:x8} close ", StringComparison.Ordinal)
                && l.EndsWith(" denied 1 end stopped", StringComparison.Ordinal)
        );
    }

    [Fact]
    public void EndsWithoutBye()
    {
        // No Bye: the connection closes 2 s after StreamEnd was acknowledged.
        var clock = new ManualClock();
        using (var rig = new Rig(clock: clock))
        {
            SecureRawClient client = rig.Connect(0);
            var viewer = new Viewer(client, Short);
            viewer.Request(Short);
            // The client's ack of StreamEnd has left once its stream has nothing due.
            Assert.True(
                viewer.Run(() => viewer.End is not null && client.Control.NextDue == long.MaxValue, Generous),
                "no StreamEnd arrived"
            );
            string id = client.ConnectionId.ToString("x8", CultureInfo.InvariantCulture);
            Settle(viewer, 1);

            Advance(clock, 1.9);
            Settle(viewer, 2);
            Assert.DoesNotContain(rig.Host.Log.Texts(), l => l.StartsWith($"connection {id} close ", StringComparison.Ordinal));

            Advance(clock, 0.1);
            TimedLine close = rig.Host.Log.WaitLine(
                l => l.StartsWith($"connection {id} close ", StringComparison.Ordinal),
                Generous
            );
            Assert.EndsWith(" end no-bye", close.Text, StringComparison.Ordinal);
            Assert.Contains(
                rig.Host.Log.Texts(),
                l =>
                    l.StartsWith($"session {id} close ", StringComparison.Ordinal)
                    && l.EndsWith(" end no-bye worker done", StringComparison.Ordinal)
            );
        }

        // Nothing acknowledged while Feedback still arrives: the connection closes 10 s after the host first sent
        // its first unacknowledged datagram, the StreamAccept.
        clock = new ManualClock();
        using (var rig = new Rig(clock: clock))
        {
            SecureRawClient client = rig.Connect(0);
            client.Acknowledges = false;
            var viewer = new Viewer(client, Short);
            long requested = clock.Now;
            viewer.Request(Short);
            Assert.True(viewer.Run(() => viewer.End is not null, Generous), "no StreamEnd arrived");
            string id = client.ConnectionId.ToString("x8", CultureInfo.InvariantCulture);
            Settle(viewer, 1);
            Assert.InRange(clock.Now, requested, requested + 9 * clock.Frequency);

            clock.WaitUntil(requested + 10 * clock.Frequency - clock.Frequency / 100, CancellationToken.None);
            viewer.SendFeedback();
            Settle(viewer, 2);
            Assert.DoesNotContain(rig.Host.Log.Texts(), l => l.StartsWith($"connection {id} close ", StringComparison.Ordinal));

            clock.WaitUntil(requested + 10 * clock.Frequency, CancellationToken.None);
            viewer.SendFeedback();
            TimedLine close = rig.Host.Log.WaitLine(
                l => l.StartsWith($"connection {id} close ", StringComparison.Ordinal),
                Generous
            );
            Assert.EndsWith(" end control-timeout", close.Text, StringComparison.Ordinal);
            Assert.Contains(
                rig.Host.Log.Texts(),
                l =>
                    l.StartsWith($"session {id} close ", StringComparison.Ordinal)
                    && l.EndsWith(" end control-timeout worker done", StringComparison.Ordinal)
            );
        }
    }

    [Fact]
    public void KeepalivesAreLivenessAndSilenceIsClientLost()
    {
        using var rig = new Rig();
        SecureRawClient client = rig.Connect(0);
        var viewer = new Viewer(client, Stream);
        viewer.Request(Stream with { Frames = 216_000 });
        Assert.True(viewer.Run(() => viewer.Frames.Count > 5, Generous), "no frames arrived");
        string id = client.ConnectionId.ToString("x8", CultureInfo.InvariantCulture);
        var buffer = new byte[MediaLimits.MaxPlaintext];

        // Nothing but a Keepalive every 100 ms for longer than the 3 s rule.
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(3.5))
        {
            client.Send(buffer.AsSpan(0, MediaWriter.WriteKeepalive(buffer)));
            Thread.Sleep(100);
        }

        Assert.DoesNotContain(rig.Host.Log.Texts(), l => l.StartsWith($"connection {id} close ", StringComparison.Ordinal));

        watch.Restart();
        TimedLine close = rig.Host.Log.WaitLine(l => l.StartsWith($"connection {id} close ", StringComparison.Ordinal), Generous);
        Assert.EndsWith(" end client-lost", close.Text, StringComparison.Ordinal);
        Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(2.5), TimeSpan.FromSeconds(8));
        Assert.Contains(
            rig.Host.Log.Texts(),
            l =>
                l.StartsWith($"session {id} close ", StringComparison.Ordinal)
                && l.EndsWith(" end client-lost worker stopped", StringComparison.Ordinal)
        );
    }

    [Fact]
    public void PrintsPriorityAndRate()
    {
        var scheduling = new SimulatedThreadScheduling(SchedulingResult.NotPermitted);
        using var rig = new Rig(clients: 2, scheduling: scheduling);

        // Every packet is reported as arriving four times later than it did: a receive rate far below the target.
        SecureRawClient slow = rig.Connect(0);
        var slowViewer = new Viewer(slow, Stream) { Dilation = 4 };
        slowViewer.Request(Stream with { Frames = 45 });
        Assert.True(slowViewer.Run(() => slowViewer.End is not null, Generous), "no StreamEnd arrived");
        slow.SendRecord(RecordKind.Bye, default);
        rig.Host.Log.WaitLine(l => l.StartsWith($"connection {slow.ConnectionId:x8} close ", StringComparison.Ordinal), Generous);
        string rate = Assert.Single(rig.Host.Log.Texts(), l => l.StartsWith("rate ", StringComparison.Ordinal));
        Assert.Matches(RateLine(), rate);
        Assert.InRange(int.Parse(RateLine().Match(rate).Groups[1].Value, CultureInfo.InvariantCulture), 500, 7199);

        SecureRawClient second = rig.Connect(1);
        var secondViewer = new Viewer(second, Short);
        secondViewer.Request(Short);
        Assert.True(secondViewer.Run(() => secondViewer.End is not null, Generous), "no StreamEnd arrived");
        second.SendRecord(RecordKind.Bye, default);
        rig.Host.Log.WaitLine(
            l => l.StartsWith($"connection {second.ConnectionId:x8} close ", StringComparison.Ordinal),
            Generous
        );

        Assert.Single(rig.Host.Log.Texts(), l => l.StartsWith("media priority ", StringComparison.Ordinal));
        Assert.Contains("media priority not-permitted", rig.Host.Log.Texts());
        Assert.Equal(2, scheduling.Calls);
    }

    [Fact]
    public void ReceiveThreadSendsAreInTheSendHistory()
    {
        using var rig = new Rig();
        SecureRawClient client = rig.Connect(0);
        // Every ProbeReply is dropped: 32 plaintext bytes in the 32-byte envelope. A Control datagram holding only
        // StreamEnd has that size too, so the test ends on the rate line, not on StreamEnd.
        rig.Network.Drop(Rig.HostAddress, Rig.Client(0), (datagram, _) => datagram.Length == 64);
        var viewer = new Viewer(client, Stream);
        uint pass = 0;

        // A Probe on every other pass: the receive thread's replies are about a third of what the host sends, and
        // Feedback reports each of them lost.
        viewer.Request(Stream);
        Assert.True(
            viewer.Run(
                () =>
                {
                    if (++pass % 2 == 0)
                    {
                        viewer.Probe(pass, 0);
                    }

                    return rig.Host.Log.Texts().Exists(l => LossLine().IsMatch(l));
                },
                Generous
            ),
            "no rate line with reason loss"
        );

        Assert.Empty(viewer.ProbeReplies);
    }

    [Fact]
    public void MediaThreadsDoNotAllocate()
    {
        using var rig = new Rig(loopback: true);
        SecureRawClient client = rig.Connect(0);
        var parameters = new StreamParameters(1500, 120, 64, 64, 8000, 8000);
        var viewer = new Viewer(client, parameters);

        viewer.Request(parameters);
        Assert.True(viewer.Run(() => viewer.End is not null, TimeSpan.FromSeconds(60)), "no StreamEnd arrived");

        Assert.InRange(viewer.End!.FramesSent, 1101u, 1500u);
        Assert.Equal(0, rig.Host.Endpoint.SenderSteadyAllocatedBytes);
        Assert.Equal(0, rig.Host.Endpoint.ReceiveSteadyAllocatedBytes);
    }

    [Fact]
    public void a1_every_datagram_either_side_sends_is_at_most_1200_bytes()
    {
        using var rig = new Rig();
        var toHost = new Sizes();
        var toClient = new Sizes();
        foreach (int index in (int[])[0, 1])
        {
            rig.Network.Drop(Rig.Client(index), Rig.HostAddress, toHost.Rule);
            rig.Network.Drop(Rig.HostAddress, Rig.Client(index), toClient.Rule);
        }

        var observer = new RecordingObserver();
        using var pairing = new PairingRawClient(rig.Network.Open(Rig.Client(1)), Rig.HostAddress.Serialize());
        rig.Host.Endpoint.Requests.OpenPairing(TimeSpan.FromSeconds(120), observer);
        observer.Wait<WaitingSeen>(Generous);
        pairing.ToCode();
        observer.Wait<RequestSeen>(Generous);
        pairing.Confirm();
        rig.Host.Endpoint.Requests.AnswerPairing(observer, accept: true);
        pairing.Expect(SecureType.PairDone);
        Assert.Equal(PairingOutcome.Paired, observer.Wait<ResultSeen>(Generous).Outcome);

        SecureRawClient client = rig.Connect(0);
        var parameters = new StreamParameters(300, 10, 64, 64, 100000, 100000);
        var viewer = new Viewer(client, parameters);
        viewer.Request(parameters);
        Assert.True(viewer.Run(() => viewer.End is not null, TimeSpan.FromSeconds(120)), "no StreamEnd arrived");

        Assert.Equal(1200, client.ClientHello!.Length);
        Assert.Equal(1200, toHost.Largest);
        Assert.Equal(1200, toClient.Largest);
        Assert.Equal(0, viewer.Unverified);
        // A key frame at the granted maximum is 5,000,000 bytes less its parity and envelopes.
        Assert.InRange(viewer.LargestFrameBytes, 4_000_000, 5_000_000);
    }

    [GeneratedRegex(@"^rate (\d+) reason overuse$")]
    private static partial Regex RateLine();

    [GeneratedRegex(@"^rate \d+ reason loss$")]
    private static partial Regex LossLine();

    private static void Advance(ManualClock clock, double seconds) =>
        clock.WaitUntil(clock.Now + (long)(seconds * clock.Frequency), CancellationToken.None);

    // The host answers a Probe on its receive thread after everything the client sent before it and after one pass
    // over its timed rules, so the reply shows that both happened.
    private static void Settle(Viewer viewer, uint sequence)
    {
        viewer.Probe(sequence, 0);
        Assert.True(viewer.Run(() => viewer.ProbeReplies.Any(p => p.Sequence == sequence), Generous), "no ProbeReply arrived");
        viewer.Probe(sequence + 100, 0);
        Assert.True(
            viewer.Run(() => viewer.ProbeReplies.Any(p => p.Sequence == sequence + 100), Generous),
            "no ProbeReply arrived"
        );
    }

    internal static ReadOnlySpan<byte> Body(byte[] record, int length) => record.AsSpan(3, length - 3);

    internal sealed record Got(
        RecordKind Kind,
        StreamParameters Parameters,
        BusyReason Busy,
        uint FramesSent,
        uint RingDrops,
        uint EncodeFailures,
        uint CongestionSkips,
        EndReason End
    );

    internal sealed record ProbeAnswer(uint Sequence, long T1, long T2, long T3);

    // What a client does with a stream, written from the cores: it assembles and verifies frames, reports arrivals in
    // Feedback and reads the control stream's records.
    internal sealed class Viewer(SecureRawClient client, StreamParameters parameters)
    {
        private readonly FrameAssembler _assembler = new(
            new ReedSolomon(),
            4 * (int)(parameters.MaxBitrateKbps * 125 / parameters.FramesPerSecond),
            Stopwatch.Frequency
        );
        private readonly FeedbackBuilder _feedback = new(Stopwatch.Frequency);
        private readonly ReferenceSink _sink = new();
        private readonly byte[] _buffer = new byte[MediaLimits.MaxPlaintext];
        private readonly long _start = Stopwatch.GetTimestamp();
        private uint? _newest;

        // Arrival times are reported this many times later than they were.
        public int Dilation { get; init; } = 1;

        public List<uint> Frames { get; } = [];

        public int Unverified { get; private set; }

        // Frames this viewer's assembler gave up on.
        public int Lost { get; private set; }

        public int LargestFrameBytes { get; private set; }

        // The parity shards of every Media packet received, added up.
        public int ParityShards { get; private set; }

        public List<(uint Frame, TimingOutcome Outcome)> Timings { get; } = [];

        public List<Got> Records { get; } = [];

        public List<ProbeAnswer> ProbeReplies { get; } = [];

        public Got? End => Records.LastOrDefault(r => r.Kind == RecordKind.StreamEnd);

        private long Now => _start + (Stopwatch.GetTimestamp() - _start) * Dilation;

        public void Request(StreamParameters request) =>
            client.SendRecord(
                RecordKind.StreamRequest,
                Body(_buffer, MediaWriter.WriteRecord(_buffer, RecordKind.StreamRequest, request))
            );

        public void Probe(uint sequence, long t1) =>
            client.Send(_buffer.AsSpan(0, MediaWriter.WriteProbe(_buffer, sequence, t1)));

        public void SendFeedback()
        {
            long now = Now;
            _feedback.SetLossTimer(_assembler.LossTimerTicks);
            _feedback.SetNewestDecoded(_newest);
            while (_feedback.TryWrite(now, _buffer, out int length))
            {
                client.Send(_buffer.AsSpan(0, length));
            }
        }

        // Receives, acknowledges and reports until the condition holds; false when the time runs out first.
        public bool Run(Func<bool> until, TimeSpan timeout)
        {
            var watch = Stopwatch.StartNew();
            while (!until())
            {
                if (watch.Elapsed > timeout)
                {
                    return false;
                }

                if (client.TryReceiveMedia(TimeSpan.FromMilliseconds(5), out MediaMessage message))
                {
                    On(message);
                }

                _assembler.Advance(Now);
                while (_assembler.TryTakeLost(out _))
                {
                    Lost++;
                }

                SendFeedback();
            }

            return true;
        }

        private void On(in MediaMessage message)
        {
            long now = Now;
            _feedback.Arrived(client.PacketNumber, now);
            switch (message.Type)
            {
                case MediaType.Media:
                    ParityShards += message.ParityShards;
                    _assembler.Add(message, client.PacketNumber, now);
                    while (_assembler.TryTakeComplete(out AssembledFrame frame))
                    {
                        Unverified += _sink.Frame(frame.Frame, frame.Bytes) ? 0 : 1;
                        LargestFrameBytes = Math.Max(LargestFrameBytes, frame.Bytes.Length);
                        Frames.Add(frame.Frame);
                        _newest = frame.Frame;
                        _assembler.Release(frame.Frame);
                    }

                    break;

                case MediaType.Timing:
                    Timings.Add((message.Frame, message.Outcome));
                    _assembler.OnTiming(message.Frame, now);
                    break;

                case MediaType.ProbeReply:
                    ProbeReplies.Add(new ProbeAnswer(message.Sequence, message.T1, message.T2, message.T3));
                    break;

                case MediaType.Control when client.Acknowledges:
                    while (client.Control.TryTakeRecord(_buffer, out _, out int length))
                    {
                        Read(_buffer.AsSpan(0, length));
                    }

                    break;

                case MediaType.Control:
                    Read(message.Records);
                    break;

                default:
                    break;
            }
        }

        // Without acknowledgements the host resends, so a record seen before is not added again.
        private void Read(ReadOnlySpan<byte> records)
        {
            var reader = new RecordReader(records);
            while (reader.Next(out ControlRecord record, out bool done) == MediaRejection.None && !done)
            {
                var got = new Got(
                    record.Kind,
                    record.Parameters,
                    record.Busy,
                    record.FramesSent,
                    record.RingDrops,
                    record.EncodeFailures,
                    record.CongestionSkips,
                    record.End
                );
                if (client.Acknowledges || !Records.Contains(got))
                {
                    Records.Add(got);
                }
            }
        }
    }

    // Counts the datagrams one way by their length and drops none.
    private sealed class Sizes
    {
        private readonly int[] _byLength = new int[4097];

        public DropRule Rule =>
            (datagram, _) =>
            {
                Interlocked.Increment(ref _byLength[Math.Min(datagram.Length, _byLength.Length - 1)]);
                return false;
            };

        public int Largest => Array.FindLastIndex(_byLength, count => count > 0);
    }

    // A host endpoint on its own thread with its paired clients, over the simulated network or loopback UDP.
    private sealed class Rig : IDisposable
    {
        public static readonly IPEndPoint HostAddress = new(IPAddress.Parse("10.0.0.1"), 7000);

        private readonly EcdsaDeviceKey _hostKey = EcdsaDeviceKey.Generate();
        private readonly SecureRawClient[] _clients;

        public Rig(
            int clients = 1,
            IMonotonicClock? clock = null,
            IMediaThreadScheduling? scheduling = null,
            Func<DeviceId, Channel, bool>? capabilities = null,
            bool loopback = false
        )
        {
            var devices = new SimulatedPairedDevices();
            IDatagramSocket socket = loopback
                ? UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0))
                : Network.Open(HostAddress);
            _clients = new SecureRawClient[clients];
            for (int i = 0; i < clients; i++)
            {
                _clients[i] = new SecureRawClient(
                    loopback ? UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0)) : Network.Open(Client(i)),
                    socket.LocalAddress,
                    _hostKey.PublicKey,
                    Key(i)
                );
                devices.Put(_clients[i].Entry);
            }

            Host = new MediaHost(
                socket,
                new HostSecurity(_hostKey, DeviceName.FromText("host"), devices, capabilities),
                clock ?? SystemClock.Instance,
                scheduling
            );
        }

        public SimulatedDatagramNetwork Network { get; } = new();

        public MediaHost Host { get; }

        public static IPEndPoint Client(int index) => new(new IPAddress([10, 0, 0, (byte)(index + 2)]), 40000);

        public static IDeviceKey Key(int index) => SecureHost.ClientKey(index);

        public SecureRawClient Connect(int index)
        {
            Assert.Equal(HostHelloResult.Accepted, _clients[index].Handshake(Generous));
            Host.Log.WaitLine(
                l => l.StartsWith($"connection {_clients[index].ConnectionId:x8} open ", StringComparison.Ordinal),
                Generous
            );
            return _clients[index];
        }

        public void Dispose()
        {
            Host.Dispose();
            foreach (SecureRawClient client in _clients)
            {
                client.Dispose();
            }

            _hostKey.Dispose();
        }
    }
}

// A HostEndpoint on its own thread whose links run the reference encoder over the simulated screen.
internal sealed class MediaHost : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Thread _thread;
    private int _linksCreated;
    private Exception? _runFailure;

    public MediaHost(
        IDatagramSocket socket,
        HostSecurity security,
        IMonotonicClock clock,
        IMediaThreadScheduling? scheduling,
        IStreamListener? listener = null,
        IReadinessWait? readiness = null,
        Func<IMediaLink, IMediaLink>? wrap = null
    )
    {
        Endpoint = new HostEndpoint(
            socket,
            () =>
            {
                Interlocked.Increment(ref _linksCreated);
                var screen = new SimulatedScreen(SystemClock.Instance);
                var link = new InProcessWorkerLink(
                    () => new SimulatedCapture(screen),
                    () => new ReferenceEncoder(screen.Clock, TimeSpan.Zero),
                    screen.Clock
                );
                return wrap is null ? link : wrap(link);
            },
            clock,
            Log,
            security,
            scheduling,
            listener,
            readiness
        );
        _thread = new Thread(() =>
        {
            try
            {
                Endpoint.Run(_stop.Token);
            }
#pragma warning disable CA1031 // Recorded for Dispose to fail the test on.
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

    public LogWriter Log { get; } = new();

    public HostEndpoint Endpoint { get; }

    public int LinksCreated => Volatile.Read(ref _linksCreated);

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
