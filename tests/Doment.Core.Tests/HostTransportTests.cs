using Doment.Core.Seams;
using Doment.Core.TestStream;
using Doment.Core.Transport;
using Doment.Core.Transport.Pacing;
using Doment.Protocol.Media;
using Doment.Simulation;

namespace Doment.Core.Tests;

public sealed class HostTransportTests
{
    private const long Frequency = 1_000_000_000;
    private const long Ms = Frequency / 1000;
    private const int Fps = 120;
    private const long Interval = Frequency / Fps;
    private const int Envelope = 32;

    // 20,000 kbit/s at 120 frames per second: 20,833 bytes a frame.
    private const int FixedFrameBytes = 20_833;

    private static StreamParameters Granted(bool fixedBitrate = false) => new(432_000, Fps, 64, 64, 20_000, 20_000, fixedBitrate);

    [Fact]
    public void SendsFramesPaced()
    {
        using var rig = new Rig(Granted());
        // Frame 10 is captured at 83.3 ms and frame 11 at 91.7 ms.
        rig.Run(91 * Ms);

        Assert.Equal(11, rig.Leases.Count);
        Assert.Equal(11, rig.Transport.FramesSent);
        Assert.All(
            rig.Packets,
            p => Assert.True(p.Type is MediaType.Media or MediaType.Timing, $"packet {p.Number} is {p.Type}")
        );
        Assert.All(rig.Packets, p => Assert.InRange(p.PlaintextBytes, 1, MediaLimits.MaxPlaintext));

        // The opening key frame leaves across its own frame interval.
        List<Packet> opening = rig.Media(0);
        Assert.True(opening[0].Key);
        Assert.Equal(Packetiser.Plan(rig.Leases[0].Bytes, 0.10, true).Packets, opening.Count);
        Assert.Equal(0, opening[0].At);
        Assert.InRange(opening[^1].At, Interval * 3 / 4, Interval + Ms);

        for (uint frame = 1; frame <= 10; frame++)
        {
            List<Packet> media = rig.Media(frame);
            Assert.Equal(Packetiser.Plan(rig.Leases[(int)frame].Bytes, 0.10, true).Packets, media.Count);
            Assert.False(media[0].Key);
            Assert.True(media[0].At >= frame * Frequency / Fps, $"frame {frame} left before its capture");
            Assert.True(media[^1].At - media[0].At >= Interval / 2, $"frame {frame} left in {media[^1].At - media[0].At} ns");
            // 1.5 × 2,500,000 bytes per second is 3,750 bytes a millisecond: ⌈3,750 / 1,200⌉ + 1 packets.
            Assert.All(
                media.GroupBy(p => p.At / Ms),
                millisecond => Assert.True(millisecond.Count() <= 5, $"frame {frame} sent {millisecond.Count()} in 1 ms")
            );
        }

        // Each frame's Timing follows its last packet, and its sent instant is that of the frame's last data shard: a
        // client can complete the frame from there on, before the parity shards have left.
        bool parityLeftLater = false;
        for (uint frame = 0; frame <= 10; frame++)
        {
            int last = rig.Packets.FindLastIndex(p => p.Type == MediaType.Media && p.Frame == frame);
            Packet timing = rig.Packets[last + 1];
            Assert.Equal((MediaType.Timing, frame, TimingOutcome.Sent), (timing.Type, timing.Frame, timing.Outcome));
            Assert.Equal(frame * Frequency / Fps, timing.CaptureNs);
            List<Packet> media = rig.Media(frame);
            long lastData = media[media[0].DataShards - 1].At;
            Assert.Equal(lastData, timing.SentNs);
            parityLeftLater |= lastData < rig.Packets[last].At;
        }

        Assert.True(parityLeftLater, "no frame's parity shards left after its data shards");

        rig.Transport.OnOutcome(11, TimingOutcome.Skipped, 11 * Interval, 0, rig.Now);
        var plaintext = new byte[MediaLimits.MaxPlaintext];
        Assert.True(rig.Transport.TryNextPacket(rig.Now, plaintext, out int length, out _));
        Assert.Equal(MediaRejection.None, MediaParser.Parse(plaintext.AsSpan(0, length), out MediaMessage skipped));
        Assert.Equal((MediaType.Timing, 11u, TimingOutcome.Skipped), (skipped.Type, skipped.Frame, skipped.Outcome));
        Assert.Equal(11 * Interval, skipped.CaptureNs);
        Assert.Equal(1, rig.Transport.CongestionSkips);
        Assert.False(rig.Transport.TryNextPacket(rig.Now, plaintext, out _, out long notBefore));
        Assert.Equal(long.MaxValue, notBefore);
    }

    [Fact]
    public void SkipsOnBacklog()
    {
        using var rig = new Rig(Granted()) { LinkKbps = 5000 };
        Assert.Equal(20_000, rig.Transport.SendTargetKbps);
        rig.Run(1000 * Ms);

        // 0.85 × the 5,000 kbit/s the Feedback shows arriving.
        Assert.InRange(rig.Transport.SendTargetKbps, 3500, 5000);
        Assert.Contains(rig.Leases, l => l.ExpectedSkip >= 2);
        foreach (Lease lease in rig.Leases)
        {
            int? skip = rig.Requests.Where(r => r.At == lease.At).Select(r => r.Request.Skip).SingleOrDefault(s => s is not null);
            Assert.Equal(lease.ExpectedSkip == 0 ? null : (int?)lease.ExpectedSkip, skip);
        }

        Assert.Contains(rig.Requests, r => r.Request is { Skip: not null, TargetKbps: not null });
        Assert.Equal(1u, rig.Requests[0].Request.Number);
        Assert.Equal(Enumerable.Range(1, rig.Requests.Count), rig.Requests.Select(r => (int)r.Request.Number));
        Assert.NotNull(rig.Requests[0].Request.TargetKbps);
        foreach ((_, EncoderRequest request, long sendTarget) in rig.Requests.Where(r => r.Request.TargetKbps is not null))
        {
            int frameBytes = Packetiser.MaxFrameBytes(sendTarget, Fps, 0.10, true, false);
            Assert.Equal((int)((long)frameBytes * 8 * Fps / 1000), request.TargetKbps);
        }

        // Nothing already encoded is dropped: every lease leaves whole.
        rig.Capturing = false;
        rig.Run(rig.Now + 500 * Ms);
        Assert.Equal(rig.Leases.Count, rig.Transport.FramesSent);
        foreach (Lease lease in rig.Leases)
        {
            Assert.Equal(Packetiser.Plan(lease.Bytes, 0.10, true).Packets, rig.Media(lease.Frame).Count);
        }

        Assert.True(rig.Skipped > 0);
        Assert.Equal(rig.Skipped, rig.Transport.CongestionSkips);
        Assert.Equal(rig.Skipped, rig.Packets.Count(p => p is { Type: MediaType.Timing, Outcome: TimingOutcome.Skipped }));
        Assert.Equal(rig.Leases.Count + rig.Skipped, rig.Packets.Count(p => p.Type == MediaType.Timing));
        // Timings and frames leave in frame order.
        List<uint> order = [.. rig.Packets.Select(p => p.Frame)];
        Assert.Equal(order.Order(), order);
    }

    [Fact]
    public void ParityFollowsLoss()
    {
        using var rig = new Rig(Granted()) { DropEvery = 20 };
        rig.Run(1500 * Ms);

        Packet early = rig.Media(1)[0];
        Assert.Equal((int)Math.Ceiling(early.DataShards * 0.10 - 1e-9), early.ParityShards);
        // 5% of the packets reported lost is r = 0.20; the measured fraction moves around 5% by a packet or two.
        List<Packet> late = [.. rig.Packets.Where(p => p.Type == MediaType.Media && p.At >= 1200 * Ms)];
        Assert.NotEmpty(late);
        Assert.All(
            late,
            p =>
            {
                Assert.InRange(p.ParityShards, (int)Math.Ceiling(p.DataShards * 0.19), (int)Math.Ceiling(p.DataShards * 0.21));
                Assert.True(p.ParityShards > (int)Math.Ceiling(p.DataShards * 0.10));
            }
        );

        using var tcp = new Rig(Granted(), errorCorrection: false) { DropEvery = 20 };
        tcp.Run(1500 * Ms);
        Assert.Contains(tcp.Packets, p => p.Type == MediaType.Media && p.At >= 1200 * Ms);
        Assert.All(tcp.Packets.Where(p => p.Type == MediaType.Media), p => Assert.Equal(0, p.ParityShards));
        Assert.Equal(0, tcp.Transport.FixedTotalKbps);
    }

    [Fact]
    public void RecoverDrawsRequest()
    {
        using var rig = new Rig(Granted());
        rig.Run(30 * Interval + 2 * Ms);
        Assert.Equal(30u, rig.Leases[^1].Frame);
        Assert.DoesNotContain(rig.Requests, r => r.Request.RecoverFrom is not null || r.Request.KeyFrame);

        var plaintext = new byte[MediaLimits.MaxPlaintext];
        int length = MediaWriter.WriteRecover(plaintext, 30, 28, 30);
        Assert.Equal(MediaRejection.None, MediaParser.Parse(plaintext.AsSpan(0, length), out MediaMessage recover));
        rig.Transport.OnRecover(recover, rig.Now);
        rig.TakeRequests();
        rig.Run(rig.Now + 3 * Interval);

        EncoderRequest request = Assert.Single(rig.Requests, r => r.Request.RecoverFrom is not null).Request;
        Assert.Equal(28u, request.RecoverFrom);
        Assert.False(request.KeyFrame);
        Lease answer = Assert.Single(rig.Leases, l => l.Kind == FrameKind.Recovery);
        Assert.Equal(31u, answer.Frame);
        Assert.All(rig.Media(31), p => Assert.Equal((true, 28u), (p.Recovery, p.Reference)));
        Assert.Equal(1, rig.Transport.RecoveryFrames);
        Assert.Equal(0, rig.Transport.KeyFrames);
    }

    [Fact]
    public void FixedTarget()
    {
        int atTenth = Total(Packetiser.Plan(FixedFrameBytes, 0.10, true));
        int atFifth = Total(Packetiser.Plan(FixedFrameBytes, 0.20, true));
        Assert.Equal(23_245, atTenth);

        using var congested = new Rig(Granted(fixedBitrate: true)) { LinkKbps = 5000 };
        Assert.Equal(atTenth, congested.Transport.FixedTotalKbps);
        Assert.Equal(atTenth, congested.Transport.SendTargetKbps);
        congested.Run(1000 * Ms);
        // The encoder target stays at the fixed bitrate while the send target follows the path.
        Assert.Equal(20_000, congested.Requests[0].Request.TargetKbps);
        Assert.All(congested.Requests.Skip(1), r => Assert.Null(r.Request.TargetKbps));
        Assert.Contains(congested.Requests, r => r.Request.Skip is not null);
        Assert.InRange(congested.Transport.SendTargetKbps, 3500, 5000);
        Assert.Equal(atTenth, congested.Transport.FixedTotalKbps);
        Assert.All(congested.Leases.Where(l => l.Kind == FrameKind.Delta), l => Assert.Equal(FixedFrameBytes, l.Bytes));

        using var lossy = new Rig(Granted(fixedBitrate: true)) { DropEvery = 20 };
        lossy.Run(4000 * Ms);
        Assert.Equal(atFifth, lossy.Transport.FixedTotalKbps);
        Assert.True(atFifth > atTenth);
        // The controller's cap followed the fixed total up.
        Assert.Equal(atFifth, lossy.Transport.SendTargetKbps);
        Assert.Equal(20_000, lossy.Requests[0].Request.TargetKbps);
        Assert.All(lossy.Requests.Skip(1), r => Assert.Null(r.Request.TargetKbps));

        static int Total(FramePlan plan) => (int)Math.Ceiling(plan.SealedBytes * Fps * 8 / 1000.0);
    }

    [Fact]
    public void SkipsOnSendBuffer()
    {
        // The buffer drains 10,000 kbit/s, 1,250 bytes a millisecond: one frame interval is 10,416 bytes.
        const int Drain = 1250;
        double interval = (double)Drain * Interval / Ms;
        using var rig = new Rig(Granted(), errorCorrection: false) { DrainBytesPerMs = Drain };

        rig.Run(500 * Ms);
        int first = rig.Leases.Count;
        Assert.Contains(rig.Leases, l => l.Reported > 2 * interval);
        AssertBufferSkips(rig, 0);

        // A requested skip also cuts the target to 0.85 of the measured drain rate, and leaves with it.
        Assert.InRange(rig.Transport.SendTargetKbps, 8_300, 8_700);
        Assert.True(rig.Requests.First(r => r.Request.Skip is not null).Request.TargetKbps < 10_000);

        // The buffer empties while nothing is sent, then stays empty while the target climbs back to the request, its
        // frames growing to two frame intervals at the measured rate: no skip is requested, and the time does not count
        // toward the rate.
        rig.Capturing = false;
        rig.Run(rig.Now + 100 * Ms);
        rig.DrainBytesPerMs = int.MaxValue;
        rig.Capturing = true;
        int empty = rig.Leases.Count;
        long emptyFrom = rig.Now;
        for (int second = 0; second < 120 && rig.Transport.SendTargetKbps < 20_000; second++)
        {
            rig.Run(rig.Now + 1000 * Ms);
        }

        Assert.Equal(20_000, rig.Transport.SendTargetKbps);
        Assert.All(rig.Leases.Skip(empty), l => Assert.Equal(0, l.Reported));
        Assert.DoesNotContain(rig.Requests, r => r.At >= emptyFrom && r.Request.Skip is not null);
        Assert.True(rig.Leases.Count - empty > 100);

        rig.DrainBytesPerMs = Drain;
        int refilled = rig.Leases.Count;
        rig.Run(rig.Now + 300 * Ms);
        Assert.Contains(rig.Leases.Skip(refilled), l => l.Reported > interval);
        AssertBufferSkips(rig, refilled);
        Assert.InRange(rig.Transport.SendTargetKbps, 8_300, 8_700);

        Assert.True(rig.Skipped > 0);
        Assert.Equal(rig.Skipped, rig.Transport.CongestionSkips);
        Assert.True(first > 0);

        void AssertBufferSkips(Rig from, int start)
        {
            foreach (Lease lease in from.Leases.Skip(start))
            {
                FramePlan plan = Packetiser.Plan(lease.Bytes, 0, false);
                double intervals = (lease.Reported + plan.SealedBytes + StreamTransport.PrefixBytes * plan.Packets) / interval;

                // The measured rate is the rig's 1,250 bytes a millisecond, but the transport computes its interval from
                // sums, so a backlog within a hundredth of a whole number of intervals may round either way.
                if (Math.Abs(intervals - Math.Round(intervals)) < 0.01)
                {
                    continue;
                }

                int expected = lease.Reported > 0 && intervals > 1 ? (int)Math.Floor(intervals) - 1 : 0;
                int? skip = from
                    .Requests.Where(r => r.At == lease.At)
                    .Select(r => r.Request.Skip)
                    .SingleOrDefault(s => s is not null);
                Assert.Equal(expected == 0 ? null : (int?)expected, skip);
            }
        }
    }

    private readonly record struct Packet(
        ulong Number,
        long At,
        MediaType Type,
        int PlaintextBytes,
        uint Frame,
        bool Key,
        bool Recovery,
        uint Reference,
        int DataShards,
        int ParityShards,
        TimingOutcome Outcome,
        long CaptureNs,
        long SentNs
    );

    // ExpectedSkip: what a skip test fed the same admissions and send targets gives at this lease. Reported: the send
    // buffer's occupancy the transport was last told.
    private readonly record struct Lease(uint Frame, FrameKind Kind, int Bytes, long At, int ExpectedSkip, long Reported);

    // A capture loop over a reference encoder that reads the transport's requests, a link to the client and a client
    // that answers with Feedback, on a virtual clock.
    private sealed class Rig : IDisposable
    {
        private readonly ReferenceEncoder _encoder = new(new ManualClock(), TimeSpan.Zero);
        private readonly EncoderRequests _requests = new();
        private readonly FeedbackBuilder _builder = new(Frequency);
        private readonly SkipTest _mirror = new(Frequency);
        private readonly Queue<(long At, ulong Number)> _arrivals = new();
        private readonly byte[] _frame;
        private readonly byte[] _plaintext = new byte[MediaLimits.MaxPlaintext];
        private readonly bool _errorCorrection;
        private long _mirrorTarget = -1;
        private long _linkFree;
        private ulong _packets;
        private uint _nextFrame;
        private long _queued;
        private long _reported;
        private long _queueTick = -1;

        public Rig(StreamParameters granted, bool errorCorrection = true)
        {
            int maxFrameBytes = 4 * (int)(granted.MaxBitrateKbps * 125 / granted.FramesPerSecond);
            _frame = new byte[maxFrameBytes];
            _errorCorrection = errorCorrection;
            Transport = new HostTransport(new HostTransportSettings(granted, errorCorrection, Frequency, maxFrameBytes));
            Assert.Equal(CodecStatus.Ok, _encoder.Start(new VideoFormat(64, 64, granted.FramesPerSecond)));
            SyncMirror();
        }

        public HostTransport Transport { get; }

        public long Now { get; private set; }

        public List<Packet> Packets { get; } = [];

        public List<(long At, EncoderRequest Request, long SendTarget)> Requests { get; } = [];

        public List<Lease> Leases { get; } = [];

        public int Skipped { get; private set; }

        public bool Capturing { get; set; } = true;

        // The link to the client carries this rate behind an unbounded queue; 0 carries everything at once.
        public int LinkKbps { get; set; }

        // Every packet whose number divides by this is lost; 0 loses none.
        public int DropEvery { get; set; }

        // The TCP send buffer drains this much each millisecond and is reported to the transport then.
        public int? DrainBytesPerMs { get; set; }

        public List<Packet> Media(uint frame) => [.. Packets.Where(p => p.Type == MediaType.Media && p.Frame == frame)];

        public void Run(long until)
        {
            while (true)
            {
                if (DrainBytesPerMs is { } drain && Now % Ms == 0 && Now != _queueTick)
                {
                    _queueTick = Now;
                    _queued -= Math.Min(_queued, drain);
                    _reported = _queued;
                    Transport.SetQueuedBytes((int)_queued, Now);
                }

                while (_nextFrame * Frequency / Fps <= Now)
                {
                    if (Capturing)
                    {
                        Capture();
                    }
                    else
                    {
                        _nextFrame++;
                    }
                }

                while (_arrivals.TryPeek(out (long At, ulong Number) arrival) && arrival.At <= Now)
                {
                    _arrivals.Dequeue();
                    _builder.Arrived(arrival.Number, arrival.At);
                }

                while (_builder.TryWrite(Now, _plaintext, out int written))
                {
                    Assert.Equal(
                        MediaRejection.None,
                        MediaParser.Parse(_plaintext.AsSpan(0, written), out MediaMessage feedback)
                    );
                    Transport.OnFeedback(feedback, Now);
                    SyncMirror();
                }

                long notBefore;
                while (Transport.TryNextPacket(Now, _plaintext, out int length, out notBefore))
                {
                    Sent(length);
                }

                SyncMirror();
                if (Now >= until)
                {
                    return;
                }

                long next = Math.Min(until, (Now / Ms + 1) * Ms);
                next = Math.Min(next, notBefore);
                next = Math.Min(next, (_nextFrame * Frequency + Fps - 1) / Fps);

                if (_arrivals.TryPeek(out (long At, ulong Number) following))
                {
                    next = Math.Min(next, following.At);
                }

                Now = Math.Max(next, Now + 1);
            }
        }

        public void Dispose() => _encoder.Dispose();

        private void Capture()
        {
            uint frame = _nextFrame++;
            long captured = frame * Frequency / Fps;
            Assert.True(Transport.HasRoom, $"no room for frame {frame}");
            if (_requests.TrySkip(out uint skipNumber))
            {
                Skipped++;
                Transport.OnOutcome(frame, TimingOutcome.Skipped, captured, skipNumber, Now);
                TakeRequests();
                return;
            }

            FrameDirective directive = _requests.Directive(out uint number);
            Assert.Equal(
                CodecStatus.Ok,
                _encoder.Encode(
                    new CapturedFrame(frame, captured, 64, 64, new Surface()),
                    directive,
                    _frame,
                    out EncodedFrame encoded
                )
            );
            _requests.Used(encoded.Kind);

            FramePlan plan = Packetiser.Plan(encoded.Written, _errorCorrection ? 0.10 : 0, _errorCorrection);
            if (frame == 0)
            {
                _mirror.Exclude();
            }

            _mirror.Admit(plan.SealedBytes, Now);
            Transport.OnLease(
                frame,
                encoded.Kind,
                encoded.Reference,
                number,
                captured,
                Now,
                _frame.AsSpan(0, encoded.Written),
                Now
            );
            Leases.Add(new Lease(frame, encoded.Kind, encoded.Written, Now, _mirror.SkipFor(Interval, Now), _reported));
            TakeRequests();
        }

        // The capture loop hands the transport's requests to the encoder after each frame it reports.
        public void TakeRequests()
        {
            while (Transport.TryTakeRequest(Now, out EncoderRequest request))
            {
                Requests.Add((Now, request, Transport.SendTargetBytesPerSecond));
                _requests.Merge(request);
            }
        }

        private void Sent(int length)
        {
            ulong number = ++_packets;
            Assert.Equal(MediaRejection.None, MediaParser.Parse(_plaintext.AsSpan(0, length), out MediaMessage message));
            bool media = message.Type == MediaType.Media;
            Packets.Add(
                new Packet(
                    number,
                    Now,
                    message.Type,
                    length,
                    message.Frame,
                    media && message.Key,
                    media && message.Recovery,
                    media ? message.Reference : 0,
                    media ? message.DataShards : 0,
                    media ? message.ParityShards : 0,
                    media ? TimingOutcome.Sent : message.Outcome,
                    media ? 0 : message.CaptureNs,
                    media ? 0 : message.SentNs
                )
            );
            int sealedBytes = length + Envelope;
            Transport.Sent(number, sealedBytes, Now);
            _queued += sealedBytes;
            if (DropEvery > 0 && number % (ulong)DropEvery == 0)
            {
                return;
            }

            long arrives = Now;
            if (LinkKbps > 0)
            {
                _linkFree = Math.Max(_linkFree, Now) + sealedBytes * 8L * Frequency / (LinkKbps * 1000L);
                arrives = _linkFree;
            }

            _arrivals.Enqueue((arrives + Ms, number));
        }

        private void SyncMirror()
        {
            long target = Transport.SendTargetBytesPerSecond;
            if (target != _mirrorTarget)
            {
                _mirrorTarget = target;
                _mirror.SetTarget(target, Now);
            }
        }

        private sealed class Surface : IFrameSurface;
    }
}
