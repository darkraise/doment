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
}

// One sealed packet of a run, in send order. DeliveredAt is 0 for a dropped packet; Frame is a Media or Timing packet's
// and Key a Media packet's.
public readonly record struct TracePacket(
    ulong Number,
    bool Down,
    long SentAt,
    long DeliveredAt,
    bool Dropped,
    MediaType Type,
    uint Frame,
    bool Key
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

// Times are nanoseconds. SendTargetKbps is sampled every 10 ms while frames are captured. CaptureToReceive has one
// entry per presented frame: from its capture to the moment the client could decode it, which is the arrival of the
// packet that completed it unless the frame waited for its reference. HostAllocatedBytes and ClientAllocatedBytes hold,
// per frame interval, the bytes allocated inside calls to that side's transport core. Unverified counts frames the
// reference sink refused.
public sealed record ScenarioResult(
    IReadOnlyList<TracePacket> PacketTrace,
    IReadOnlyList<uint> Presented,
    IReadOnlyList<int> SendTargetKbps,
    IReadOnlyList<long> CaptureToReceive,
    IReadOnlyList<long> HostAllocatedBytes,
    IReadOnlyList<long> ClientAllocatedBytes,
    int Unverified,
    HostCounters Host,
    ClientCounters Client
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
        private readonly ReferenceEncoder _encoder = new(new ManualClock(), TimeSpan.Zero);
        private readonly EncoderRequests _requests = new();
        private readonly ReferenceSink _sink = new();
        private readonly LinkModel _down;
        private readonly LinkModel _up;
        private readonly PriorityQueue<Delivery, (long At, ulong Number)> _toClient = new();
        private readonly PriorityQueue<Delivery, (long At, ulong Number)> _toHost = new();
        private readonly Stack<byte[]> _buffers = new();
        private readonly byte[] _frame;
        private readonly byte[] _plaintext = new byte[MediaLimits.MaxPlaintext];
        private readonly List<TracePacket> _trace = [];
        private readonly List<uint> _presented = [];
        private readonly List<int> _targets = [];
        private readonly List<long> _captureToReceive = [];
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
            _fps = settings.FramesPerSecond;
            _frames = settings.Frames;
            var granted = new StreamParameters(
                (uint)_frames,
                (ushort)_fps,
                256,
                256,
                (uint)settings.BitrateKbps,
                (uint)settings.MaxBitrateKbps
            );
            int maxFrameBytes = 4 * (settings.MaxBitrateKbps * 125 / _fps);
            _frame = new byte[maxFrameBytes];
            _host = new HostTransport(new HostTransportSettings(granted, true, Frequency, maxFrameBytes));
            _client = new ClientTransport(new ClientTransportSettings(granted, Frequency, maxFrameBytes));
            _down = new LinkModel(settings.Down, settings.Seed, Frequency);
            _up = new LinkModel(settings.Up, settings.Seed ^ 0x9E37_79B9_7F4A_7C15, Frequency);
            _hostAllocated = new long[_frames];
            _clientAllocated = new long[_frames];
            if (_encoder.Start(new VideoFormat(64, 64, _fps)) != CodecStatus.Ok)
            {
                throw new InvalidOperationException("the reference encoder did not start");
            }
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
                long next = Send();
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
                )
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
                    new CapturedFrame(frame, captured, 64, 64, _surface),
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

        private void HostReceives(Delivery delivery)
        {
            MediaMessage message = Parse(delivery.Bytes.AsSpan(0, delivery.Length));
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
                _client.OnTiming(message, _now);
                _client.Arrived(delivery.Number, _now);
            }
            End(_clientAllocated);
            _buffers.Push(delivery.Bytes);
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
                bool verified = _sink.Frame(number, frame.Bytes);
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
            bool delivered = link.Offer(length + Envelope, _now, out long at);
            _trace.Add(
                new TracePacket(
                    number,
                    down,
                    _now,
                    delivered ? at : 0,
                    !delivered,
                    message.Type,
                    media || message.Type == MediaType.Timing ? message.Frame : 0,
                    media && message.Key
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

        private void Begin() => _mark = GC.GetAllocatedBytesForCurrentThread();

        private void End(long[] allocated) =>
            allocated[Math.Min(allocated.Length - 1, (int)(_now * _fps / Frequency))] +=
                GC.GetAllocatedBytesForCurrentThread() - _mark;

        private sealed class Surface : IFrameSurface;
    }
}
