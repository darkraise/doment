using Doment.Core.Seams;
using Doment.Core.Timing;
using Doment.Core.Transport.Congestion;
using Doment.Core.Transport.ErrorCorrection;
using Doment.Core.Transport.Pacing;
using Doment.Protocol.Media;

namespace Doment.Core.Transport;

// MaxFrameBytes: a key frame at the granted maximum bitrate and frame rate, the size of a ring slot.
public readonly record struct HostTransportSettings(
    StreamParameters Granted,
    bool ErrorCorrection,
    long Frequency,
    int MaxFrameBytes
);

// The host's side of one session's media (spec sections 3 to 6 and 8): leases and outcomes in, paced Media and
// Timing plaintexts and encoder requests out. Single-threaded; every time is a tick count of the caller's clock.
public sealed class HostTransport
{
    // Beside the frame being sent: the ring's slot count.
    private const int FrameSlots = 8;
    private const int Entries = 64;
    private const int HistoryPackets = 16_384;
    private const int DrainBins = 100;
    private const uint NoFrame = 0xFFFF_FFFF;

    private readonly HostTransportSettings _settings;
    private readonly int _fps;
    private readonly long _frequency;
    private readonly long _interval;
    private readonly bool _fixed;

    private readonly Packetiser _packetiser;
    private readonly Pacer _pacer;
    private readonly SkipTest _skipTest;
    private readonly SendHistory _history;
    private readonly CongestionController _controller;
    private readonly RecoveryResponder _responder;
    private readonly PacketFate[] _fates = new PacketFate[MediaLimits.MaxFeedbackCount];

    private readonly Entry[] _entries = new Entry[Entries];
    private readonly byte[][] _slots = new byte[FrameSlots][];
    private readonly int[] _freeSlots = new int[FrameSlots];
    private int _freeSlotCount = FrameSlots;
    private int _head;
    private int _count;

    private bool _sending;
    private Entry _current;
    private int _packetSealedBytes;
    private int _dataShards;
    private int _handedOut;
    private long _sentAt = -1;
    private bool _opened;

    private double _parityShare;
    private long _appliedTarget = -1;
    private bool _sentSinceHeard;

    private uint _nextRequest = 1;
    private int _pendingSkip;
    private bool _targetRequested;
    private long _sizedTarget = -1;
    private double _sizedShare = -1;
    private int _sizedFrameBytes;
    private int _requestedFrameBytes = -1;

    private readonly long[] _drainTicks = new long[DrainBins];
    private readonly long[] _drainBytes = new long[DrainBins];
    private readonly long _drainBinTicks;
    private int _drainBin;
    private long _drainTotalTicks;
    private long _drainTotalBytes;
    private bool _queuedKnown;
    private long _queuedBytes;
    private long _queuedAt;
    private long _sentSinceQueued;

    public HostTransport(HostTransportSettings settings)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(settings.Frequency, 1000);
        ArgumentOutOfRangeException.ThrowIfLessThan(settings.Granted.FramesPerSecond, (ushort)1);
        _settings = settings;
        _fps = settings.Granted.FramesPerSecond;
        _frequency = settings.Frequency;
        _interval = _frequency / _fps;
        _fixed = settings.Granted.Fixed;
        _drainBinTicks = _frequency / DrainBins;

        _packetiser = new Packetiser(new ReedSolomon(), settings.MaxFrameBytes);
        _pacer = new Pacer(_frequency);
        _skipTest = new SkipTest(_frequency);
        _history = new SendHistory(HistoryPackets, _frequency);
        _responder = new RecoveryResponder(_frequency);
        for (int i = 0; i < FrameSlots; i++)
        {
            _slots[i] = new byte[settings.MaxFrameBytes];
            _freeSlots[i] = i;
        }

        _parityShare = settings.ErrorCorrection ? Packetiser.ParityShare(0) : 0;
        FixedTotalKbps = _fixed ? FixedTotal() : 0;
        _controller = new CongestionController(
            new CongestionSettings(
                (int)settings.Granted.BitrateKbps,
                (int)settings.Granted.MaxBitrateKbps,
                _fixed,
                FixedTotalKbps
            ),
            _frequency
        );
        ApplyTarget(0);
    }

    public long CongestionSkips { get; private set; }

    public long KeyFrames => _responder.KeyFrames;

    public long RecoveryFrames => _responder.RecoveryFrames;

    public long FramesSent { get; private set; }

    // The fixed bitrate with its current parity and envelopes; 0 when the session is not fixed.
    public int FixedTotalKbps { get; private set; }

    public int SendTargetKbps => _controller.SendTargetKbps;

    public long SendTargetBytesPerSecond => _controller.SendTargetBytesPerSecond;

    // False while another lease or outcome would not fit; the caller leaves it in the ring, where a full ring drops.
    public bool HasRoom => _count < Entries && (_freeSlotCount > 0 || (!_sending && _count == 0));

    public void OnLease(
        uint frame,
        FrameKind kind,
        uint reference,
        uint requestNumber,
        long captureTicks,
        long encodedTicks,
        ReadOnlySpan<byte> bytes,
        long now
    )
    {
        if (bytes.IsEmpty || bytes.Length > _settings.MaxFrameBytes)
        {
            throw new ArgumentException($"a frame is 1 to {_settings.MaxFrameBytes} bytes", nameof(bytes));
        }

        if (!HasRoom)
        {
            throw new InvalidOperationException("the transport has no room for another frame");
        }

        _responder.Encoded(frame, kind, reference, requestNumber, now);
        FramePlan plan = Packetiser.Plan(bytes.Length, _parityShare, _settings.ErrorCorrection);
        if (!_opened)
        {
            // The opening frame is left out of the skip test (spec section 5).
            _skipTest.Exclude();
        }

        _skipTest.Admit(plan.SealedBytes, now);
        var entry = new Entry
        {
            Frame = frame,
            Kind = kind,
            Reference = reference,
            CaptureTicks = captureTicks,
            EncodedTicks = encodedTicks,
            Length = bytes.Length,
            ParityShare = _parityShare,
            Slot = -1,
        };
        if (!_sending && _count == 0)
        {
            Load(entry, bytes, now);
        }
        else
        {
            entry.Slot = _freeSlots[--_freeSlotCount];
            bytes.CopyTo(_slots[entry.Slot]);
            Enqueue(entry);
        }

        int skip = _skipTest.SkipFor(_interval, now);
        if (!_settings.ErrorCorrection)
        {
            int buffered = SendBufferSkip(plan.SealedBytes + StreamTransport.PrefixBytes * plan.Packets);
            if (buffered > 0)
            {
                _controller.OnSendBufferSkip((double)_drainTotalBytes * _frequency / _drainTotalTicks, now);
                ApplyTarget(now);
            }

            skip = Math.Max(skip, buffered);
        }

        if (skip > 0)
        {
            _pendingSkip = skip;
        }
    }

    public void OnOutcome(uint frame, TimingOutcome outcome, long captureTicks, uint requestNumber, long now)
    {
        if (outcome == TimingOutcome.Sent)
        {
            throw new ArgumentException("an outcome names a frame that produced no lease", nameof(outcome));
        }

        if (_count == Entries)
        {
            throw new InvalidOperationException("the transport has no room for another outcome");
        }

        // The request number matters on a lease only: the responder treats a loss as answered when a lease shows it.
        _ = requestNumber;
        _ = now;
        if (outcome == TimingOutcome.Skipped)
        {
            CongestionSkips++;
        }

        Enqueue(
            new Entry
            {
                Frame = frame,
                Outcome = outcome,
                CaptureTicks = captureTicks,
                Slot = -1,
            }
        );
    }

    public void OnFeedback(in MediaMessage feedback, long now)
    {
        int count = _history.Apply(feedback, _fates);
        ReadOnlySpan<PacketFate> fates = _fates.AsSpan(0, count);
        _controller.OnFates(fates, _history.LossFraction(now), now);
        foreach (ref readonly PacketFate fate in fates)
        {
            if (!fate.Lost)
            {
                _sentSinceHeard = false;
                break;
            }
        }

        _responder.OnNewestDecoded(feedback.NewestDecoded == NoFrame ? null : feedback.NewestDecoded, now);
        if (_settings.ErrorCorrection)
        {
            _parityShare = Packetiser.ParityShare(_history.LossFraction(now));
            if (_fixed)
            {
                int total = FixedTotal();
                if (total != FixedTotalKbps)
                {
                    FixedTotalKbps = total;
                    _controller.SetFixedTotalKbps(total);
                }
            }
        }

        ApplyTarget(now);
    }

    public void OnRecover(in MediaMessage recover, long now) => _responder.OnRecover(recover, now);

    // A Timing for each outcome and each sent frame, in frame order, and the frames' Media packets as the pacer
    // allows. False with `notBefore` when the pacer holds the next packet, or long.MaxValue when nothing is queued.
    public bool TryNextPacket(long now, Span<byte> plaintext, out int length, out long notBefore)
    {
        _controller.OnTick(_sentSinceHeard, now);
        ApplyTarget(now);
        notBefore = now;
        while (true)
        {
            if (_sending)
            {
                // The frame's first packets are its data shards, and a client can complete it once the last of them
                // arrives: that instant is its sent instant, not the one after its parity shards.
                if (_sentAt < 0 && _handedOut >= _dataShards)
                {
                    _sentAt = now;
                }

                if (_packetiser.Remaining == 0)
                {
                    length = MediaWriter.WriteTiming(
                        plaintext,
                        _current.Frame,
                        TimingOutcome.Sent,
                        Nanoseconds.FromTicks(_current.CaptureTicks, _frequency),
                        Nanoseconds.FromTicks(_current.EncodedTicks, _frequency),
                        Nanoseconds.FromTicks(_sentAt, _frequency)
                    );
                    _sending = false;
                    FramesSent++;
                    return true;
                }

                if (!_pacer.CanSend(_packetSealedBytes, now, out notBefore))
                {
                    length = 0;
                    return false;
                }

                _packetiser.TryNext(plaintext, out length);
                _handedOut++;
                _pacer.Sent(_packetSealedBytes, now);
                return true;
            }

            if (_count == 0)
            {
                length = 0;
                notBefore = long.MaxValue;
                return false;
            }

            Entry entry = _entries[_head];
            _head = (_head + 1) % Entries;
            _count--;
            if (entry.Slot < 0)
            {
                length = MediaWriter.WriteTiming(
                    plaintext,
                    entry.Frame,
                    entry.Outcome,
                    Nanoseconds.FromTicks(entry.CaptureTicks, _frequency),
                    0,
                    0
                );
                return true;
            }

            Load(entry, _slots[entry.Slot].AsSpan(0, entry.Length), now);
            _freeSlots[_freeSlotCount++] = entry.Slot;
        }
    }

    // Every sealed packet of the connection, from either host thread: Feedback is matched against them all.
    public void Sent(ulong packetNumber, int sealedBytes, long now)
    {
        _history.Sent(packetNumber, sealedBytes, now);
        _sentSinceHeard = true;
        _sentSinceQueued += sealedBytes;
    }

    public bool TryTakeRequest(long now, out EncoderRequest request)
    {
        int? target = null;
        if (_fixed)
        {
            if (!_targetRequested)
            {
                target = (int)_settings.Granted.BitrateKbps;
            }
        }
        else
        {
            long sendTarget = _controller.SendTargetBytesPerSecond;
            if (sendTarget != _sizedTarget || _parityShare != _sizedShare)
            {
                _sizedTarget = sendTarget;
                _sizedShare = _parityShare;
                _sizedFrameBytes = Packetiser.MaxFrameBytes(
                    sendTarget,
                    _fps,
                    _parityShare,
                    _settings.ErrorCorrection,
                    keyFrame: false
                );
            }

            if (_sizedFrameBytes != _requestedFrameBytes)
            {
                target = Math.Max(1, (int)((long)_sizedFrameBytes * 8 * _fps / 1000));
            }
        }

        int? skip = _pendingSkip > 0 ? _pendingSkip : null;
        bool answering = _responder.TryTakeRequest(now, _nextRequest, out EncoderRequest answer);
        if (target is null && skip is null && !answering)
        {
            request = default;
            return false;
        }

        request = new EncoderRequest(_nextRequest++, target, skip, answer.RecoverFrom, answer.KeyFrame);
        _pendingSkip = 0;
        _targetRequested = true;
        _requestedFrameBytes = _sizedFrameBytes;
        return true;
    }

    public bool TryTakeRateChange(out RateChange change) => _controller.TryTakeRateChange(out change);

    // The TCP send buffer's occupancy (spec section 8). What drained since the last call is the last occupancy plus
    // what was sent since, less this one. The time between counts only when the buffer was not empty at both calls: a
    // call that finds it empty cannot tell when it emptied, and counting that time reads the rate low.
    public void SetQueuedBytes(int bytes, long now)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        if (_queuedKnown && _queuedBytes > 0 && bytes > 0 && now > _queuedAt)
        {
            long drained = Math.Max(0, _queuedBytes + _sentSinceQueued - bytes);
            if (_drainTicks[_drainBin] >= _drainBinTicks)
            {
                _drainBin = (_drainBin + 1) % DrainBins;
                _drainTotalTicks -= _drainTicks[_drainBin];
                _drainTotalBytes -= _drainBytes[_drainBin];
                _drainTicks[_drainBin] = 0;
                _drainBytes[_drainBin] = 0;
            }

            _drainTicks[_drainBin] += now - _queuedAt;
            _drainBytes[_drainBin] += drained;
            _drainTotalTicks += now - _queuedAt;
            _drainTotalBytes += drained;
        }

        _queuedKnown = true;
        _queuedBytes = bytes;
        _queuedAt = now;
        _sentSinceQueued = 0;
    }

    // The TCP skip count (spec sections 5 and 8): the send buffer with the leased frame's records in it, in whole frame
    // intervals at the buffer's measured drain rate, less one. An empty buffer asks for nothing whatever the frame's
    // size: the last frame drained inside its interval, and the measured rate may be older than the path, since time
    // with an empty buffer does not count toward it.
    private int SendBufferSkip(int leased)
    {
        if (_drainTotalTicks == 0 || _queuedBytes == 0)
        {
            return 0;
        }

        double interval = (double)_drainTotalBytes * _interval / _drainTotalTicks;
        double backlog = (double)_queuedBytes + leased;
        if (interval <= 0 || backlog <= interval)
        {
            return 0;
        }

        return (int)Math.Min(int.MaxValue, Math.Floor(backlog / interval) - 1);
    }

    private int FixedTotal()
    {
        int frameBytes = (int)(_settings.Granted.BitrateKbps * 1000L / (8 * _fps));
        long sealedBytes = Packetiser.Plan(frameBytes, _parityShare, _settings.ErrorCorrection).SealedBytes;
        return (int)((sealedBytes * _fps * 8 + 999) / 1000);
    }

    private void ApplyTarget(long now)
    {
        long target = _controller.SendTargetBytesPerSecond;
        if (target != _appliedTarget)
        {
            _appliedTarget = target;
            _pacer.SetRate(target);
            _skipTest.SetTarget(target, now);
        }
    }

    private void Enqueue(in Entry entry)
    {
        _entries[(_head + _count) % Entries] = entry;
        _count++;
    }

    private void Load(in Entry entry, ReadOnlySpan<byte> bytes, long now)
    {
        _packetiser.Load(entry.Frame, bytes, entry.Kind, entry.Reference, entry.ParityShare, _settings.ErrorCorrection);
        FramePlan plan = Packetiser.Plan(bytes.Length, entry.ParityShare, _settings.ErrorCorrection);
        _packetSealedBytes = Packetiser.EnvelopeBytes + MediaLimits.MediaHeaderBytes + plan.ShardBytes;
        if (!_opened)
        {
            _opened = true;
            _pacer.OpeningFrame(plan.SealedBytes, _interval, now);
        }

        _current = entry;
        _dataShards = plan.Shards;
        _handedOut = 0;
        _sentAt = -1;
        _sending = true;
    }

    private struct Entry
    {
        public uint Frame;
        public FrameKind Kind;
        public uint Reference;
        public TimingOutcome Outcome;
        public long CaptureTicks;
        public long EncodedTicks;
        public int Length;
        public double ParityShare;

        // The frame's buffer; below 0 for an outcome and for the frame loaded straight into the packetiser.
        public int Slot;
    }
}
