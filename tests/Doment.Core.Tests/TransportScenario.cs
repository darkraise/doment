using System.Buffers.Binary;
using Doment.Core.Seams;
using Doment.Core.TestStream;
using Doment.Core.Transport;
using Doment.Protocol.Media;
using Doment.Simulation;

namespace Doment.Core.Tests;

public sealed record ScenarioSettings
{
    public int FramesPerSecond { get; init; } = 120;

    public int Frames { get; init; } = 600;

    public int BitrateKbps { get; init; } = 20000;

    public int MaxBitrateKbps { get; init; } = 20000;

    public LinkProfile Down { get; init; } = LinkProfile.Default;

    public LinkProfile Up { get; init; } = LinkProfile.Default;

    public ulong Seed { get; init; } = 1;

    // True drops the packet before it reaches its link.
    public Func<ScenarioPacket, bool>? Drop { get; init; }

    // Every packet sent in one of these spans, either way, is dropped.
    public IReadOnlyList<(TimeSpan From, TimeSpan To)> Outages { get; init; } = [];

    // Records each side enqueues on its control stream, spread evenly over the run; the client's last is followed by
    // a Bye. Their Control datagrams share the links and the packet numbers.
    public int ControlRecords { get; init; }

    // BitrateKbps is a fixed bitrate: the encoder target stays there.
    public bool Fixed { get; init; }

    // The down link's rate from each time on; the rest of its profile stays as Down gives it.
    public IReadOnlyList<(TimeSpan At, int RateKbps)> Capacity { get; init; } = [];

    // Null is ConstantSizes. Called once per run.
    public Func<IFrameSizes>? Sizes { get; init; }

    // Capture metadata the encoder is started with and every captured frame carries.
    public int Width { get; init; } = 64;

    public int Height { get; init; } = 64;
}

public readonly record struct ScenarioPacket(
    ulong Number,
    bool Down,
    long SentAt,
    MediaType Type,
    uint Frame,
    bool Key,
    bool Recovery
);

// One sealed packet of a run, in send order. DeliveredAt is 0 for a dropped packet; Frame is a Media or Timing packet's,
// Key, Recovery, Reference and Parity (a parity shard) a Media packet's. Bytes is the sealed size.
public readonly record struct TracePacket(
    ulong Number,
    bool Down,
    long SentAt,
    long DeliveredAt,
    bool Dropped,
    MediaType Type,
    uint Frame,
    bool Key,
    bool Recovery,
    uint Reference,
    int Bytes,
    bool Parity
);

public readonly record struct HostCounters(
    long FramesSent,
    long CongestionSkips,
    long KeyFrames,
    long RecoveryFrames,
    int FixedTotalKbps
);

public readonly record struct ClientCounters(
    long ReferenceLost,
    long LostInNetwork,
    long FecRecoveredFrames,
    long KeyFrames,
    long RecoveryFrames,
    long MediaInconsistent,
    long MediaStale
);

// One frame as the client handed it to the sink, read from the frame's header.
public readonly record struct DecodedRecord(uint Frame, FrameKind Kind, uint Reference);

// Times are nanoseconds. SendTargetKbps is sampled every 10 ms while frames are captured. CaptureToReceive has one
// entry per presented frame: from its capture to the moment the client could decode it, which is the arrival of the
// packet that completed it unless the frame waited for its reference. HostAllocatedBytes and ClientAllocatedBytes hold,
// per frame interval, the bytes allocated inside calls to that side's transport core. Unverified counts frames the
// reference sink refused. HostRecords and ClientRecords are the numbers of the control records each side's control
// stream delivered, in the order it delivered them. EncoderTargetsKbps holds every target the host requested of the
// encoder, in order. DecodeOrder holds every frame the client handed to the sink, in that order. EncodedToDecodable
// has one entry per presented frame and equals CaptureToReceive, as the encoder takes no virtual time. Corrupt,
// OrderBroken and TimingBroken are the sink's counters; CaptureMismatch counts verified frames whose capture instant
// in the sink differs from the one the host stamped.
public sealed record ScenarioResult(
    IReadOnlyList<TracePacket> PacketTrace,
    IReadOnlyList<uint> Presented,
    IReadOnlyList<int> SendTargetKbps,
    IReadOnlyList<long> CaptureToReceive,
    IReadOnlyList<long> HostAllocatedBytes,
    IReadOnlyList<long> ClientAllocatedBytes,
    int Unverified,
    HostCounters Host,
    ClientCounters Client,
    IReadOnlyList<uint> HostRecords,
    IReadOnlyList<uint> ClientRecords,
    bool ByeDelivered,
    IReadOnlyList<int> EncoderTargetsKbps,
    IReadOnlyList<DecodedRecord> DecodeOrder,
    IReadOnlyList<long> EncodedToDecodable,
    long Corrupt,
    long OrderBroken,
    long TimingBroken,
    long CaptureMismatch
);

// Steps a host transport fed by a reference encoder's capture loop and a client transport that presents every
// decodable frame at once, over one link model per direction, on a virtual clock (spec section 11). Packets are not
// sealed: a packet's sealed size is its plaintext and the 32-byte envelope, and its number counts from 1 per direction.
public sealed class TransportScenario(ScenarioSettings settings)
{
    public const long Frequency = 1_000_000_000;

    public ScenarioResult Run()
    {
        using var run = new Runner(settings);
        return run.Execute();
    }

    private readonly record struct Delivery(ulong Number, byte[] Bytes, int Length);

    private sealed class Runner : IDisposable
    {
        private const long Ms = Frequency / 1000;
        private const int Envelope = 32;

        private readonly int _fps;
        private readonly int _frames;
        private readonly HostTransport _host;
        private readonly ClientTransport _client;
        private readonly ReferenceEncoder _encoder;
        private readonly EncoderRequests _requests = new();
        private readonly VerifyingSink _sink = new(SinkChecks.All);
        private readonly LinkModel _down;
        private readonly LinkModel _up;
        private readonly ScenarioSettings _settings;
        private readonly ControlStream _hostControl = new(Frequency);
        private readonly ControlStream _clientControl = new(Frequency);
        private readonly byte[] _record = new byte[MediaLimits.MaxPlaintext];
        private readonly List<uint> _hostRecords = [];
        private readonly List<uint> _clientRecords = [];
        private int _hostEnqueued;
        private int _clientEnqueued;
        private bool _byeEnqueued;
        private bool _byeDelivered;
        private readonly PriorityQueue<Delivery, (long At, ulong Number)> _toClient = new();
        private readonly PriorityQueue<Delivery, (long At, ulong Number)> _toHost = new();
        private readonly Stack<byte[]> _buffers = new();
        private readonly byte[] _frame;
        private readonly byte[] _plaintext = new byte[MediaLimits.MaxPlaintext];
        private readonly List<TracePacket> _trace = [];
        private readonly List<uint> _presented = [];
        private readonly List<int> _targets = [];
        private readonly List<long> _captureToReceive = [];
        private readonly List<int> _encoderTargets = [];
        private readonly List<DecodedRecord> _decodeOrder = [];
        private readonly List<long> _encodedToDecodable = [];
        private long _captureMismatch;
        private readonly long[] _hostAllocated;
        private readonly long[] _clientAllocated;
        private long _now;
        private int _nextFrame;
        private ulong _downNumber;
        private ulong _upNumber;
        private int _unverified;
        private readonly Surface _surface = new();
        private long _mark;

        public Runner(ScenarioSettings settings)
        {
            _settings = settings;
            _encoder = new ReferenceEncoder(
                new NanosecondClock(),
                TimeSpan.Zero,
                settings.Sizes?.Invoke() ?? new ConstantSizes()
            );
            _fps = settings.FramesPerSecond;
            _frames = settings.Frames;
            var granted = new StreamParameters(
                (uint)_frames,
                (ushort)_fps,
                256,
                256,
                (uint)settings.BitrateKbps,
                (uint)settings.MaxBitrateKbps,
                settings.Fixed
            );
            int maxFrameBytes = 4 * (settings.MaxBitrateKbps * 125 / _fps);
            _frame = new byte[maxFrameBytes];
            _host = new HostTransport(new HostTransportSettings(granted, true, Frequency, maxFrameBytes));
            _client = new ClientTransport(new ClientTransportSettings(granted, Frequency, maxFrameBytes));
            _down = new LinkModel(settings.Down, settings.Seed, Frequency);
            foreach ((TimeSpan at, int rateKbps) in settings.Capacity)
            {
                _down.Schedule(Ticks(at), settings.Down with { RateKbps = rateKbps });
            }
            _up = new LinkModel(settings.Up, settings.Seed ^ 0x9E37_79B9_7F4A_7C15, Frequency);
            _hostAllocated = new long[_frames];
            _clientAllocated = new long[_frames];
            if (_encoder.Start(new VideoFormat(settings.Width, settings.Height, _fps)) != CodecStatus.Ok)
            {
                throw new InvalidOperationException("the reference encoder did not start");
            }
            _sink.Start(_fps);
        }

        public ScenarioResult Execute()
        {
            long end = CaptureAt(_frames - 1) + 2 * Frequency;
            long nextSample = 0;
            while (true)
            {
                while (_toHost.TryPeek(out Delivery up, out (long At, ulong Number) due) && due.At <= _now)
                {
                    _toHost.Dequeue();
                    HostReceives(up);
                }
                while (_nextFrame < _frames && CaptureAt(_nextFrame) <= _now)
                {
                    Capture();
                }
                long next = Math.Min(Send(), Control());
                while (_toClient.TryPeek(out Delivery down, out (long At, ulong Number) due) && due.At <= _now)
                {
                    _toClient.Dequeue();
                    ClientReceives(down);
                }
                next = Math.Min(next, ClientSteps());

                if (_nextFrame < _frames)
                {
                    for (; nextSample <= _now; nextSample += 10 * Ms)
                    {
                        _targets.Add(_host.SendTargetKbps);
                    }
                    next = Math.Min(next, Math.Min(nextSample, CaptureAt(_nextFrame)));
                }
                if (_toClient.TryPeek(out _, out (long At, ulong Number) toClient))
                {
                    next = Math.Min(next, toClient.At);
                }
                if (_toHost.TryPeek(out _, out (long At, ulong Number) toHost))
                {
                    next = Math.Min(next, toHost.At);
                }
                if (next > end)
                {
                    break;
                }
                _now = Math.Max(next, _now + 1);
            }

            return new ScenarioResult(
                _trace,
                _presented,
                _targets,
                _captureToReceive,
                _hostAllocated,
                _clientAllocated,
                _unverified,
                new HostCounters(
                    _host.FramesSent,
                    _host.CongestionSkips,
                    _host.KeyFrames,
                    _host.RecoveryFrames,
                    _host.FixedTotalKbps
                ),
                new ClientCounters(
                    _client.ReferenceLost,
                    _client.LostInNetwork,
                    _client.FecRecoveredFrames,
                    _client.KeyFrames,
                    _client.RecoveryFrames,
                    _client.MediaInconsistent,
                    _client.MediaStale
                ),
                _hostRecords,
                _clientRecords,
                _byeDelivered,
                _encoderTargets,
                _decodeOrder,
                _encodedToDecodable,
                _sink.Corrupt,
                _sink.OrderBroken,
                _sink.TimingBroken,
                _captureMismatch
            );
        }

        public void Dispose() => _encoder.Dispose();

        private long CaptureAt(int frame) => frame * Frequency / _fps;

        private void Capture()
        {
            int frame = _nextFrame++;
            long captured = CaptureAt(frame);
            Begin();
            bool room = _host.HasRoom;
            End(_hostAllocated);
            if (!room)
            {
                throw new InvalidOperationException($"the host transport has no room for frame {frame}");
            }

            if (_requests.TrySkip(out uint skipNumber))
            {
                Begin();
                _host.OnOutcome((uint)frame, TimingOutcome.Skipped, captured, skipNumber, _now);
                End(_hostAllocated);
            }
            else
            {
                FrameDirective directive = _requests.Directive(out uint number);
                CodecStatus status = _encoder.Encode(
                    new CapturedFrame(frame, captured, _settings.Width, _settings.Height, _surface),
                    directive,
                    _frame,
                    out EncodedFrame encoded
                );
                if (status != CodecStatus.Ok)
                {
                    throw new InvalidOperationException($"the reference encoder returned {status} for frame {frame}");
                }
                _requests.Used(encoded.Kind);
                Begin();
                _host.OnLease(
                    (uint)frame,
                    encoded.Kind,
                    encoded.Reference,
                    number,
                    captured,
                    _now,
                    _frame.AsSpan(0, encoded.Written),
                    _now
                );
                End(_hostAllocated);
            }
            TakeRequests();
        }

        // The capture loop reads the transport's requests after every frame it reports and every message from the
        // client, so the next frame is encoded with them.
        private void TakeRequests()
        {
            while (true)
            {
                Begin();
                bool any = _host.TryTakeRequest(_now, out EncoderRequest request);
                End(_hostAllocated);
                if (!any)
                {
                    return;
                }
                if (request.TargetKbps is { } target)
                {
                    _encoderTargets.Add(target);
                }
                _requests.Merge(request);
            }
        }

        // Returns the time the pacer has room for the next packet, long.MaxValue with nothing queued.
        private long Send()
        {
            while (true)
            {
                Begin();
                bool any = _host.TryNextPacket(_now, _plaintext, out int length, out long notBefore);
                End(_hostAllocated);
                if (!any)
                {
                    return notBefore;
                }
                ulong number = ++_downNumber;
                Begin();
                _host.Sent(number, length + Envelope, _now);
                End(_hostAllocated);
                Transmit(_down, _toClient, number, true, length);
            }
        }

        // Enqueues the records that are due and sends both control streams' datagrams. Returns the next time either
        // has something to do.
        private long Control()
        {
            int records = _settings.ControlRecords;
            if (records == 0)
            {
                return long.MaxValue;
            }
            long span = CaptureAt(_frames - 1);
            long next = long.MaxValue;
            while (_hostEnqueued < records && span * _hostEnqueued / records <= _now)
            {
                int length = MediaWriter.WriteRecord(_record, RecordKind.StreamAccept, Numbered(_hostEnqueued));
                Begin();
                bool queued = _hostControl.Enqueue(RecordKind.StreamAccept, _record.AsSpan(3, length - 3));
                End(_hostAllocated);
                if (!queued)
                {
                    break;
                }
                _hostEnqueued++;
            }
            while (_clientEnqueued < records && span * _clientEnqueued / records <= _now)
            {
                int length = MediaWriter.WriteRecord(_record, RecordKind.StreamRequest, Numbered(_clientEnqueued));
                Begin();
                bool queued = _clientControl.Enqueue(RecordKind.StreamRequest, _record.AsSpan(3, length - 3));
                End(_clientAllocated);
                if (!queued)
                {
                    break;
                }
                _clientEnqueued++;
            }
            if (_clientEnqueued == records && !_byeEnqueued)
            {
                Begin();
                _byeEnqueued = _clientControl.Enqueue(RecordKind.Bye, []);
                End(_clientAllocated);
            }
            if (_hostEnqueued < records)
            {
                next = Math.Min(next, Math.Max(_now + Ms, span * _hostEnqueued / records));
            }
            if (_clientEnqueued < records || !_byeEnqueued)
            {
                next = Math.Min(next, Math.Max(_now + Ms, span * _clientEnqueued / records));
            }

            while (true)
            {
                Begin();
                bool any = _hostControl.TryWrite(_now, _plaintext, out int length);
                long due = _hostControl.NextDue;
                End(_hostAllocated);
                if (!any)
                {
                    next = Math.Min(next, due);
                    break;
                }
                ulong number = ++_downNumber;
                Begin();
                _host.Sent(number, length + Envelope, _now);
                End(_hostAllocated);
                Transmit(_down, _toClient, number, true, length);
            }
            while (true)
            {
                Begin();
                bool any = _clientControl.TryWrite(_now, _plaintext, out int length);
                long due = _clientControl.NextDue;
                End(_clientAllocated);
                if (!any)
                {
                    return Math.Min(next, due);
                }
                Transmit(_up, _toHost, ++_upNumber, false, length);
            }
        }

        private static StreamParameters Numbered(int record) => new((uint)record + 1, 120, 256, 256);

        private void TakeRecords(ControlStream stream, List<uint> records, long[] allocated)
        {
            while (true)
            {
                Begin();
                bool any = stream.TryTakeRecord(_record, out RecordKind kind, out int length);
                End(allocated);
                if (!any)
                {
                    return;
                }
                if (kind == RecordKind.Bye)
                {
                    _byeDelivered = true;
                    continue;
                }
                var reader = new RecordReader(_record.AsSpan(0, length));
                if (reader.Next(out ControlRecord parsed, out _) != MediaRejection.None)
                {
                    throw new InvalidOperationException("a control stream delivered a record that does not parse");
                }
                records.Add(parsed.Parameters.Frames - 1);
            }
        }

        private void HostReceives(Delivery delivery)
        {
            MediaMessage message = Parse(delivery.Bytes.AsSpan(0, delivery.Length));
            if (message.Type == MediaType.Control)
            {
                Begin();
                _hostControl.OnControl(message, _now);
                End(_hostAllocated);
                _buffers.Push(delivery.Bytes);
                TakeRecords(_hostControl, _hostRecords, _hostAllocated);
                return;
            }
            Begin();
            if (message.Type == MediaType.Feedback)
            {
                _host.OnFeedback(message, _now);
            }
            else if (message.Type == MediaType.Recover)
            {
                _host.OnRecover(message, _now);
            }
            End(_hostAllocated);
            _buffers.Push(delivery.Bytes);
            TakeRequests();
        }

        private void ClientReceives(Delivery delivery)
        {
            MediaMessage message = Parse(delivery.Bytes.AsSpan(0, delivery.Length));
            Begin();
            if (message.Type == MediaType.Media)
            {
                _client.OnMedia(message, delivery.Number, _now);
            }
            else
            {
                if (message.Type == MediaType.Timing)
                {
                    _client.OnTiming(message, _now);
                }
                else
                {
                    _clientControl.OnControl(message, _now);
                }
                _client.Arrived(delivery.Number, _now);
            }
            End(_clientAllocated);
            _buffers.Push(delivery.Bytes);
            TakeRecords(_clientControl, _clientRecords, _clientAllocated);
            Present();
        }

        // Returns the client transport's next due time.
        private long ClientSteps()
        {
            Begin();
            _client.Advance(_now);
            End(_clientAllocated);
            Present();
            while (true)
            {
                Begin();
                bool any = _client.TryNextOutgoing(_now, _plaintext, out int length);
                long due = _client.NextDue;
                End(_clientAllocated);
                if (!any)
                {
                    return due;
                }
                Transmit(_up, _toHost, ++_upNumber, false, length);
            }
        }

        private void Present()
        {
            while (true)
            {
                Begin();
                bool any = _client.TryTakeFrame(out AssembledFrame frame);
                End(_clientAllocated);
                if (!any)
                {
                    return;
                }
                uint number = frame.Frame;
                ReadOnlySpan<byte> header = frame.Bytes;
                _decodeOrder.Add(
                    new DecodedRecord(
                        BinaryPrimitives.ReadUInt32BigEndian(header[2..]),
                        (FrameKind)header[10],
                        BinaryPrimitives.ReadUInt32BigEndian(header[6..])
                    )
                );
                bool verified = _sink.Frame(number, frame.Bytes) == FrameVerdict.Ok;
                Begin();
                _client.Release(number);
                if (verified)
                {
                    _client.Decoded(number);
                }
                else
                {
                    _client.DecodeFailed(number, _now);
                }
                End(_clientAllocated);
                if (verified)
                {
                    _presented.Add(number);
                    _captureToReceive.Add(_now - CaptureAt((int)number));
                    _encodedToDecodable.Add(_now - CaptureAt((int)number));
                    if (!_sink.TryCaptureNs(number, out long captureNs) || captureNs != CaptureAt((int)number))
                    {
                        _captureMismatch++;
                    }
                }
                else
                {
                    _unverified++;
                }
            }
        }

        private void Transmit(
            LinkModel link,
            PriorityQueue<Delivery, (long At, ulong Number)> queue,
            ulong number,
            bool down,
            int length
        )
        {
            MediaMessage message = Parse(_plaintext.AsSpan(0, length));
            bool media = message.Type == MediaType.Media;
            uint frame = media || message.Type == MediaType.Timing ? message.Frame : 0;
            bool key = media && message.Key;
            bool recovery = media && message.Recovery;
            bool dropped = false;
            foreach ((TimeSpan from, TimeSpan to) in _settings.Outages)
            {
                dropped |= _now >= Ticks(from) && _now < Ticks(to);
            }
            dropped =
                dropped
                || (_settings.Drop?.Invoke(new ScenarioPacket(number, down, _now, message.Type, frame, key, recovery)) ?? false);
            long at = 0;
            bool delivered = !dropped && link.Offer(length + Envelope, _now, out at);
            _trace.Add(
                new TracePacket(
                    number,
                    down,
                    _now,
                    delivered ? at : 0,
                    !delivered,
                    message.Type,
                    frame,
                    key,
                    recovery,
                    media ? message.Reference : 0,
                    length + Envelope,
                    media && message.Shard >= message.DataShards
                )
            );
            if (delivered)
            {
                byte[] bytes = _buffers.Count > 0 ? _buffers.Pop() : new byte[MediaLimits.MaxPlaintext];
                _plaintext.AsSpan(0, length).CopyTo(bytes);
                queue.Enqueue(new Delivery(number, bytes, length), (at, number));
            }
        }

        private static MediaMessage Parse(ReadOnlySpan<byte> plaintext)
        {
            MediaRejection rejection = MediaParser.Parse(plaintext, out MediaMessage message);
            return rejection == MediaRejection.None
                ? message
                : throw new InvalidOperationException($"a transport core wrote a plaintext rejected as {rejection}");
        }

        private static long Ticks(TimeSpan span) => span.Ticks * (Frequency / TimeSpan.TicksPerSecond);

        private void Begin() => _mark = GC.GetAllocatedBytesForCurrentThread();

        private void End(long[] allocated) =>
            allocated[Math.Min(allocated.Length - 1, (int)(_now * _fps / Frequency))] +=
                GC.GetAllocatedBytesForCurrentThread() - _mark;

        private sealed class Surface : IFrameSurface;

        // The encoder takes no processing time; its clock gives capture timestamps, which are in scenario ticks, their
        // frequency, so a frame's header carries the scenario's capture instant in nanoseconds.
        private sealed class NanosecondClock : IMonotonicClock
        {
            public long Frequency => TransportScenario.Frequency;

            public long Now => 0;

            public bool WaitUntil(long ticks, CancellationToken stop) => true;
        }
    }
}
