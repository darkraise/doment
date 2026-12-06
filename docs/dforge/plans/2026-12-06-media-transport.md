# Media transport Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: dforge:executing-plans. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Sessions stream over a first-party media format inside the sealed envelope (1,200-byte datagrams, paced packets, Reed-Solomon error correction, a reference-frame recovery loop, delay-based congestion control with a fixed-bitrate mode, a reliable ordered control channel, a TCP fallback, DSCP marking), wire format 0 is deleted, and release builds of `listen`, `connect`, `pair`, `devices` and `hosts` stream the built-in test stream.

**Architecture:** `Doment.Protocol.Media` holds the version-1 inner types 42-49, the control records and the TCP length-prefix framer (safe code, parsers never throw). The transport cores in `Doment.Core.Transport` (packetiser, `ErrorCorrection`, `Pacing`, `Congestion`, frame assembler, recovery, feedback, control stream, and the composing `HostTransport` and `ClientTransport`) are single-threaded state machines that take `now` as an argument; `HostSession` and the client's media path are thin thread shells over them. A seeded link model in `Doment.Simulation` drives `TransportScenario` in virtual time and the simulated datagram and stream networks.

**Tech Stack:** C# on .NET 10 (SDK 10.0.404), `System.Runtime.Intrinsics` (`Vector128`/`Vector256`, `Ssse3`/`Avx2` shuffles) for GF(2^8), `System.Net.Sockets` (UDP, TCP, `SocketOptionName.TypeOfService`, `Socket.Select`), `LibraryImport` in `Doment.Platform.Linux` (`clock_nanosleep`, `sched_setscheduler`, `sched_getscheduler`, `sched_getparam`), xUnit v3 on Microsoft Testing Platform, bash, the network test bench.

**Spec:** docs/dforge/specs/2026-12-06-media-transport-design.md

**Execution:** inline — `claude --model opus --effort high` — the highest task total is 8 (risk-3 tasks), and the floor row for 6 to 8 is opus/high

**Parallelism:** sequential — inline execution

**Task check:** none — full suite every 3 tasks

**Integration check:** `bash build/check.sh && bash build/ci.sh acceptance`

**CI:** `.github/workflows/ci.yml` — platforms: self-hosted doment-linux — local: `bash build/ci.sh check`; `bash build/ci.sh acceptance` — uncovered: none

**Worktree setup:** `bash tools/framework.sh sync && dotnet tool restore`

**Plan review:** 2026-12-06 — dforge:judge-opus — executability 14 / coherence 13 / coverage 16 / assumptions 15 (round 2)

## Global Constraints

- Every project targets `net10.0`, inherits `build/Doment.Conventions.props` (warnings as errors, `latest-recommended` analysis, code style in the build) and passes the CSharpier format check (`dotnet csharpier format <files>` before committing). No new package, no new project, no new row in `docs/third-party-exceptions.md`. `Doment.Core.TestStream` is a namespace of `Doment.Core` (`src/Doment.Core/TestStream/`), not a project.
- No `ProjectReference` is added. `Doment.Agent` and `Doment.Cli` keep `Doment.Simulation` only in simulation builds (`build/Doment.Simulation.targets`). Contract suites are abstract classes in `tests/Doment.Core.Tests` compiled into other test projects with `<Compile Include="../Doment.Core.Tests/<Name>Contract.cs" />`, as `tests/Doment.Simulation.Tests/Doment.Simulation.Tests.csproj:24-28` does.
- `Doment.Protocol` is safe code (DOMENT034): no `unsafe`, `Unsafe`, `MemoryMarshal`, `CollectionsMarshal`, `Vector*` members or collection expressions and `params` span calls that lower to them. Its parsers never throw and return a rejection whose identifier is spec section 12's.
- `Doment.Core.Transport.ErrorCorrection` may use `System.Runtime.Intrinsics` vectors and spans; it uses no `unsafe` keyword unless Task 1's benchmark records a ruling that needs it. It allocates nothing after construction.
- The transport cores (`Packetiser`, `ReedSolomon`, `Pacer`, `SkipTest`, `SendHistory`, `FeedbackBuilder`, `CongestionController`, `ControlStream`, `FrameAssembler`, `RecoveryTracker`, `RecoveryResponder`, `HostTransport`, `ClientTransport`) are single-threaded, read no clock (every time is a `long now` in the caller's clock ticks with the clock's `Frequency` given at construction), start no thread and allocate nothing per frame after construction (A23). A shell that calls one core from two threads serialises the calls; only one thread ever calls a core's methods.
- Every rate counts sealed datagram bytes, without IP, UDP or TCP headers (spec section 6). Spec sections 2 to 12 are the source of every constant, field width, order and rejection identifier; a plan sentence that differs from the spec loses to it.
- Steady state allocates nothing on the host's sender and receive threads and the client's main, receive and present threads over UDP (device-identity A19 keeps holding).
- Every interval in `HostEndpoint`, `HostSession`, `ClientSession` and the client's media path is measured on the injected `IMonotonicClock`.
- New behaviour is tested in-process. This plan adds no test class to `tests/Doment.EndToEnd.Tests`; it edits existing ones only where wire format 0 or the release restriction leaves them (Task 34, Task 40) and where they pin the `connect` usage line (Task 38). Release-build process checks go in `tests/build/media-transport.acceptance.sh` (Task 41).
- Timed tests never run in parallel with another test of their project: they join the project's non-parallel collection (`tests/Doment.Core.Tests/Parallelization.cs` `TimedGroup`, and the existing collections of the other projects).
- Every test, build and network command run during execution has an explicit timeout (`timeout <s> ...`); run `dotnet build-server shutdown` after local builds; never kill processes by a pattern your own shell's command line contains.
- Commits: `<type>(<scope>): <subject>`, subject at most 50 characters, imperative, no attribution lines. Never commit `.dforge/`.

## Contracts

**Media wire format:** spec sections 2, 3, 7 and 12 verbatim: inner types 42-49 and their bodies, the 24-byte Media header, record kinds and bodies, every rejection identifier, big-endian integers. Record kinds: `StreamRequest = 1`, `StreamAccept = 2`, `StreamBusy = 3`, `StreamEnd = 4`, `Bye = 5`.

**`Doment.Protocol.Media`** (namespace, public):

- `StreamTypes.cs` (Task 2): `enum EndReason : byte { Done = 1, Stopped, DeviceLost, CaptureStalled, ControlTimeout }`, `enum BusyReason : byte { Busy = 1, OutOfRange, CaptureUnavailable }`, `readonly record struct StreamParameters(uint Frames, ushort FramesPerSecond, ushort Width, ushort Height, uint BitrateKbps = 20000, uint MaxBitrateKbps = 100000, bool Fixed = false)` with `bool InBounds` and, until Task 35, `int FrameBytes => Width * Height * 4`; `static class MediaIdentifiers { static string Identifier(this EndReason r); }` (`done`, `stopped`, `device-lost`, `capture-stalled`, `control-timeout`). Task 5 sets `InBounds` to spec section 6 and `MediaLimits.MaxFrames = 432000`.
- `MediaMessages.cs` (Task 3): `enum MediaType : byte { Control = 42, Media, Timing, Probe, ProbeReply, Feedback, Recover, Keepalive }`; `enum RecordKind : byte` as above; `enum TimingOutcome : byte { Sent, Skipped, RingDrop, EncodeFailed }`; `static class MediaLimits { MaxDatagram = 1200, MaxPlaintext = 1168, MediaHeaderBytes = 24, MaxShardBytes = 1144, MaxBlockShards = 200, MaxShards = 255, MaxFrameBytes = 8388608, MaxRecordBytes = 1140, MaxFeedbackCount = 512, ControlWindow = 64, FrameWindow = 64, FrameBuffers = 8, MinBitrateKbps = 500, MaxBitrateKbps = 100000, MaxFrames = 432000 }`; `enum MediaRejection { None, Short, Magic, Version, Type, Length, MediaK, MediaShards, MediaShard, MediaBlock, MediaShardBytes, MediaLength, MediaFrameBytes, MediaFrameBound, MediaFlags, MediaKind, ControlRecordLength, ControlRecordKind, ControlRecordSize, ControlSequence, FeedbackCount, FeedbackDeltas, TimingOutcome }` with `Identifier()` (each member's name in kebab case: `Short` → `short`, `MediaK` → `media-k`, `ControlRecordLength` → `control-record-length`, `TimingOutcome` → `timing-outcome`; these are the spec's spellings); `readonly ref struct MediaMessage` (`Type`, and the fields of the type: `Sequence`, `Ack`, `Records` (the bytes after the Control header), `Frame`, `Block`, `Blocks`, `Shard`, `DataShards`, `ParityShards`, `Key`, `Recovery`, `Reference`, `FrameBytes`, `Shard` bytes as `Payload`, `Outcome`, `CaptureNs`, `EncodedNs`, `SentNs`, `T1`, `T2`, `T3`, `FirstPacket`, `Count`, `Received` (bitmap bytes), `BaseArrivalNs`, `Deltas` (bytes), `NewestDecoded`, `FirstUndecodable`, `NewestDeclared`); `readonly ref struct ControlRecord` (`Kind`, `Parameters`, `Busy`, `FramesSent`, `RingDrops`, `EncodeFailures`, `CongestionSkips`, `End`); `ref struct RecordReader(ReadOnlySpan<byte> records)` with `MediaRejection Next(out ControlRecord record, out bool done)`.
- `MediaParser` (Task 3): `static MediaRejection Parse(ReadOnlySpan<byte> plaintext, out MediaMessage message)` — the 4-byte version-1 header, then types 42-49; a version-0 datagram is `Version`; types 40 and 41 return `Type` (they stay with `SecureParser`).
- `MediaWriter` (Task 4): one `static int Write<Type>(Span<byte> d, ...)` per inner type (`WriteControlHead(d, uint sequence, uint ack)` then `WriteRecord(d, RecordKind kind, ...)` per record kind returning bytes written, `WriteMediaHead`, `WriteTiming`, `WriteProbe`, `WriteProbeReply`, `WriteFeedback`, `WriteRecover`, `WriteKeepalive`), each returning bytes written.
- `LengthPrefixFramer` (Task 4): `sealed class LengthPrefixFramer(int capacity)` with `FramerStatus Push(ReadOnlySpan<byte> bytes, out int consumed)` and `bool TryTake(Span<byte> record, out int length)`; `enum FramerStatus { Ok, Malformed }` (`Malformed` for a prefix of 0 or above 1,200); `static int WritePrefix(Span<byte> d, int length)`.

**`Doment.Core.Transport`** (namespace, public unless named):

- `ReedSolomon` in `Doment.Core.Transport.ErrorCorrection` (Task 1): `sealed class ReedSolomon()` sized for 255 shards; `void Encode(int k, int m, ReadOnlySpan<byte> data, int shardBytes, Span<byte> parity)` (data is k shards back to back, parity m shards); `bool Decode(int k, int m, Span<byte> shards, int shardBytes, ReadOnlySpan<bool> present)` (shards is k + m back to back; rebuilds every missing data shard in place; false when fewer than k are present).
- `Packetiser` (Task 7): `static double ParityShare(double lossFraction)` (clamp(3p + 0.05, 0.10, 0.50)); `static FramePlan Plan(int frameBytes, double r, bool errorCorrection)`; `readonly record struct FramePlan(int Shards, int ShardBytes, int Blocks)` with `int DataShards(int block)`, `int ParityShards(int block)`, `int Packets`, `int SealedBytes` (every packet's sealed size: 16 header + 16 tag + 24 + shard bytes); `static int MaxFrameBytes(long sendTargetBytesPerSecond, int fps, double r, bool errorCorrection, bool keyFrame)` (the largest F whose `Plan(F).SealedBytes` fits the per-frame budget; key frames are 4 × the delta size); `sealed class Packetiser(ReedSolomon codec, int maxFrameBytes)` with `void Load(uint frame, ReadOnlySpan<byte> bytes, FrameKind kind, uint reference, double r, bool errorCorrection)`, `bool TryNext(Span<byte> plaintext, out int length)` (Media plaintexts in spec section 3's interleaved order), `int Remaining`.
- `FrameAssembler` (Task 8): `sealed class FrameAssembler(ReedSolomon codec, int maxFrameBytes, long frequency)` with `AssembleStatus Add(in MediaMessage media, ulong packetNumber, long now)`, `void OnTiming(uint frame, long now)`, `void Advance(long now)`, `bool TryTakeComplete(out AssembledFrame frame)` and `bool TryTakeLost(out uint frame)`; `readonly ref struct AssembledFrame(uint Frame, bool Key, bool Recovery, uint Reference, ReadOnlySpan<byte> Bytes, bool UsedParity, long FirstPacketAt)`; `enum AssembleStatus { Accepted, Duplicate, Inconsistent, Stale }` (`media-inconsistent`, `media-stale` counted by the caller); `long LossTimerTicks` (max(5 ms, 2 × reordering depth)); `void Release(uint frame)` frees the frame's buffer.
- `Pacer` and `SkipTest` in `Doment.Core.Transport.Pacing` (Task 9): `sealed class Pacer(long frequency)` with `void SetRate(long sendTargetBytesPerSecond)`, `void OpeningFrame(int sealedBytes, long frameIntervalTicks, long now)`, `bool CanSend(int sealedBytes, long now, out long notBefore)`, `void Sent(int sealedBytes, long now)`; `sealed class SkipTest(long frequency)` with `void Admit(int sealedBytes, long now)`, `void SetTarget(long sendTargetBytesPerSecond, long now)`, `int SkipFor(long frameIntervalTicks, long now)` (0, or whole frame intervals of backlog less one), `void Exclude()` for the opening frame.
- `SendHistory` and `FeedbackBuilder` (Task 10): `sealed class SendHistory(int capacity, long frequency)` with `void Sent(ulong packetNumber, int sealedBytes, long sentAt)`, `int Apply(in MediaMessage feedback, Span<PacketFate> fates)` (one `readonly record struct PacketFate(ulong PacketNumber, long SentAt, int SealedBytes, bool Lost, long ArrivalNs)` per packet the Feedback names), `double LossFraction(long now)` (over the last second, or since the first Feedback until one second has passed); `sealed class FeedbackBuilder(long frequency)` with `void Arrived(ulong packetNumber, long arrivedAt)`, `void SetLossTimer(long ticks)`, `void SetNewestDecoded(uint? frame)`, `bool TryWrite(long now, Span<byte> plaintext, out int length)` (spec section 2's cadence and range rules), `long LateArrivals`.
- `CongestionController` in `Doment.Core.Transport.Congestion` (Task 11): `sealed class CongestionController(CongestionSettings settings, long frequency)` with `readonly record struct CongestionSettings(int StartKbps, int MaxKbps, bool Fixed, int FixedTotalKbps)` (`FixedTotalKbps` is computed once by `HostTransport` at session start: F = fixed kbit/s × 1,000 / (8 × fps) bytes, rounded down, and the fixed total is ⌈`Packetiser.Plan(F, 0.50, errorCorrection).SealedBytes` × fps × 8 / 1,000⌉ kbit/s, the sealed rate of fixed-size delta frames at the largest parity share, or with no parity over TCP); `void OnFates(ReadOnlySpan<PacketFate> fates, double lossFraction, long now)`, `void OnTick(bool sentSinceLastFeedback, long now)`, `long SendTargetBytesPerSecond`, `int SendTargetKbps`, `bool TryTakeRateChange(out RateChange change)`; `readonly record struct RateChange(int Kbps, RateReason Reason)`, `enum RateReason { Overuse, Underuse, Loss, Increase }` (printed lowercase).
- `ControlStream` (Task 12): `sealed class ControlStream(long frequency)` with `bool Enqueue(RecordKind kind, ReadOnlySpan<byte> body)` (false when 64 datagrams are unacknowledged), `ControlStatus OnControl(in MediaMessage control, long now)`, `bool TryTakeRecord(Span<byte> record, out RecordKind kind, out int length)`, `bool TryWrite(long now, Span<byte> plaintext, out int length)`, `void OnRoundTrip(long ticks)`, `bool TimedOut(long now)` (10 s unacknowledged), `bool AllAcknowledged`, `long NextDue`; `enum ControlStatus { Ok, Rejected }`.
- `RecoveryTracker` (Task 13, client): `sealed class RecoveryTracker(long frequency)` with `void Complete(uint frame, bool key, uint reference, long firstPacketAt, long now)`, `void Lost(uint frame, long now)`, `void Advance(long lossTimerTicks, long now)`, `bool TryTakeDecodable(out uint frame)` (in frame order), `bool TryWriteRecover(long now, Span<byte> plaintext, out int length)`, `void Decoded(uint frame)`, `uint? NewestDecoded`, `long ReferenceLost`.
- `RecoveryResponder` (Task 14, host): `sealed class RecoveryResponder(long frequency)` with `void Encoded(uint frame, FrameKind kind, uint reference, uint requestNumber, long now)`, `void OnRecover(in MediaMessage recover, long now)`, `void OnNewestDecoded(uint? frame, long now)`, `bool TryTakeRequest(long now, uint number, out EncoderRequest request)` (the caller supplies the request's `Number`; `HostTransport` keeps the only request counter, starting at 1, and advances it only when a request is taken from any source, so the responder learns the number of its answer), `long KeyFrames`, `long RecoveryFrames`.
- `HostTransport` (Task 18): `sealed class HostTransport(HostTransportSettings settings)` with `readonly record struct HostTransportSettings(StreamParameters Granted, bool ErrorCorrection, long Frequency, int MaxFrameBytes)`; members: `void OnLease(uint frame, FrameKind kind, uint reference, uint requestNumber, long captureTicks, long encodedTicks, ReadOnlySpan<byte> bytes, long now)`, `void OnOutcome(uint frame, TimingOutcome outcome, long captureTicks, uint requestNumber, long now)`, `void OnFeedback(in MediaMessage feedback, long now)`, `void OnRecover(in MediaMessage recover, long now)`, `bool TryNextPacket(long now, Span<byte> plaintext, out int length, out long notBefore)`, `void Sent(ulong packetNumber, int sealedBytes, long now)`, `bool TryTakeRequest(long now, out EncoderRequest request)`, `bool TryTakeRateChange(out RateChange change)`, `void SetQueuedBytes(int bytes, long now)` (TCP send-buffer occupancy; the TCP skip rule of spec section 8, Task 18), counters `long CongestionSkips`, `long KeyFrames`, `long RecoveryFrames`, `long FramesSent`, and `int FixedTotalKbps` (the value passed to the controller's settings; 0 when not fixed).
- `ClientTransport` (Task 19): `sealed class ClientTransport(ClientTransportSettings settings)` with `readonly record struct ClientTransportSettings(StreamParameters Accepted, long Frequency, int MaxFrameBytes)`; `void OnMedia(in MediaMessage media, ulong packetNumber, long now)`, `void OnTiming(in MediaMessage timing, long now)`, `void Advance(long now)`, `bool TryTakeFrame(out AssembledFrame frame)` (complete and decodable, frame order), `void Release(uint frame)`, `void Decoded(uint frame)`, `bool TryNextOutgoing(long now, Span<byte> plaintext, out int length)` (Feedback, Recover), `long NextDue`, counters `long ReferenceLost`, `long LostInNetwork`, `long FecRecoveredFrames`, `long KeyFrames`, `long RecoveryFrames`, `long MediaInconsistent`, `long MediaStale`.
- `TrafficClassStatus` (Task 25): `enum TrafficClassStatus { Marked, Unsupported, Failed }`; `IDatagramSocket` gains `TrafficClassStatus SetTrafficClass(int dscp) => TrafficClassStatus.Unsupported;` (a default member, so implementations that do not mark need no change).
- Streams (Task 26), in `StreamTransport.cs`: `interface IStreamListener : IDisposable { SocketAddress LocalAddress { get; } bool TryAccept(out IStreamConnection? connection); TrafficClassStatus SetTrafficClass(int dscp); }`; `interface IStreamConnection : IDisposable { SocketAddress Peer { get; } StreamSend Send(ReadOnlySpan<byte> sealedRecord, bool reserved); StreamReceive TryReceive(Span<byte> record, out int length); int QueuedBytes { get; } TrafficClassStatus SetTrafficClass(int dscp); }`; `enum StreamSend { Queued, Full, Closed }`, `enum StreamReceive { Record, None, Closed }`; `interface IReadinessWait { bool Wait(TimeSpan timeout, CancellationToken stop); }`; `sealed class TcpStreamListener : IStreamListener` (`static TcpStreamListener Open(IPEndPoint bind)`), `sealed class TcpStreamConnection : IStreamConnection` (`static TcpStreamConnection? Connect(IPEndPoint host, TimeSpan timeout, CancellationToken stop)`), `sealed class SocketReadiness(IDatagramSocket udp, IStreamListener? listener, Func<IReadOnlyList<IStreamConnection>> connections) : IReadinessWait`. A connection's buffer is sized by `static int StreamBufferBytes(StreamParameters granted)` (one key frame at the granted maximum plus one frame interval at the maximum bitrate, plus 16 KiB reserved for `reserved: true` records).

**`Doment.Core.Seams`** (provisional; Encoder control logic replaces it, R28):

- Task 15: `enum FrameKind : byte { Delta, Key, Recovery }`; `readonly record struct EncoderRequest(uint Number, int? TargetKbps, int? Skip, uint? RecoverFrom, bool KeyFrame)`; `readonly record struct FrameDirective(int TargetKbps, bool KeyFrame, uint? RecoverFrom)`; `readonly record struct EncodedFrame(int Written, FrameKind Kind, uint Reference)`; `interface IRequestEncoder : IVideoEncoder { CodecStatus Encode(in CapturedFrame frame, in FrameDirective directive, Span<byte> destination, out EncodedFrame encoded); }`; `sealed class EncoderRequests` (thread-safe, one lock, no allocation): `void Merge(in EncoderRequest request)`, `bool TrySkip(out uint requestNumber)` (consumes one pending skip), `FrameDirective Directive(out uint requestNumber)`, `void Used(FrameKind kind)` (spec section 4's merge rules).
- Task 24: `interface IMediaThreadScheduling { SchedulingResult Raise(); }`, `enum SchedulingResult { Raised, NotPermitted }`.

**`Doment.Core.TestStream`** (release code):

- Task 15: `sealed class ReferenceEncoder(IMonotonicClock clock, TimeSpan processing) : IRequestEncoder` (spec section 4: kinds, sizes b / (8 f) and 4 × for key frames, the 16-byte header, SplitMix64 content; plain `Encode` encodes a delta at the last target); `static class ReferenceFrames` with `const int HeaderBytes = 16`, `static void Write(uint frame, uint reference, FrameKind kind, Span<byte> destination)`, `static bool Verify(uint frame, ReadOnlySpan<byte> bytes)`; `sealed class ReferenceSink : IFrameSink` (`Frame` returns `ReferenceFrames.Verify`).
- Task 37: `TestScreen`, `TestCapture`, `TestDecoder`, `TestPresenter`, `TestVideoFamily`, `SyntheticPattern` (moved from `Doment.Simulation` with no fault parameters); the `Doment.Simulation` classes `SimulatedScreen`, `SimulatedCapture`, `SimulatedDecoder`, `SimulatedPresenter`, `SimulatedVideoFamily` keep their constructors and behaviour as of Task 34 and delegate to them, injecting `ScreenFaults` and `CodecFaults`; `TestDecoder` decodes reference frames only.

**`Doment.Worker`** (Tasks 16, 17): `RingTake` gains `Outcome`; `RingLease` gains `FrameKind Kind`, `uint Reference`, `uint RequestNumber`, `TimingOutcome? Outcome` (set only for `RingTake.Outcome`, with `FrameNumber`, `CaptureTicks` and `RequestNumber`, no bytes); `Take` returns leases and outcomes in frame-number order; `IMediaLink` gains `void Request(in EncoderRequest request)` and `Start(CaptureFormat format, uint frames, int slotBytes)` (slots sized by the caller for a key frame at the granted maximum bitrate and frame rate); `InProcessWorkerLink` passes requests to `MediaWorker` through `EncoderRequests`.

**`Doment.Simulation`** (namespace, public):

- Task 6: `sealed record LinkProfile(TimeSpan Delay, TimeSpan Jitter, JitterMode Mode, int RateKbps, int QueueBytes, double Loss, GilbertElliott? Burst)` (`RateKbps` 0 = unlimited, `QueueBytes` 0 = unlimited) with `static LinkProfile Default` (1 ms, no jitter, no rate, no loss); `enum JitterMode { Independent, OrderPreserving }`; `sealed record GilbertElliott(double GoodToBad, double BadToGood, double LossInBad)`; `sealed class LinkModel(LinkProfile profile, ulong seed, long frequency)` with `void Schedule(long at, LinkProfile profile)`, `bool Offer(int bytes, long sentAt, out long deliverAt)` (false: dropped), `long Drops`; `static class SplitMix64 { static ulong Next(ref ulong state); }`.
- Task 24: `sealed class SimulatedThreadScheduling(SchedulingResult result) : IMediaThreadScheduling` with `int Calls`.
- Task 31: `SimulatedDecoder.Decode` also accepts a bitstream that `ReferenceFrames.Verify(frameNumber, bitstream)` accepts, beside today's width × height × 4 bitstream. Task 34 drops the width × height × 4 branch and makes `SimulatedEncoder` a fault-injecting wrapper over `ReferenceEncoder` that implements `IRequestEncoder` (same constructor, `CodecFaults` applied before delegating); `VideoEncoderContract` gains `protected virtual int FrameBytes` (default width × height × 4) for encoders whose output size is not the pattern's.
- Task 25: `SimulatedDatagramNetwork` gains `TrafficClassStatus Marking { get; set; }` (default `Marked`) returned by every socket's `SetTrafficClass`.
- Task 27: `SimulatedDatagramNetwork(IMonotonicClock clock, ulong seed = 1)` (a parameterless constructor keeps `SystemClock.Instance` for existing tests); `void Link(IPEndPoint from, IPEndPoint to, LinkModel model)`; `IReadinessWait Readiness(IDatagramSocket socket)`; `sealed class SimulatedStreamNetwork(IMonotonicClock clock)` with `IStreamListener Listen(IPEndPoint address)`, `IStreamConnection? Connect(IPEndPoint from, IPEndPoint to)`, `void Pipe(IPEndPoint from, IPEndPoint to, int rateKbps, int kernelBufferBytes)`, `void Schedule(IPEndPoint from, IPEndPoint to, long at, int rateKbps)`, `TrafficClassStatus Marking { get; set; }`, and `SimulatedDatagramNetwork.RefuseUdp(bool refuse)` for the blocked-UDP case.

**`Doment.Platform.Linux`** (Tasks 23, 24): `sealed class PreciseClock : IMonotonicClock` with `static PreciseClock Instance` (`Frequency` and `Now` equal to `SystemClock`'s: `Stopwatch.Frequency`, `Stopwatch.GetTimestamp()`); `sealed class LinuxThreadScheduling : IMediaThreadScheduling`; `static class ThreadPolicy { static (int Policy, int Priority) Current(); }` (for A34's read-back; `SCHED_FIFO` = 1).

**`Doment.Host`**: `MessageRouter` (Task 28) gains `static IReadOnlyDictionary<MediaType, Channel> MediaEntryPoints` (`Control`, `Feedback`, `Recover`, `Probe`, `Keepalive` → `Control`), `static IReadOnlyList<MediaType> MediaHostSent` (`Media`, `Timing`, `ProbeReply`), `static IReadOnlyDictionary<RecordKind, Channel> RecordEntryPoints` (`StreamRequest` → `Video`, `Bye` → `Control`), `static IReadOnlyList<RecordKind> HostSentRecords` (`StreamAccept`, `StreamBusy`, `StreamEnd`), `RouteOutcome AuthorizeRecord(RecordKind kind, HostConnection connection, out Channel channel)`; at Task 35 `MediaEntryPoints` and `MediaHostSent` are renamed `EntryPoints` and `HostSent`, replacing the version-0 lists. `HostEndpoint` (Task 29) gains optional constructor parameters `IMediaThreadScheduling? scheduling = null` and (Task 30) `IStreamListener? listener = null, IReadinessWait? readiness = null`. `src/Doment.Host/MediaSession.cs` (Task 29) is the media-format session; Task 35 deletes the version-0 `HostSession` and renames `MediaSession` to `HostSession`.

**`Doment.Client`**: `ClientSession` (Task 32) gains `bool WireFormat0 { get; init; }` (true keeps today's version-0 path; Task 34 changes its default to false and removes every assignment of it outside `src/Doment.Client`; Task 35 deletes the property) and `ClientTransportChoice Transport { get; init; }` (Task 33: `Udp`, `Tcp`, `Auto`) with `Func<CancellationToken, IStreamConnection?>? OpenTcp { get; init; }`; the media path lives in `src/Doment.Client/MediaClient.cs`. `ConnectOptions` (Task 38): `public sealed record ConnectOptions` with today's `connect` option values plus `ClientTransportChoice Transport`, `uint BitrateKbps`, `uint MaxBitrateKbps`, `bool Fixed`; `public static bool TryParse(ReadOnlySpan<string> arguments, [NotNullWhen(true)] out ConnectOptions? options)` and `public static bool TryParseHost(string text, [NotNullWhen(true)] out IPEndPoint? host)`. `ClientResult` (Task 32) gains `string Transport`, `long KeyFrames`, `long RecoveryFrames`, `long FecRecoveredFrames`, `long ReferenceLost`, `long CongestionSkips`, written to the JSON summary after today's fields in that order (Task 39).

**Output lines:** `listen`: `rate <kbps> reason overuse|underuse|loss|increase` (Task 29), `media priority raised|not-permitted` (Task 29), `dscp 34` or `dscp off <marked|unsupported|failed>` naming the first status that is not `Marked` (Task 30); `connect`: `transport udp|tcp` with its session line and `dscp 34` or `dscp off <status>` (Task 33). End reason `control-timeout` and session end `no-bye` (Task 29).

**Test helpers:** `tests/Doment.Core.Tests/TransportScenario.cs` (Task 20): `sealed class TransportScenario(ScenarioSettings settings)` stepping a `HostTransport` fed by a `ReferenceEncoder` and `EncoderRequests` capture loop, and a `ClientTransport` presenting decodable frames at once, over two `LinkModel`s (one per direction) on a virtual clock (`Frequency` 1,000,000,000); `ScenarioResult Run()` with `PacketTrace` (packet number, direction, send and delivery time, dropped), `Presented` (frame numbers in order), `SendTargetKbps` samples every 10 ms, `CaptureToReceive` per presented frame, `HostAllocatedBytes` and `ClientAllocatedBytes` per frame after frame 120, and every counter of both cores. `sealed record ScenarioSettings` (Task 20): `int FramesPerSecond = 120`, `int Frames = 600`, `int BitrateKbps = 20000`, `int MaxBitrateKbps = 20000`, `LinkProfile Down`, `LinkProfile Up` (both `LinkProfile.Default` when not set), `ulong Seed = 1`; Task 21 adds `Func<ScenarioPacket, bool>? Drop` (true drops the packet before its link; `readonly record struct ScenarioPacket(ulong Number, bool Down, long SentAt, MediaType Type, uint Frame, bool Key, bool Recovery)`), `IReadOnlyList<(TimeSpan From, TimeSpan To)> Outages` (every packet both ways dropped in each span) and `int ControlRecords` (records each side enqueues on a `ControlStream`, spread evenly over the run, carried in Control datagrams over the same links); Task 22 adds `bool Fixed` (with `BitrateKbps` as the fixed bitrate) and `IReadOnlyList<(TimeSpan At, int RateKbps)> Capacity` (the down link's rate from each time on, through `LinkModel.Schedule`). `tests/Doment.Host.Tests/SecureRawClient.cs` (Task 29) and `tests/Doment.Client.Tests/SecureRawHost.cs` (Task 32) gain media-format members: `SendRecord(RecordKind kind, ReadOnlySpan<byte> body)`, `bool TryReceiveMedia(TimeSpan timeout, out MediaMessage message)` over a private buffer.

## Assumptions (evidence)

- Managed Reed-Solomon keeps up with 1440p120 without allocating (spec, Riskiest assumption): unverified — Task 1 verifies it with a benchmark on this host; on failure `MediaLimits.MaxBlockShards` becomes 64 by a recorded ruling before Task 7 starts.
- `System.Runtime.Intrinsics` vectors are allowed in `Doment.Core`: DOMENT034 checks `Vector*` members only in `Doment.Protocol` (`build/Doment.PortableCheck.cs:2`, `:66-69`).
- The full suite last passed in 3,447 s at c0e4923 (`.dforge/suites.tsv`), above 300 s, and `docs/dforge/gates.md` has no `Tier: task` gate, so Task check is none.
- CI runs on the self-hosted `doment-linux` runner, which is this host (spec Decision 7), so Task 1's throughput bounds and A22 run where they were measured; A22's test still joins `build/timing-tests.txt` (spec section 13).
- `SocketOptionName.TypeOfService` sets `IP_TOS` on Linux UDP and TCP sockets and reads back 0x88 for DSCP 34: unverified — Task 25 verifies it for UDP and Task 26 for TCP; a host that refuses gives `Failed`, which A21's path covers.
- `TCP_NOTSENT_LOWAT` is option 25 at level `IPPROTO_TCP` on Linux, set with `Socket.SetRawSocketOption`: unverified — Task 26 sets it and ignores a `SocketException` (spec: "where the operating system offers it").
- `Socket.Select` with lists reused between calls allocates nothing per call on Linux: unverified — Task 26 measures it; if it allocates, the receive thread's zero-allocation check stays on UDP-only sessions and Task 26 records the measured bytes per wait as a ruling.
- `clock_nanosleep(CLOCK_MONOTONIC, TIMER_ABSTIME)` and `Stopwatch.GetTimestamp()` share a time base on Linux (.NET's Unix `Stopwatch` reads `CLOCK_MONOTONIC` in nanoseconds): inference from the runtime's Unix implementation, not run — Task 23's contract test (`WaitUntil` returns at or after the target in `Now` ticks) verifies it.
- `sched_setscheduler(0, SCHED_FIFO, 10)` succeeds only with `CAP_SYS_NICE` or an `RLIMIT_RTPRIO` of at least 10, else `EPERM`: Linux man page sched(7); Task 24's test accepts either result and checks the read-back for the one it got.
- `LibraryImport` needs `AllowUnsafeBlocks`, which `src/Doment.Platform.Linux/Doment.Platform.Linux.csproj` already sets.
- The clean harness scenario reports requested 600, shown 600, onTime 600 on master before this epic: unverified (A27 says "still reports", and no run record was found in `docs/dforge/reviews`). Task 1's Step 2 runs `timeout 900 tools/harness.sh run clean` before any change and writes the three numbers to the ledger. If they are not 600, A27's baseline goes to the owner as a pending decision before the harness task.
- The spec asks the first congestion task to measure the time for the target to pass 40,000 kbit/s after a 20,000 to 50,000 kbit/s step (A13, review U1). Task 11 tests the controller open loop; the first closed-loop run is Task 22, which takes the measurement and records it as a ruling.
- Plan review round 2 scored coherence 13 (borderline): its three Important findings (the encoder contract's frame size, `HostTransport.FixedTotalKbps`, and `--fixed-bitrate` excluding `--max-bitrate`) and its seven Minor findings were fixed after the round, and the two-round cap ends the review there; the plan proceeds.
- The end-to-end module's 240 s limit is deferred (device-identity register row 8, the owner's Decision 9): this plan adds no test class there.

## Task index

1. Reed-Solomon codec and its throughput benchmark
2. Shared stream types move to Doment.Protocol.Media
3. Media message types and parser
4. Media writer and TCP length prefix
5. Stream parameter bounds
6. Link model
7. Packetiser
8. Frame assembler
9. Pacer and skip test
10. Send history and feedback
11. Congestion controller
12. Control stream
13. Client recovery tracker
14. Host recovery responder
15. Reference encoder and encoder requests
16. Ring and worker carry kinds, outcomes and requests
17. Worker link takes encoder requests
18. Host transport core
19. Client transport core
20. Transport scenario on a clean link
21. Loss, recovery and control runs
22. Congestion runs and the growth measurement
23. Precise clock seam
24. Thread scheduling seam
25. Packet marking on datagram sockets
26. TCP stream transport
27. Simulated networks over the link model
28. Message router entry points and records
29. Host media sessions over UDP
30. Host sessions over TCP
31. Simulated decoder accepts reference frames
32. Client media sessions over UDP
33. Client transport race and TCP sessions
34. Suites and commands move to the media format
35. Wire format 0 is deleted
36. 1,200-byte datagrams
37. Test stream moves to Doment.Core.TestStream
38. Connect options
39. Run summary fields
40. Release builds
41. Harness, bench and build suites
42. Architecture record and register

---

### Task 1: Reed-Solomon codec and its throughput benchmark

**Files:**
- Create: `src/Doment.Core/Transport/ErrorCorrection/ReedSolomon.cs`
- Create: `tests/Doment.Core.Tests/ReedSolomonTests.cs`

**Interfaces:**
- Consumes: nothing
- Produces: `ReedSolomon` (Contracts)

**Items:** 2

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 1 = 6

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Core.Tests/ReedSolomonTests.cs::AnyKShardsRebuild` (unit): for k from 1 to 200 and m from 1 to min(⌈k / 2⌉, 255 − k), shards of 37 bytes filled from SplitMix64 seeded with k × 1000 + m, at least 3 seeded random erasure sets per (k, m) of exactly m shards (data and parity mixed), `Decode` returns true and every data shard equals the original byte for byte (A4); fails today because `ReedSolomon` does not exist.
- `tests/Doment.Core.Tests/ReedSolomonTests.cs::TooFewShardsFail` (unit): k = 10, m = 3 with 4 erasures returns false and leaves present shards unchanged; fails today for the same reason.
- `tests/Doment.Core.Tests/ReedSolomonTests.cs::KnownParity` (unit): k = 2, m = 1, data shards `{0x01}` and `{0x02}`: parity is C[0][0]·1 ⊕ C[0][1]·2 with C[0][i] = 1 / (2 ⊕ i) in GF(2^8) over 0x11D, written inline as its computed byte, pinning the Cauchy matrix of spec section 3; fails today for the same reason.
- `tests/Doment.Core.Tests/ReedSolomonTests.cs::Throughput` (integration, `TimedGroup` collection, Release only): with 1,144-byte shards, the median of 20 encodes of k = 200, m = 50 takes at most 2 ms; the median of 20 decodes rebuilding 50 erased data shards takes at most 4 ms; encoding one second of a 100,000 kbit/s stream at r = 0.25 (12,500,000 bytes in blocks of 200 shards) takes under 250 ms of the thread's CPU time; `GC.GetAllocatedBytesForCurrentThread` grows by 0 across the timed loops; the test writes the three measurements to its output (riskiest assumption); fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: FAIL to build.

Before any change, also run `timeout 900 tools/harness.sh run clean` and write its requested, shown and onTime counts to the ledger (the A27 baseline of Assumptions).

- [ ] **Step 3: Implement**

1. GF(2^8) with polynomial 0x11D: log and exp tables, and per-coefficient 16-entry low and high nibble product tables so a row multiply-accumulate runs as `Ssse3.Shuffle` (or `Avx2.Shuffle` on 32-byte lanes) plus XOR over spans, with a scalar table path when the instructions are absent.
2. `Encode`: parity j = Σᵢ C[j][i] · dᵢ with C[j][i] = 1 / (x_j ⊕ y_i), x_j = k + j, y_i = i (spec section 3). The matrix rows for any (k, m) are computed into preallocated storage sized for 255 shards on first use of that k and cached per k.
3. `Decode`: pick the first k present shards, invert their k × k submatrix of the systematic generator (identity rows for data, Cauchy rows for parity) by Gauss-Jordan in GF(2^8) in preallocated scratch, then rebuild each missing data shard; parity shards are not rebuilt.
4. Run `Throughput` three times. If any bound fails, stop and record `Ruling: MediaLimits.MaxBlockShards is 64` with the measured values in the ledger, set the A4 test's k range to 1..64, and say so in Task 7's brief; otherwise record the measured values as a ledger note.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Core/Transport/ErrorCorrection tests/Doment.Core.Tests/ReedSolomonTests.cs
git commit -m "feat(transport): add Reed-Solomon error correction"
```

### Task 2: Shared stream types move to Doment.Protocol.Media

**Files:**
- Create: `src/Doment.Protocol/Media/StreamTypes.cs`
- Modify: `src/Doment.Protocol/Skeleton/Messages.cs` (delete `BusyReason`, `EndReason`, `StreamParameters` and `Identifier(this EndReason)`)
- Modify: every file `rg -l '\b(EndReason|BusyReason|StreamParameters)\b' src tests tools` lists (44 today): add `using Doment.Protocol.Media;`

**Interfaces:**
- Consumes: nothing
- Produces: `Doment.Protocol.Media` `EndReason`, `BusyReason`, `StreamParameters`, `MediaIdentifiers` (Contracts)

**Items:** 7

**Evaluation:** files 1 - spec 1 - coupling 3 - risk 1 = 6

- [ ] **Step 1: No new test, because the move changes no behaviour: the compiler finds every reference the move misses, and the existing suites (`tests/Doment.Protocol.Tests/walking-skeleton.acceptance.cs`, `tests/Doment.Host.Tests/HostEndpointTests.cs`) exercise every moved member**

- [ ] **Step 2: Run the existing suites before the move**

Run: `timeout 1800 bash build/check.sh test`
Expected: PASS.

- [ ] **Step 3: Implement**

1. `StreamTypes.cs` holds the types exactly as Contracts states: `EndReason` gains `ControlTimeout = 5` (`control-timeout`); `StreamParameters` gains `BitrateKbps = 20000`, `MaxBitrateKbps = 100000`, `Fixed = false` as trailing optional members and keeps today's `InBounds` and `FrameBytes` unchanged in this task (`SkeletonLimits` bounds).
2. Delete the moved types from `Messages.cs`; `SkeletonParser` and `SkeletonWriter` use the Media types; the version-0 wire is unchanged (Hello carries 4 fields; the new fields take their defaults).
3. Add the `using` to every file that stops compiling; no other edit.

- [ ] **Step 4: Run the suites**

Run: `timeout 1800 bash build/check.sh test`
Expected: PASS, the same tests as Step 2.

- [ ] **Step 5: Commit**

```bash
git add src tests tools
git commit -m "refactor(protocol): move stream types to Media"
```

### Task 3: Media message types and parser

**Files:**
- Create: `src/Doment.Protocol/Media/MediaMessages.cs`, `src/Doment.Protocol/Media/MediaParser.cs`
- Create: `tests/Doment.Protocol.Tests/MediaParserTests.cs`

**Interfaces:**
- Consumes: `StreamTypes.cs` (Task 2)
- Produces: `MediaType`, `RecordKind`, `TimingOutcome`, `MediaLimits`, `MediaRejection`, `MediaMessage`, `ControlRecord`, `RecordReader`, `MediaParser` (Contracts)

**Items:** 7, 8

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 2 = 7

- [ ] **Step 1: Write the failing test**

Each case builds its datagram byte by byte in the test (big-endian, the 4-byte header `D`, `M`, 1, type), never through `MediaWriter`:

- `tests/Doment.Protocol.Tests/MediaParserTests.cs::ParsesEveryType` (unit, theory over types 42-49): a well-formed datagram of each type parses to `MediaRejection.None` with every field equal to the bytes written (Media: frame 7, block 1, blocks 2, shard 3, k 4, m 2, flags 0b01, reference 7, frame bytes 9,000, shard bytes 1,144; Feedback: first packet 1,000, count 10, bitmap with bits 0-4 and 6-9 set, nine deltas including one negative; Recover: 5, 4, 5); fails today because `MediaParser` does not exist.
- `tests/Doment.Protocol.Tests/MediaParserTests.cs::RejectsEachRule` (unit, theory, one case per message type and per condition of spec section 12's table, merged rows split into their conditions): each datagram returns the named rejection and the identifier string (`version` for a version-0 datagram, `media-k`, `media-shards`, `media-shard`, `media-block` for blocks 0 and for block ≥ blocks, `media-shard-bytes` for 0 and for 1,145, `media-length`, `media-frame-bytes` for 0 and for 8,388,609, `media-frame-bound`, `media-flags`, `media-kind`, `control-record-length`, `control-record-kind`, `control-record-size` for each record kind, `control-sequence`, `feedback-count` for 0 and 513, `feedback-deltas` for too few and too many deltas, `timing-outcome`, and `length` for each of Timing, Recover, Probe, ProbeReply and Keepalive one byte short and one byte long) and never throws (A3, parser rows); fails today for the same reason.
- `tests/Doment.Protocol.Tests/MediaParserTests.cs::RecordsReadInOrder` (unit): a Control datagram with sequence 3, ack 2 and records StreamRequest, StreamEnd (end reason 5) and Bye yields exactly those three records with their fields, then `done`; `EndReason.ControlTimeout.Identifier()` is `control-timeout`; fails today for the same reason.
- `tests/Doment.Protocol.Tests/MediaParserTests.cs::FuzzNeverThrows` (unit): 100,000 seeded random datagrams of 0 to 1,300 bytes, half starting with a valid header of a random type 42-49, all parse without an exception, and each result is `None` or a named rejection; fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Protocol.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `MediaMessages.cs` per Contracts. Rejection identifiers are spec section 12's strings; `Short` and `Magic` are `short` and `magic` as in `SecureRejection`.
2. `MediaParser.Parse` checks the header (fewer than 4 bytes `Short`, magic, version 1 else `Version`, type 42-49 else `Type`), then the body by type in section 12's row order, so a datagram breaking two rules gets the first row's rejection. Media: `media-length` when shard bytes ≠ datagram length − 24 (the 4-byte header plus 20 bytes of fields, `MediaLimits.MediaHeaderBytes`); `media-frame-bound` when frame bytes > blocks × 200 × shard bytes. Feedback: the bitmap is ⌈count / 8⌉ bytes; deltas are 2 bytes per set bit; `feedback-deltas` when the remaining bytes before the trailing newest-decoded u32 are not 2 × the set bits.
3. `RecordReader.Next` reads kind u8, length u16, body; StreamRequest and StreamAccept bodies are 19 bytes (frames u32, fps u16, width u16, height u16, bitrate u32, max bitrate u32, fixed u8), StreamBusy 1, StreamEnd 17 (four u32 counters then end reason u8), Bye 0. Sequence 0 with any record is `control-sequence`.
4. Safe code only (Global Constraints): explicit loops, `BinaryPrimitives`, no collection expressions.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 600 dotnet test --project tests/Doment.Protocol.Tests -c Release && timeout 900 bash build/check.sh build`
Expected: PASS; DOMENT034 reports nothing for `Doment.Protocol`.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Protocol/Media tests/Doment.Protocol.Tests/MediaParserTests.cs
git commit -m "feat(protocol): parse the media inner types"
```

### Task 4: Media writer and TCP length prefix

**Files:**
- Create: `src/Doment.Protocol/Media/MediaWriter.cs`, `src/Doment.Protocol/Media/LengthPrefixFramer.cs`
- Create: `tests/Doment.Protocol.Tests/MediaWriterTests.cs`

**Interfaces:**
- Consumes: `MediaParser`, `MediaMessages` (Task 3)
- Produces: `MediaWriter`, `LengthPrefixFramer`, `FramerStatus` (Contracts)

**Items:** 5, 7

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 3 = 8
**Lenses:** security

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Protocol.Tests/MediaWriterTests.cs::RoundTrips` (unit, theory over every inner type and record kind): writing each message with the field values of `MediaParserTests.ParsesEveryType` and parsing it returns `None` and the same fields; the written lengths are 24 + shard bytes for Media (1,168 for a 1,144-byte shard), 4 for Keepalive, 33 for Timing, 16 for Probe, 32 for ProbeReply and 16 for Recover; fails today because `MediaWriter` does not exist.
- `tests/Doment.Protocol.Tests/MediaWriterTests.cs::FramerSplitsAndJoins` (unit): three records of 1, 600 and 1,200 bytes framed with `WritePrefix` and pushed one byte at a time, then in one push, then cut at every offset into two pushes, come out of `TryTake` whole and in order; fails today because `LengthPrefixFramer` does not exist.
- `tests/Doment.Protocol.Tests/MediaWriterTests.cs::FramerRejectsBadPrefix` (unit, theory): a prefix of 0 and of 1,201 returns `Malformed`, consumes nothing further, and every later `Push` returns `Malformed` (spec section 12: the connection closes); fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Protocol.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `MediaWriter` per Contracts: every method writes the 4-byte header and the body of spec section 2, returns bytes written, and throws `ArgumentException` only for a destination too short (the writer serves trusted callers; the parser never throws).
2. `LengthPrefixFramer`: a fixed buffer of `capacity` bytes (at least 2 + 1,200); `Push` copies what fits and reports `consumed`; a prefix of 0 or above 1,200 latches `Malformed`. Safe code only.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 600 dotnet test --project tests/Doment.Protocol.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Protocol/Media tests/Doment.Protocol.Tests/MediaWriterTests.cs
git commit -m "feat(protocol): write media types and frame TCP"
```

### Task 5: Stream parameter bounds

**Files:**
- Modify: `src/Doment.Protocol/Media/StreamTypes.cs` (`InBounds`)
- Create: `tests/Doment.Protocol.Tests/StreamParametersTests.cs`
- Modify: `tests/Doment.Protocol.Tests/walking-skeleton.acceptance.cs` (`accept-bounds:frames 100001` becomes `432001`), `tests/Doment.Host.Tests/walking-skeleton.acceptance.cs` (`frames 100001` becomes `432001`) — closed-epic statements rewritten, identifiers kept (spec section 2)

**Interfaces:**
- Consumes: `StreamParameters`, `MediaLimits` (Tasks 2, 3)
- Produces: the final `StreamParameters.InBounds`

**Items:** 8

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 1 = 6

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Protocol.Tests/StreamParametersTests.cs::Bounds` (unit, theory): in bounds: frames 1 and 432,000; fps 10 and 120; bitrate 500 with max 500; bitrate 20,000 with max 100,000; fixed with bitrate 100,000. Out of bounds: frames 0 and 432,001; bitrate 499; max bitrate 100,001; bitrate above max bitrate; fps 9 and 121; width and height 0 and 257 (spec section 6; A26's 432,000 bound); fails today because `InBounds` still checks 100,000 frames and no bitrate.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Protocol.Tests -c Release`
Expected: FAIL on the frame and bitrate rows.

- [ ] **Step 3: Implement**

1. `InBounds`: frames 1 to `MediaLimits.MaxFrames`, fps 10 to 120, width and height 1 to 256, 500 ≤ bitrate ≤ max bitrate ≤ 100,000.
2. The version-0 Hello still carries 4 fields and gets the default bitrates, which are in bounds; the two closed-epic rows move to 432,001.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Protocol.Tests -c Release && timeout 900 dotnet test --project tests/Doment.Host.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Protocol/Media tests/Doment.Protocol.Tests tests/Doment.Host.Tests/walking-skeleton.acceptance.cs
git commit -m "feat(protocol): bound frames and bitrates"
```

### Task 6: Link model

**Files:**
- Create: `src/Doment.Simulation/LinkModel.cs` (`LinkModel`, `LinkProfile`, `JitterMode`, `GilbertElliott`, `SplitMix64`)
- Create: `tests/Doment.Simulation.Tests/LinkModelTests.cs`

**Interfaces:**
- Consumes: nothing
- Produces: `LinkModel`, `LinkProfile`, `JitterMode`, `GilbertElliott`, `SplitMix64` (Contracts)

**Items:** 2

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 1 = 6

- [ ] **Step 1: Write the failing test**

All with frequency 1,000,000,000:

- `tests/Doment.Simulation.Tests/LinkModelTests.cs::DefaultDelays` (unit): `LinkProfile.Default` delivers a packet sent at t exactly at t + 1 ms and drops nothing in 10,000 packets; fails today because `LinkModel` does not exist.
- `tests/Doment.Simulation.Tests/LinkModelTests.cs::JitterModes` (unit): 20 ± 10 ms jitter, 10,000 packets sent 100 µs apart: every delay is within [10, 30] ms; in `OrderPreserving` no delivery time is earlier than the previous packet's; in `Independent` at least one is; fails today for the same reason.
- `tests/Doment.Simulation.Tests/LinkModelTests.cs::RateAndQueue` (unit): at 10,000 kbit/s with a 12,500-byte queue, 1,200-byte packets offered back to back are delivered 960 µs apart (serialisation) and the 12th queued packet onward is dropped while the queue is full; fails today for the same reason.
- `tests/Doment.Simulation.Tests/LinkModelTests.cs::LossRates` (unit, theory): random loss 0.05 over 200,000 packets drops 5% ± 0.3%; Gilbert-Elliott (0.002, 0.25, 1.0) drops 0.8% ± 0.2% and its mean burst length is 4 ± 0.5 packets; fails today for the same reason.
- `tests/Doment.Simulation.Tests/LinkModelTests.cs::ScheduleAndSeed` (unit): a schedule changing the rate from 50,000 to 20,000 kbit/s at 1 s applies to packets offered after 1 s; two models with seed 7 give identical outcomes for the same offers and seed 8 differs (A24's basis); fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Simulation.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `LinkModel.Offer` (spec section 11): apply the newest scheduled profile at `sentAt`; draw loss (random, then the Gilbert-Elliott state step) from `SplitMix64` seeded per instance; with a rate, the packet waits for the link to be free after the previous packet's serialisation, and is tail-dropped when the bytes waiting exceed `QueueBytes`; add delay and a uniform jitter draw; in `OrderPreserving`, delivery is at least the previous delivery.
2. No thread, no clock: times are arguments. Draws happen in a fixed order per offer so a seed reproduces every outcome.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 600 dotnet test --project tests/Doment.Simulation.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Simulation/LinkModel.cs tests/Doment.Simulation.Tests/LinkModelTests.cs
git commit -m "feat(simulation): add the seeded link model"
```

### Task 7: Packetiser

**Files:**
- Create: `src/Doment.Core/Transport/Packetiser.cs`
- Create: `src/Doment.Core/Seams/EncoderRequest.cs` (`FrameKind` only)
- Create: `tests/Doment.Core.Tests/PacketiserTests.cs`

**Interfaces:**
- Consumes: `ReedSolomon` (Task 1), `MediaWriter`, `MediaParser` (Tasks 3, 4), `FrameKind` — declared here in `src/Doment.Core/Seams/EncoderRequest.cs` with only `FrameKind`; Task 15 adds the rest of that file
- Produces: `Packetiser`, `FramePlan`, `FrameKind` (Contracts)

**Items:** 1, 2

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 1 = 6

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Core.Tests/PacketiserTests.cs::Plans` (unit, theory): F = 1 gives 1 shard of 1 byte; F = 1,144 gives 1 shard of 1,144; F = 1,145 gives 2 shards of 573; F = 228,800 gives 200 shards in 1 block; F = 228,801 gives 201 shards in 2 blocks of 101 and 100; with r = 0.25 a 200-shard block gets m = 50, a 1-shard block m = 1, and a 250-shard block is impossible (blocks hold at most 200); `ParityShare(0)` is 0.10, `ParityShare(0.05)` is 0.20, `ParityShare(0.5)` is 0.50; with error correction off m is 0; fails today because `Packetiser` does not exist.
- `tests/Doment.Core.Tests/PacketiserTests.cs::InterleavesAndParses` (unit): a 300,000-byte key frame at r = 0.2 yields Media plaintexts in the order block 0 shard 0, block 1 shard 0, block 0 shard 1, … data before parity within each round; each parses with `MediaParser` to `None`, carries frame, k, m, blocks, flags bit 0 and reference = frame, frame bytes 300,000, and is at most 1,168 bytes; fails today for the same reason.
- `tests/Doment.Core.Tests/PacketiserTests.cs::EncoderTargetFits` (unit, theory): for send targets 500, 8,000, 20,000 and 100,000 kbit/s at 120 fps and r of 0.10 and 0.50, `Plan(MaxFrameBytes(...)).SealedBytes` is at most the per-frame budget and `Plan(MaxFrameBytes(...) + 1).SealedBytes` exceeds it (spec section 6: the packetiser's own arithmetic); fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `Plan`: n = ⌈F / 1,144⌉, S = ⌈F / n⌉, ⌈n / `MediaLimits.MaxBlockShards`⌉ blocks of near-equal k, m = min(max(1, ⌈k × r⌉), 255 − k) or 0 (spec section 3).
2. `Packetiser.Load` copies the frame into a preallocated buffer (last shard zero-padded), computes parity per block with `ReedSolomon`, and `TryNext` writes Media plaintexts in interleaved order. No allocation after construction.
3. `MaxFrameBytes` searches F (binary search over 1 to `maxFrameBytes`) against `sendTargetBytesPerSecond / fps`, key frames sized as 4 × the delta budget (spec sections 4, 6).

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Core/Transport/Packetiser.cs src/Doment.Core/Seams/EncoderRequest.cs tests/Doment.Core.Tests/PacketiserTests.cs
git commit -m "feat(transport): cut frames into shards"
```

### Task 8: Frame assembler

**Files:**
- Create: `src/Doment.Core/Transport/FrameAssembler.cs`
- Create: `tests/Doment.Core.Tests/FrameAssemblerTests.cs`

**Interfaces:**
- Consumes: `ReedSolomon` (Task 1), `MediaMessage` (Task 3), `Packetiser` (Task 7, in tests to produce packets)
- Produces: `FrameAssembler`, `AssembledFrame`, `AssembleStatus` (Contracts)

**Items:** 2, 7

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 2 = 7

- [ ] **Step 1: Write the failing test**

Packets come from `Packetiser` and are fed in the order and with the losses each case names, frequency 1,000,000,000:

- `tests/Doment.Core.Tests/FrameAssemblerTests.cs::CompletesWithAndWithoutParity` (unit): a 300,000-byte frame at r = 0.2 completes with no loss (`UsedParity` false) and with m data shards of each block dropped (`UsedParity` true), bytes equal to the original and trimmed to frame bytes; fails today because `FrameAssembler` does not exist.
- `tests/Doment.Core.Tests/FrameAssemblerTests.cs::LossTimer` (unit): a frame missing more than m shards of a block is reported by `TryTakeLost` exactly when `Advance` passes first packet + max(5 ms, 2 × reordering depth), not before; a later frame's Timing starts the timer of a frame that got no packet at all only when that frame has a packet; with a packet reordered 4 ms behind a higher packet number the timer is 8 ms; after one second without reordering the depth falls back and the timer is 5 ms; fails today for the same reason.
- `tests/Doment.Core.Tests/FrameAssemblerTests.cs::DropsInconsistentAndStale` (unit): a packet whose k, m, blocks, frame bytes, shard bytes, flags or reference differ from its frame's first packet returns `Inconsistent` (theory, one case per field); a packet of a frame 64 or more frames older than the newest returns `Stale`; a repeated shard returns `Duplicate` (A3, receiver drops); fails today for the same reason.
- `tests/Doment.Core.Tests/FrameAssemblerTests.cs::EightBuffers` (unit): with 8 incomplete frames buffered, a packet of a ninth frame makes `TryTakeLost` report the oldest buffered frame (spec section 4); fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. Eight frame buffers of `maxFrameBytes` plus parity room, allocated at construction; per frame: first packet's header fields, per-block shard presence bits, first-packet time.
2. A block is complete at k shards; missing data shards are rebuilt with `ReedSolomon.Decode` then; a frame is complete when all its blocks are (spec section 3).
3. Reordering depth: the largest delay, over the last second, between a packet's arrival and the earlier arrival of a higher packet number; until one second of packets has arrived, 2 × the largest depth seen, at least 5 ms.
4. Window: frames older than newest − 63 are stale.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Core/Transport/FrameAssembler.cs tests/Doment.Core.Tests/FrameAssemblerTests.cs
git commit -m "feat(transport): assemble frames from shards"
```

### Task 9: Pacer and skip test

**Files:**
- Create: `src/Doment.Core/Transport/Pacing/Pacer.cs` (`Pacer`, `SkipTest`)
- Create: `tests/Doment.Core.Tests/PacerTests.cs`

**Interfaces:**
- Consumes: nothing
- Produces: `Pacer`, `SkipTest` (Contracts)

**Items:** 1, 4

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 1 = 6

- [ ] **Step 1: Write the failing test**

Frequency 1,000,000,000:

- `tests/Doment.Core.Tests/PacerTests.cs::BudgetPerMillisecond` (unit): at a send target of 20,000 kbit/s, offering 1,200-byte packets as fast as `CanSend` allows for 1 s, no 1 ms window holds more than ⌈1.5 × 2,500,000 B/s × 1 ms / 1,200 B⌉ + 1 = 5 packets, and the total sent is 1.5 × the target ± 1%; `notBefore` is the next 1 ms refill when the budget is spent; fails today because `Pacer` does not exist.
- `tests/Doment.Core.Tests/PacerTests.cs::OpeningFrameSpansItsInterval` (unit): after `OpeningFrame(400,000, 8.33 ms)`, the 400,000 bytes leave across 8.33 ms ± 1 ms and the next frame is paced at 1.5 × the target; fails today for the same reason.
- `tests/Doment.Core.Tests/PacerTests.cs::SkipCounts` (unit, theory): at a target of 10,000 kbit/s and 120 fps (10,416 bytes per interval), backlogs of 0, 10,416, 10,417, 31,250 and 52,084 bytes give skips 0, 0, 0, 2 and 4 (whole intervals less one, spec section 5); the backlog falls at the target rate and never below zero; after `Exclude()` the next frame's bytes are not admitted; fails today because `SkipTest` does not exist.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `Pacer`: a byte budget refilled every 1 ms at 1.5 × the send target (spec section 5), capped at one refill plus one packet; `OpeningFrame` sets a one-frame rate that empties the frame in its interval.
2. `SkipTest`: backlog = bytes admitted − target × elapsed, floored at 0, re-based when the target changes; `SkipFor` returns ⌊backlog / interval bytes⌋ − 1 when the backlog exceeds one interval, else 0.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Core/Transport/Pacing tests/Doment.Core.Tests/PacerTests.cs
git commit -m "feat(transport): pace packets and test the backlog"
```

### Task 10: Send history and feedback

**Files:**
- Create: `src/Doment.Core/Transport/SendHistory.cs`, `src/Doment.Core/Transport/FeedbackBuilder.cs`
- Create: `tests/Doment.Core.Tests/FeedbackTests.cs`

**Interfaces:**
- Consumes: `MediaWriter`, `MediaParser` (Tasks 3, 4)
- Produces: `SendHistory`, `PacketFate`, `FeedbackBuilder` (Contracts)

**Items:** 3

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 2 = 7

- [ ] **Step 1: Write the failing test**

Frequency 1,000,000,000; Feedback bytes go from `FeedbackBuilder.TryWrite` through `MediaParser` into `SendHistory.Apply`:

- `tests/Doment.Core.Tests/FeedbackTests.cs::Cadence` (unit): with packets arriving every 1 ms, a Feedback is written every 20 ms; with the last packet at t and none after, one more Feedback follows within 100 ms and then none (count 0 is never written); fails today because `FeedbackBuilder` does not exist.
- `tests/Doment.Core.Tests/FeedbackTests.cs::RangeAndLoss` (unit): with packet 5 missing and the loss timer at 10 ms, a Feedback at 5 ms ends before packet 5 and one at 12 ms reports 5 lost; packet 5 arriving at 15 ms is counted in `LateArrivals` and never reported again; `SendHistory.Apply` gives fates whose `SentAt` and `SealedBytes` match what was sent and whose arrival times match within 64 µs (spec section 2); fails today for the same reason.
- `tests/Doment.Core.Tests/FeedbackTests.cs::SplitsLongRanges` (unit): 1,300 unreported packets give three Feedbacks covering 512, 512 and 276 packets in packet-number order; an arrival gap of 3 s (beyond i16 × 64 µs) ends one Feedback and starts the next at that packet; fails today for the same reason.
- `tests/Doment.Core.Tests/FeedbackTests.cs::LossFraction` (unit): with 1,000 packets per second and every 20th reported lost, `LossFraction` is 0.05 ± 0.001 after 2 s, and after 300 ms with 3 of 300 lost it is 0.01 (the Feedback received so far); fails today because `SendHistory` does not exist.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `FeedbackBuilder`: a ring of arrivals by packet number (capacity 4,096), the reported-up-to mark, the loss timer, the newest decoded frame; `TryWrite` follows spec section 2's cadence and range rules and writes Feedback with `MediaWriter.WriteFeedback`.
2. `SendHistory`: a ring of `capacity` entries (packet number, send time, sealed size) shared by every sealed packet of the connection (spec section 5); `Apply` fills `fates` in packet-number order; per-second loss bins for `LossFraction`.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Core/Transport/SendHistory.cs src/Doment.Core/Transport/FeedbackBuilder.cs tests/Doment.Core.Tests/FeedbackTests.cs
git commit -m "feat(transport): report arrivals and match sends"
```

### Task 11: Congestion controller

**Files:**
- Create: `src/Doment.Core/Transport/Congestion/CongestionController.cs` (with the trendline estimator as a private nested class)
- Create: `tests/Doment.Core.Tests/CongestionControllerTests.cs`

**Interfaces:**
- Consumes: `PacketFate` (Task 10)
- Produces: `CongestionController`, `CongestionSettings`, `RateChange`, `RateReason` (Contracts)

**Items:** 3

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 2 = 7

- [ ] **Step 1: Write the failing test**

Fates are synthesised: packets of 1,200 bytes sent at a given rate, arrival = send + base delay + a queueing delay the case defines, frequency 1,000,000,000:

- `tests/Doment.Core.Tests/CongestionControllerTests.cs::GrowsWhenIdle` (unit): starting at 20,000 kbit/s with constant delay and no loss, the target after 1 s of Feedback every 20 ms is 21,600 ± 200 kbit/s (8% per second) and never exceeds `MaxKbps`; fails today because `CongestionController` does not exist.
- `tests/Doment.Core.Tests/CongestionControllerTests.cs::OveruseCuts` (unit): with arrival spacing growing 1 ms per 5 ms group for 100 ms while the receive rate is 18,000 kbit/s, the target falls to 0.85 × 18,000 ± 2% and `TryTakeRateChange` returns `Overuse`; with delay falling, the target holds (`Underuse`); fails today for the same reason.
- `tests/Doment.Core.Tests/CongestionControllerTests.cs::LossCap` (unit, theory): loss fraction 0.2 caps the target at target × 0.9; 0.05 holds the cap; 0.01 lets the cap grow 5% per second; the send target is the lower of the delay and loss targets; fails today for the same reason.
- `tests/Doment.Core.Tests/CongestionControllerTests.cs::SilenceAndBounds` (unit): with packets sent and no Feedback, the target halves at each 500 ms down to 500 kbit/s; with nothing sent and no Feedback, it holds; fails today for the same reason.
- `tests/Doment.Core.Tests/CongestionControllerTests.cs::FixedMode` (unit): with `Fixed` and `FixedTotalKbps` 24,000 the send target starts at 24,000, never exceeds it, falls under overuse like adaptive mode, and `TryTakeRateChange` never reports an encoder target change (spec section 6: in fixed mode the encoder target is not set); fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

Spec section 6 with its starting constants verbatim (5 ms groups, α 0.9, 20 groups, × min(groups, 60) × 4, γ from 12.5 ms with gains 0.039 and 0.0087 clamped to 6-600 ms, 10 ms overuse hold, 0.85 × the 500 ms receive rate, 8% per second growth, additive increase within the last decrease's range, loss thresholds 0.10 and 0.02, 500 ms silence halving, 500 to `MaxKbps`). Rate changes of more than 10% are queued for `TryTakeRateChange`, at most one per second. Fixed buffers only.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Core/Transport/Congestion tests/Doment.Core.Tests/CongestionControllerTests.cs
git commit -m "feat(transport): add delay-based congestion control"
```

### Task 12: Control stream

**Files:**
- Create: `src/Doment.Core/Transport/ControlStream.cs`
- Create: `tests/Doment.Core.Tests/ControlStreamTests.cs`

**Interfaces:**
- Consumes: `MediaWriter`, `MediaParser`, `RecordReader` (Tasks 3, 4)
- Produces: `ControlStream`, `ControlStatus` (Contracts)

**Items:** 5

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 2 = 7

- [ ] **Step 1: Write the failing test**

Two `ControlStream`s exchange plaintexts directly (no link model), frequency 1,000,000,000:

- `tests/Doment.Core.Tests/ControlStreamTests.cs::DeliversInOrderOnce` (unit): 200 records sent with every third datagram dropped one way and every fifth the other way, and with datagrams delivered in reverse order within groups of 4, arrive exactly once and in order; fails today because `ControlStream` does not exist.
- `tests/Doment.Core.Tests/ControlStreamTests.cs::WindowAndAcks` (unit): `Enqueue` returns false with 64 datagrams unacknowledged; an ack-only datagram has sequence 0 and is never acknowledged; a receiver acks within 20 ms of a datagram; a datagram 65 ahead of the next expected is dropped and one 64 ahead is buffered; fails today for the same reason.
- `tests/Doment.Core.Tests/ControlStreamTests.cs::Retransmits` (unit): with a smoothed round trip of 10 ms, an unacknowledged datagram first sent at 0 is resent at 50, 150, 350, 750, 1,550 and 2,550 ms and then every 1 s (intervals 50, 100, 200, 400, 800 ms doubling to the 1 s cap), and at no other time; `TimedOut` turns true 10 s after its first send (spec section 7); fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

Spec section 7: sequence numbers from 1, cumulative ack, one record per datagram (records up to 1,140 bytes), 64-datagram send and receive windows in preallocated slots, resend after max(2 × smoothed round trip, 50 ms) doubling to 1 s, ack within 20 ms (a pending ack rides on the next data datagram or goes alone), 10 s timeout. A datagram whose records the parser rejects returns `Rejected` and is not acknowledged.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Core/Transport/ControlStream.cs tests/Doment.Core.Tests/ControlStreamTests.cs
git commit -m "feat(transport): add the reliable control stream"
```

### Task 13: Client recovery tracker

**Files:**
- Create: `src/Doment.Core/Transport/RecoveryTracker.cs`
- Create: `tests/Doment.Core.Tests/RecoveryTrackerTests.cs`

**Interfaces:**
- Consumes: `MediaWriter` (Task 4)
- Produces: `RecoveryTracker` (Contracts)

**Items:** 2

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 2 = 7

- [ ] **Step 1: Write the failing test**

Frequency 1,000,000,000; Recover plaintexts are parsed with `MediaParser`:

- `tests/Doment.Core.Tests/RecoveryTrackerTests.cs::DecodableChain` (unit): key frame 1 then deltas 2-5 each referencing the previous come out of `TryTakeDecodable` as 1, 2, 3, 4, 5; a recovery frame 9 referencing decoded frame 3 is decodable; fails today because `RecoveryTracker` does not exist.
- `tests/Doment.Core.Tests/RecoveryTrackerTests.cs::HoldsThenGivesUp` (unit): delta 7 complete while its reference 6 is incomplete is held, not taken; when 6 completes, 6 and 7 come out in order; when instead 6 is declared lost, 7 becomes undecodable and `ReferenceLost` is 1; when 6 never completes, 7 becomes undecodable when the loss timer from 7's first packet runs out; fails today for the same reason.
- `tests/Doment.Core.Tests/RecoveryTrackerTests.cs::RecoverCadence` (unit): after frame 6 is lost with newest decoded 5, a Recover (6, 5, 6) is written at once and again every 20 ms until a decodable frame newer than 6 arrives, then none; a second loss at 12 updates the third field to 12; fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

Spec section 4's client rules: per-frame state for the newest 64 frames (kind, reference, complete, decoded, declared lost or undecodable, first-packet time); a frame is decodable when it is a key frame or its reference was decoded; held frames wait for their reference; Recover fields L (first undecodable), G (newest decoded or 0xFFFFFFFF), newest declared.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Core/Transport/RecoveryTracker.cs tests/Doment.Core.Tests/RecoveryTrackerTests.cs
git commit -m "feat(transport): track decodable frames and losses"
```

### Task 14: Host recovery responder

**Files:**
- Create: `src/Doment.Core/Transport/RecoveryResponder.cs`
- Modify: `src/Doment.Core/Seams/EncoderRequest.cs` (`EncoderRequest`)
- Create: `tests/Doment.Core.Tests/RecoveryResponderTests.cs`

**Interfaces:**
- Consumes: `MediaMessage` (Task 3), `FrameKind` (Task 7), `EncoderRequest` (declared here in `src/Doment.Core/Seams/EncoderRequest.cs`; Task 15 adds the rest)
- Produces: `RecoveryResponder`, `EncoderRequest` (Contracts)

**Items:** 2

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 2 = 7

- [ ] **Step 1: Write the failing test**

Frequency 1,000,000,000; frames are reported with `Encoded` at 120 fps:

- `tests/Doment.Core.Tests/RecoveryResponderTests.cs::RecoveryOrKey` (unit): a Recover (L 50, G 45, 50) when frames up to 52 were encoded yields one request `RecoverFrom = 45`; with G 30 (not among the 16 newest) it yields `KeyFrame`; with G 0xFFFFFFFF it yields `KeyFrame`; fails today because `RecoveryResponder` does not exist.
- `tests/Doment.Core.Tests/RecoveryResponderTests.cs::AnswersOnce` (unit): Recovers for the same loss every 20 ms yield one request; no further request while the answer is requested and no lease shows it; after a lease shows the recovery frame, a Recover whose third field is below that frame is ignored; a Recover whose third field is at or past the answer and whose G is older than the answer yields a new answer (lost answer, A31's rule); a key frame produced in place of a recovery frame counts as the answer (spec section 4); fails today for the same reason.
- `tests/Doment.Core.Tests/RecoveryResponderTests.cs::KeyFrameWindow` (unit): two key-frame answers 300 ms apart: the second is requested when 500 ms have passed since the first, not before; a Feedback newest-decoded at or past the loss before then cancels it (A11's rule); `KeyFrames` and `RecoveryFrames` count leases of each kind after the first frame; fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

Spec section 4's host rules: a 16-entry ring of the encoder's newest frames; the last answer's frame number and whether a lease has shown it; the 500 ms key-frame window with a pending, cancellable key-frame request; the ignore rules of the third bullet; a request carries the `number` its caller passed, and a lease shows the answer when its `requestNumber` is at or past that number and its kind is `Recovery` or `Key`.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Core/Transport/RecoveryResponder.cs src/Doment.Core/Seams/EncoderRequest.cs tests/Doment.Core.Tests/RecoveryResponderTests.cs
git commit -m "feat(transport): answer losses with recovery frames"
```

### Task 15: Reference encoder and encoder requests

**Files:**
- Modify: `src/Doment.Core/Seams/EncoderRequest.cs` (`FrameDirective`, `EncodedFrame`, `IRequestEncoder`, `EncoderRequests`)
- Create: `src/Doment.Core/TestStream/ReferenceEncoder.cs` (`ReferenceEncoder`, `ReferenceFrames`, `ReferenceSink`)
- Create: `tests/Doment.Core.Tests/ReferenceEncoderTests.cs`

**Interfaces:**
- Consumes: `FrameKind`, `EncoderRequest` (Tasks 7, 14), `SplitMix64` semantics (the same algorithm as Task 6, reimplemented privately in Core)
- Produces: `FrameDirective`, `EncodedFrame`, `IRequestEncoder`, `EncoderRequests`, `ReferenceEncoder`, `ReferenceFrames`, `ReferenceSink` (Contracts)

**Items:** 2

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 1 = 6

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Core.Tests/ReferenceEncoderTests.cs::SizesAndKinds` (unit): at 20,000 kbit/s and 120 fps, the first frame is a key frame of 4 × 20,833 bytes referencing itself; the next are deltas of 20,833 bytes referencing the previous encoded frame; a directive with `RecoverFrom = 3` gives a recovery frame referencing 3; a target of 8,000 kbit/s makes deltas of 8,333 bytes; fails today because `ReferenceEncoder` does not exist.
- `tests/Doment.Core.Tests/ReferenceEncoderTests.cs::SinkVerifiesEveryByte` (unit): `ReferenceSink` accepts every frame the encoder writes and rejects one with any single byte changed, a header naming another frame, and a truncated frame; fails today for the same reason.
- `tests/Doment.Core.Tests/ReferenceEncoderTests.cs::RequestsMerge` (unit, theory over spec section 4's rules): target newest wins; a new skip count replaces the pending one and `TrySkip` lowers it by one per call; a newer recover-from replaces an older; a key-frame request wins over and clears a pending recover-from; `Used(Key)` clears both key and recover-from, `Used(Recovery)` clears recover-from only; `Directive` returns the number of the newest merged request; 1,000 merges and directives allocate 0 bytes; fails today because `EncoderRequests` does not exist.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `ReferenceFrames.Write`: the 16-byte header of spec section 4 laid out as magic `D` `R` (2 bytes), frame u32, reference u32, kind u8, size u32 (the frame's total bytes), one zero padding byte, then bytes from SplitMix64 seeded by the frame number; `Verify` checks the header against the frame number and length and recomputes the content.
2. `ReferenceEncoder`: `Start` accepts any format up to 256 × 256 at 10 to 120 fps (capture metadata only); `Encode(in CapturedFrame, in FrameDirective, ...)` writes the frame of the directive's kind at the directive's target, its header frame number being `(uint)frame.Sequence`, the number the worker publishes the lease under; waits `processing` on the clock as `SimulatedEncoder` does.
3. A destination smaller than the frame returns `Unsupported` with 0 written, as `VideoEncoderContract` requires of every encoder.
4. `EncoderRequests`: one lock, value fields, no allocation.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Core/Seams/EncoderRequest.cs src/Doment.Core/TestStream tests/Doment.Core.Tests/ReferenceEncoderTests.cs
git commit -m "feat(teststream): add the reference encoder"
```

### Task 16: Ring and worker carry kinds, outcomes and requests

**Files:**
- Modify: `src/Doment.Worker/MediaRing.cs`, `src/Doment.Worker/MediaWorker.cs`
- Modify: `tests/Doment.Worker.Tests/MediaRingTests.cs`, `tests/Doment.Worker.Tests/MediaWorkerTests.cs`

**Interfaces:**
- Consumes: `IRequestEncoder`, `EncoderRequests`, `FrameKind` (Task 15), `TimingOutcome` (Task 3)
- Produces: `RingTake.Outcome`, the new `RingLease` members (Contracts, Doment.Worker)

**Items:** 2, 4

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 3 = 8
**Lenses:** lang-csharp

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Worker.Tests/MediaWorkerTests.cs::OutcomesInFrameOrder` (unit): with a `ReferenceEncoder` and `EncoderRequests` holding a skip of 2 before frame 10, an encoder failing frame 20 (a wrapping test encoder), and a consumer that stops taking for long enough that frames 30-32 find the ring full, `Take` returns frames 0-40 in frame-number order: leases for encoded frames, `RingTake.Outcome` with `Skipped` for 10 and 11, `EncodeFailed` for 20 and `RingDrop` for each dropped frame, each carrying its frame number, capture ticks and the newest request number read; fails today because `RingTake.Outcome` does not exist.
- `tests/Doment.Worker.Tests/MediaWorkerTests.cs::LeasesCarryKind` (unit): after a `KeyFrame` request merged before frame 5, frame 5's lease has `Kind` `Key` and `Reference` 5, frame 6's is `Delta` referencing 5; a plain `IVideoEncoder` (not `IRequestEncoder`) gives every lease `Key` referencing itself; fails today for the same reason.
- `tests/Doment.Worker.Tests/MediaRingTests.cs::SlotSize` (unit): a ring built with slot bytes 1,666,667 holds a key frame of that size and refuses a larger write; fails today because the ring's slot size comes from width × height × 4.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Worker.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `MediaWorker` takes an `EncoderRequests` and, before each captured frame, consumes a pending skip (an outcome, not encoded) or reads the directive and encodes through `IRequestEncoder` when the encoder is one, then calls `Used(kind)`.
2. `MediaRing`: an outcome queue of fixed capacity beside the slots; `Take` returns the lowest frame number among published leases and queued outcomes; a ring drop queues an outcome. One lock as today; no allocation.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Worker.Tests -c Release`
Expected: PASS, three runs in a row.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Worker tests/Doment.Worker.Tests
git commit -m "feat(worker): report kinds, outcomes and requests"
```

### Task 17: Worker link takes encoder requests

**Files:**
- Modify: `src/Doment.Worker/IMediaLink.cs`, `src/Doment.Worker/InProcessWorkerLink.cs`, `src/Doment.Host/HostSession.cs` (passes `parameters.FrameBytes` as slot bytes and ignores `RingTake.Outcome`)
- Modify: `tests/Doment.Host.Tests/FakeMediaLink.cs`, `tests/Doment.Worker.Tests/MediaWorkerTests.cs`

**Interfaces:**
- Consumes: Task 16's ring and worker, `EncoderRequest` (Task 14)
- Produces: `IMediaLink.Request`, `IMediaLink.Start(CaptureFormat, uint, int)` (Contracts)

**Items:** 2

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 2 = 7

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Worker.Tests/MediaWorkerTests.cs::LinkPassesRequests` (unit): an `InProcessWorkerLink` over a `SimulatedCapture` and a `ReferenceEncoder`, started with slot bytes for 20,000 kbit/s at 120 fps; `Request(new EncoderRequest(1, 8000, null, null, false))` makes leases taken after the next frame 8,333 bytes, and `Request(new EncoderRequest(2, null, null, null, true))` makes the next lease a key frame with `RequestNumber` 2; fails today because `IMediaLink.Request` does not exist.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Worker.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `IMediaLink` per Contracts; `InProcessWorkerLink` owns one `EncoderRequests`, `Request` merges into it, `Start` sizes the ring with the given slot bytes.
2. `FakeMediaLink` records requests in a list and gains the new `Start`; the version-0 `HostSession` calls `Start(format, frames, parameters.FrameBytes)` and skips `RingTake.Outcome` takes, so its behaviour is unchanged.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Worker.Tests -c Release && timeout 900 dotnet test --project tests/Doment.Host.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Worker src/Doment.Host/HostSession.cs tests/Doment.Worker.Tests tests/Doment.Host.Tests/FakeMediaLink.cs
git commit -m "feat(worker): take encoder requests on the link"
```

### Task 18: Host transport core

**Files:**
- Create: `src/Doment.Core/Transport/HostTransport.cs`
- Create: `tests/Doment.Core.Tests/HostTransportTests.cs`

**Interfaces:**
- Consumes: `Packetiser` (7), `Pacer`, `SkipTest` (9), `SendHistory` (10), `CongestionController` (11), `RecoveryResponder` (14), `EncoderRequest`, `FrameKind` (15), `MediaWriter` (4)
- Produces: `HostTransport`, `HostTransportSettings` (Contracts)

**Items:** 1, 3, 4

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 2 = 7

- [ ] **Step 1: Write the failing test**

Frequency 1,000,000,000; leases are `ReferenceEncoder` frames passed in directly; Feedback and Recover bytes are written with `MediaWriter`:

- `tests/Doment.Core.Tests/HostTransportTests.cs::SendsFramesPaced` (unit): at 20,000 kbit/s, 120 fps, the opening key frame's packets spread over one frame interval; each later delta frame's packets leave no faster than the pacer allows and span at least half the frame interval; every packet is a Media plaintext of at most 1,168 bytes; after `OnOutcome(11, Skipped, ...)` the next packet is a Timing with outcome 1; fails today because `HostTransport` does not exist.
- `tests/Doment.Core.Tests/HostTransportTests.cs::SkipsOnBacklog` (unit): with Feedback reporting a receive rate of 5,000 kbit/s so the target falls, the next leases make `TryTakeRequest` return a request with `Skip` equal to the backlog's whole intervals less one and a `TargetKbps` from `Packetiser.MaxFrameBytes`; nothing already loaded is dropped; `CongestionSkips` counts the skipped outcomes; fails today for the same reason.
- `tests/Doment.Core.Tests/HostTransportTests.cs::ParityFollowsLoss` (unit): with Feedback reporting 5% loss for one second, the next frame's blocks carry m = ⌈k × 0.20⌉; with `ErrorCorrection` false (TCP) m is 0 and r is never computed; fails today for the same reason.
- `tests/Doment.Core.Tests/HostTransportTests.cs::RecoverDrawsRequest` (unit): a Recover for a lost frame whose G is among the 16 newest yields a request with `RecoverFrom = G`; a lease with `Kind` `Recovery` then counts in `RecoveryFrames`; fails today for the same reason.
- `tests/Doment.Core.Tests/HostTransportTests.cs::FixedTarget` (unit): with `Granted.Fixed` and bitrate 20,000, `TryTakeRequest` never returns a `TargetKbps` other than the one for 20,000 kbit/s at its first request, while the send target still falls under overuse; `HostTransport.FixedTotalKbps` for 20,000 kbit/s at 120 fps over UDP equals ⌈`Packetiser.Plan(20833, 0.50, true).SealedBytes` × 120 × 8 / 1,000⌉; fails today for the same reason.
- `tests/Doment.Core.Tests/HostTransportTests.cs::SkipsOnSendBuffer` (unit, `ErrorCorrection` false, 20,000 kbit/s, 120 fps): `SetQueuedBytes` reports a buffer that drains 10,000 kbit/s (1,250 bytes per ms) while it is non-empty; once it holds more than one frame interval at that rate (10,416 bytes), `TryTakeRequest` returns a `Skip` of the buffer's whole frame intervals at that rate less one; once it holds less, no skip is requested; a 1 s stretch with the buffer at 0 bytes leaves the measured rate unchanged (only non-empty time counts); `CongestionSkips` counts the skipped outcomes; fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. Composition per spec sections 3-6: a queue of loaded frames (one key frame at the granted maximum plus the ring's 8 frames), the packetiser, the pacer at 1.5 × the send target, the skip test, the send history, the controller, the responder, r from the history's loss fraction (0 when error correction is off).
2. `TryNextPacket`: Timing for outcomes and sent frames in frame order, then Media packets as the pacer allows; `notBefore` otherwise. Timing outcome 0 is sent after a frame's last packet with capture, encoded and sent ns.
3. Encoder target requests: a new `TargetKbps` when the computed frame size changes; in fixed mode only the first. `FixedTotalKbps` per Contracts.
4. Rate changes pass through from the controller.
5. Request numbers: one counter from 1; each request taken from the skip test, the target rule or `RecoveryResponder.TryTakeRequest(now, next, ...)` takes the next number.
6. TCP skip rule (spec section 8), used only when `ErrorCorrection` is false: each `SetQueuedBytes(bytes, now)` computes the bytes drained since the previous call (previous occupancy + sealed bytes passed to `Sent` since then − `bytes`); the time since the previous call counts only when the previous occupancy was above 0. The drain rate is drained bytes over counted time for the last 1 s of counted time. While the occupancy exceeds one frame interval at that rate, the skip count is its whole frame intervals at that rate less one, requested as the UDP skip test's count is.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Core/Transport/HostTransport.cs tests/Doment.Core.Tests/HostTransportTests.cs
git commit -m "feat(transport): compose the host transport core"
```

### Task 19: Client transport core

**Files:**
- Create: `src/Doment.Core/Transport/ClientTransport.cs`
- Create: `tests/Doment.Core.Tests/ClientTransportTests.cs`

**Interfaces:**
- Consumes: `FrameAssembler` (8), `FeedbackBuilder` (10), `RecoveryTracker` (13), `Packetiser` (7, in tests)
- Produces: `ClientTransport`, `ClientTransportSettings` (Contracts)

**Items:** 2, 5, 8

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 2 = 7

- [ ] **Step 1: Write the failing test**

Frequency 1,000,000,000; Media packets come from `Packetiser` over `ReferenceEncoder` frames:

- `tests/Doment.Core.Tests/ClientTransportTests.cs::DeliversDecodableFrames` (unit): key frame 0 and deltas 1-9 delivered complete come out of `TryTakeFrame` in order with their bytes; `KeyFrames` is 0 (the first key frame is not counted) and a later key frame counts 1; fails today because `ClientTransport` does not exist.
- `tests/Doment.Core.Tests/ClientTransportTests.cs::LossBecomesRecover` (unit): frame 5 losing more than m shards of a block is lost when the loss timer runs out, `LostInNetwork` is 1, deltas 6-8 become undecodable (`ReferenceLost` 3), and `TryNextOutgoing` returns a Recover (5, 4, 8) at once and every 20 ms; a recovery frame 9 referencing 4 is delivered and the Recovers stop; fails today for the same reason.
- `tests/Doment.Core.Tests/ClientTransportTests.cs::FeedbackFlows` (unit): packets arriving every 1 ms produce a Feedback every 20 ms whose newest-decoded field is the newest frame passed to `Decoded`; `FecRecoveredFrames` counts frames that needed parity; fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. Media into the assembler; complete frames into the tracker; lost frames into the tracker as lost; Timing starts loss timers (spec section 3); the assembler's loss timer feeds the feedback builder and the tracker.
2. `TryNextOutgoing` writes Recover before Feedback when both are due.
3. Counters per Contracts; `MediaInconsistent` and `MediaStale` from the assembler's statuses.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Core/Transport/ClientTransport.cs tests/Doment.Core.Tests/ClientTransportTests.cs
git commit -m "feat(transport): compose the client transport core"
```

### Task 20: Transport scenario on a clean link

**Files:**
- Create: `tests/Doment.Core.Tests/TransportScenario.cs`
- Create: `tests/Doment.Core.Tests/media-transport.acceptance.cs`

**Interfaces:**
- Consumes: `HostTransport` (18), `ClientTransport` (19), `LinkModel` (6), `ReferenceEncoder`, `EncoderRequests` (15)
- Produces: `TransportScenario`, `ScenarioSettings`, `ScenarioResult` (Contracts, Test helpers)

**Items:** 1

**Evaluation:** files 1 - spec 2 - coupling 1 - risk 1 = 5

- [ ] **Step 1: Write the failing test**

Class `MediaTransportAcceptance` in `TimedGroup`; each run names its link, seed and bitrate as spec section 11 says (one bitrate: `--bitrate` and `--max-bitrate` both at it; the default link otherwise):

- `tests/Doment.Core.Tests/media-transport.acceptance.cs::a5_a_clean_600_frame_run_at_120_fps_and_20000_kbps_delivers_every_frame_byte_for_byte_in_order` (integration): every presented frame passes `ReferenceSink`, presented frames are 0-599 in order; fails today because `TransportScenario` does not exist.
- `tests/Doment.Core.Tests/media-transport.acceptance.cs::a6_pacing_keeps_every_1_ms_window_under_the_budget_and_spreads_each_delta_frame_over_half_its_interval` (integration): over the trace of the same run, no 1 ms window holds more packets of one frame than ⌈1.5 × total rate × 1 ms / 1,200 B⌉ + 1, the opening frame excepted, and each delta frame's packets span at least 4.17 ms; fails today for the same reason.
- `tests/Doment.Core.Tests/media-transport.acceptance.cs::a23_the_transport_cores_allocate_nothing_per_frame_after_frame_120_of_1200` (integration): `HostAllocatedBytes` and `ClientAllocatedBytes` are 0 from frame 120 to 1,199; fails today for the same reason.
- `tests/Doment.Core.Tests/media-transport.acceptance.cs::a24_two_runs_with_the_same_seed_give_identical_traces_and_presented_frames` (integration): two runs at 5% random loss, seed 11, produce equal `PacketTrace` and `Presented` sequences, and seed 12 differs; fails today for the same reason.


- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `TransportScenario`: one virtual clock; an event loop stepping, in time order, captures at 1 / fps (frame n's capture time n / fps, skipped frames reported as `Skipped` outcomes from the requests' skip count), `HostTransport.TryNextPacket` sends through the down link, client deliveries, `ClientTransport.TryNextOutgoing` through the up link, and each core's `NextDue`. Packet numbers count from 1 per direction (the sealed packet number, spec section 2); no sealing (the scenario measures transport, and sealed sizes are plaintext + 32).
2. `PacketTrace`, `Presented`, `SendTargetKbps`, `CaptureToReceive` (capture time to the time the last packet completing the frame arrived), allocation per frame measured with `GC.GetAllocatedBytesForCurrentThread` around the core calls only.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add tests/Doment.Core.Tests/TransportScenario.cs tests/Doment.Core.Tests/media-transport.acceptance.cs
git commit -m "test(transport): run the cores over a clean link"
```

### Task 21: Loss, recovery and control runs

**Files:**
- Modify: `tests/Doment.Core.Tests/media-transport.acceptance.cs`, `tests/Doment.Core.Tests/TransportScenario.cs` (`Drop`, `Outages`, `ControlRecords`)
- Modify (only as the runs demand, each change named in the commit body): `src/Doment.Core/Transport/HostTransport.cs`, `ClientTransport.cs`, `RecoveryResponder.cs`, `RecoveryTracker.cs`, `FrameAssembler.cs`, `ControlStream.cs`

**Interfaces:**
- Consumes: `TransportScenario` (Task 20), `ControlStream` (Task 12)
- Produces: nothing new

**Items:** 2, 5

**Evaluation:** files 1 - spec 2 - coupling 1 - risk 2 = 6

- [ ] **Step 1: Write the failing test**

All at 120 fps and 20,000 kbit/s, 60 s unless named; seeds fixed per test:

- `tests/Doment.Core.Tests/media-transport.acceptance.cs::a7_at_1_percent_loss_99_percent_of_frames_are_presented_and_no_key_frame_follows_the_first` (integration): 1% random loss: at least 99% of the 7,200 requested frames presented, `KeyFrames` 0 (A7); Task 20's settings already carry loss, burst and jitter, so this run and a8, a9 and a33 are acceptance runs over Tasks 7-19 that may pass at once; Step 2 records which of them failed and their measured values.
- `tests/Doment.Core.Tests/media-transport.acceptance.cs::a8_at_5_percent_loss_95_percent_of_frames_are_presented_and_at_most_one_key_frame_follows_the_first` (integration): 5% random loss: at least 95% presented, `KeyFrames` at most 1 (A8); an acceptance run as a7 says.
- `tests/Doment.Core.Tests/media-transport.acceptance.cs::a9_under_burst_loss_93_percent_are_presented_with_one_answer_per_episode_and_no_key_frame` (integration): Gilbert-Elliott (0.002, 0.25, 1.0): at least 93% presented, `KeyFrames` 0, and each loss episode (a run of frames declared lost or undecodable between two decodable frames) is followed by at most one recovery or key frame (A9); an acceptance run as a7 says.
- `tests/Doment.Core.Tests/media-transport.acceptance.cs::a10_a_50_ms_outage_ends_with_a_recovery_frame_and_a_200_ms_outage_with_one_key_frame` (integration): a 50 ms outage at 10 s (all packets dropped both ways) makes the next decodable frame a recovery frame referencing a frame the client had decoded; a 200 ms outage makes it one key frame (A10); fails today because the scenario has no outage hook.
- `tests/Doment.Core.Tests/media-transport.acceptance.cs::a11_repeated_recovers_draw_one_answer_and_key_frames_stay_500_ms_apart` (integration): while Recovers for one loss repeat every 20 ms the host sends exactly one recovery or key frame for it; over the run no two key frames are within 500 ms; a Recover arriving while a key-frame answer is partly received draws no second answer (A11); fails today because the scenario has no `Drop` hook to hold the answer back.
- `tests/Doment.Core.Tests/media-transport.acceptance.cs::a16_control_records_cross_20_percent_loss_and_jitter_exactly_once_in_order` (integration): two `ControlStream`s over link models with 20% random loss and 20 ± 10 ms independent jitter carry 1,000 records exactly once and in order; a Bye sent at 20% loss is delivered (A16; the host ending its session on a Bye sent through 20% loss is checked by Task 29's `ByeThroughLoss`); fails today because the scenario carries no control traffic.
- `tests/Doment.Core.Tests/media-transport.acceptance.cs::a23_with_control_traffic_and_5_percent_loss_the_cores_still_allocate_nothing_after_frame_120` (integration): 1,200 frames, 5% random loss both ways, `ControlRecords` 1,000: `HostAllocatedBytes` and `ClientAllocatedBytes`, now measured around the control streams' calls too, are 0 from frame 120 to 1,199 (A23 with the control stream); fails today because the scenario carries no control traffic.
- `tests/Doment.Core.Tests/media-transport.acceptance.cs::a31_a_dropped_recovery_frame_is_answered_again_within_100_ms_and_a_round_trip` (integration): the recovery frame answering a loss is dropped on the link; the host answers again and a decodable frame is presented within 100 ms plus one round trip of the drop (A31); fails today because the scenario cannot drop a chosen packet.
- `tests/Doment.Core.Tests/media-transport.acceptance.cs::a33_jitter_without_loss_declares_nothing_lost_in_either_jitter_mode` (integration, theory over `OrderPreserving` and `Independent`): 20 ± 10 ms jitter, no loss: no frame declared lost, no Recover sent, every frame presented (A33); an acceptance run as a7 says.


- [ ] **Step 2: Run test to verify it fails**

Add a7, a8, a9 and a33 first and run: `timeout 1800 dotnet test --project tests/Doment.Core.Tests -c Release --filter "FullyQualifiedName~a7_|FullyQualifiedName~a8_|FullyQualifiedName~a9_|FullyQualifiedName~a33_"`, recording in the ledger which failed and their measured values; then add the other tests and run the project.
Expected: the second run FAILS to build (`Drop`, `Outages` and `ControlRecords` do not exist).

- [ ] **Step 3: Implement**

1. The scenario settings `Drop`, `Outages` and `ControlRecords` of Contracts; the allocation measure covers the control streams' calls.
2. Fix each failing run at its cause in the cores, keeping spec sections 3 and 4's rules; a constant the spec calls a starting constant changes only with a `Ruling:` ledger line naming the old and new value and the run that needed it.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 1800 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: PASS, twice in a row.

- [ ] **Step 5: Commit**

```bash
git add tests/Doment.Core.Tests src/Doment.Core/Transport
git commit -m "test(transport): recover from loss and outages"
```

### Task 22: Congestion runs and the growth measurement

**Files:**
- Modify: `tests/Doment.Core.Tests/media-transport.acceptance.cs`, `tests/Doment.Core.Tests/TransportScenario.cs` (capacity schedules, fixed mode)
- Modify (only as the runs demand, each change named in the commit body): `src/Doment.Core/Transport/HostTransport.cs`, `src/Doment.Core/Transport/Congestion/CongestionController.cs`, `src/Doment.Core/Transport/Pacing/Pacer.cs`

**Interfaces:**
- Consumes: `TransportScenario` (Task 20)
- Produces: nothing new

**Items:** 3, 4

**Evaluation:** files 1 - spec 2 - coupling 1 - risk 2 = 6

- [ ] **Step 1: Write the failing test**

Links with a rate keep a queue of at least 1 s at the link's rate (A12, A15):

- `tests/Doment.Core.Tests/media-transport.acceptance.cs::a12_after_a_step_down_to_20000_the_send_rate_is_at_most_21000_within_1_s` (integration): capacity steps from 50,000 to 20,000 kbit/s at 10 s (start 50,000, max 100,000): the host's send rate averaged over 200 ms is at most 21,000 kbit/s from 11 s and stays there to 30 s (A12); fails today because the scenario has no capacity schedule.
- `tests/Doment.Core.Tests/media-transport.acceptance.cs::a13_after_a_step_up_the_target_rises_within_1_s_and_does_not_fall_back_for_10_s` (integration): capacity steps from 20,000 to 50,000 kbit/s at 10 s: the send target at 11 s is above the one at 10 s and is never below that value from 11 s to 21 s; the test writes the time from the step until the target passes 40,000 kbit/s (A13); fails today for the same reason.
- `tests/Doment.Core.Tests/media-transport.acceptance.cs::a14_a_fixed_bitrate_holds_through_a_capacity_step_with_correction_and_recovery_running` (integration): fixed bitrate 20,000, capacity steps from 50,000 to 30,000 kbit/s: every encoder target request is 20,000 kbit/s's frame size, error correction carries parity and a dropped frame is still recovered (A14); fails today because the scenario has no `Fixed` or `Capacity` setting.
- `tests/Doment.Core.Tests/media-transport.acceptance.cs::a15_a_fixed_bitrate_twice_the_capacity_keeps_delay_under_100_ms_by_skipping` (integration): fixed bitrate 20,000 over a 10,000 kbit/s link for 10 s: from 2 s no presented frame's capture-to-receive time exceeds 100 ms, at least one frame per 100 ms is presented, and `CongestionSkips` is above 0 (A15); fails today for the same reason.
- `tests/Doment.Core.Tests/media-transport.acceptance.cs::a35_after_a_step_down_delay_stays_under_100_ms_from_2_s_after_the_step` (integration): A12's run with the controller on: from 2 s after the step no presented frame's capture-to-receive time exceeds 100 ms (A35); fails today because the scenario has no capacity schedule.


- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 1800 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: FAIL; record each failure and its measured value.

- [ ] **Step 3: Implement**

1. The scenario settings `Fixed` and `Capacity` of Contracts (`Capacity` through `LinkModel.Schedule`).
2. Fix each failing run at its cause, under Task 21's rule for starting constants.
3. Record `Ruling: after a 20,000 to 50,000 kbit/s step the send target passes 40,000 kbit/s after <t> s on the link model (A13, review U1)` in the ledger with the measured time.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 1800 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: PASS, twice in a row.

- [ ] **Step 5: Commit**

```bash
git add tests/Doment.Core.Tests src/Doment.Core/Transport
git commit -m "test(transport): follow capacity and bound delay"
```

### Task 23: Precise clock seam

**Files:**
- Create: `src/Doment.Platform.Linux/PreciseClock.cs`
- Create: `tests/Doment.Core.Tests/MonotonicClockContract.cs`, `tests/Doment.Platform.Linux.Tests/PreciseClockTests.cs`
- Modify: `tests/Doment.Simulation.Tests/ClockTests.cs` (a `ManualClockContract` subclass), `tests/Doment.Simulation.Tests/Doment.Simulation.Tests.csproj` and `tests/Doment.Platform.Linux.Tests/Doment.Platform.Linux.Tests.csproj` (compile the contract), `build/timing-tests.txt` (A22's test)

**Interfaces:**
- Consumes: `IMonotonicClock`
- Produces: `PreciseClock` (Contracts)

**Items:** 9

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 2 = 7

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Core.Tests/MonotonicClockContract.cs::WaitReachesTarget` (unit, abstract, run by `ManualClockContract` and `PreciseClockContract`): `WaitUntil(Now + Frequency / 100)` returns true with `Now` at or past the target; a cancelled token returns false; fails today because the contract does not exist.
- `tests/Doment.Platform.Linux.Tests/PreciseClockTests.cs::SharesSystemClockScale` (unit): `PreciseClock.Instance.Frequency == SystemClock.Instance.Frequency` and two reads bracket a `SystemClock` read; fails today because `PreciseClock` does not exist.
- `tests/Doment.Platform.Linux.Tests/PreciseClockTests.cs::CancelReturnsWithin10Ms` (unit): a `WaitUntil` 1 s ahead, cancelled from another thread, returns false within 10 ms of the cancel; fails today for the same reason.
- `tests/Doment.Platform.Linux.Tests/PreciseClockTests.cs::a22_ten_thousand_1_ms_waits_overshoot_at_most_200_us_at_p99_and_use_under_5_percent_of_a_core` (integration, timed collection): over 10,000 waits of 1 ms the p99 overshoot is at most 200 µs and the thread's CPU time is under 5% of the wall time (A22); fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Platform.Linux.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `PreciseClock.WaitUntil`: convert the target ticks to a `timespec` on `CLOCK_MONOTONIC` and call `clock_nanosleep(CLOCK_MONOTONIC, TIMER_ABSTIME, ...)` through `LibraryImport`, in slices of at most 5 ms so a cancellation is seen within 10 ms; `EINTR` repeats.
2. Add A22's fully qualified name to `build/timing-tests.txt` with a comment line naming spec section 13.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Platform.Linux.Tests -c Release && timeout 900 dotnet test --project tests/Doment.Simulation.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Platform.Linux/PreciseClock.cs tests build/timing-tests.txt
git commit -m "feat(linux): add the precise clock"
```

### Task 24: Thread scheduling seam

**Files:**
- Create: `src/Doment.Core/Seams/IMediaThreadScheduling.cs`, `src/Doment.Platform.Linux/LinuxThreadScheduling.cs` (with `ThreadPolicy`), `src/Doment.Simulation/SimulatedThreadScheduling.cs`
- Create: `tests/Doment.Core.Tests/ThreadSchedulingContract.cs`, `tests/Doment.Platform.Linux.Tests/ThreadSchedulingTests.cs`, `tests/Doment.Simulation.Tests/SimulatedThreadSchedulingTests.cs`
- Modify: `tests/Doment.Simulation.Tests/Doment.Simulation.Tests.csproj`, `tests/Doment.Platform.Linux.Tests/Doment.Platform.Linux.Tests.csproj` (compile the contract)

**Interfaces:**
- Consumes: nothing
- Produces: `IMediaThreadScheduling`, `SchedulingResult`, `LinuxThreadScheduling`, `ThreadPolicy`, `SimulatedThreadScheduling` (Contracts)

**Items:** 9

**Evaluation:** files 2 - spec 1 - coupling 2 - risk 2 = 7

The interface is given verbatim:

```csharp
namespace Doment.Core.Seams;

public interface IMediaThreadScheduling
{
    SchedulingResult Raise();
}

public enum SchedulingResult
{
    Raised,
    NotPermitted,
}
```

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Core.Tests/ThreadSchedulingContract.cs::RaiseIsRepeatable` (unit, abstract, run by the simulated and the Linux implementation): two `Raise` calls on one thread return the same result and never throw; fails today because the contract does not exist.
- `tests/Doment.Platform.Linux.Tests/ThreadSchedulingTests.cs::a34_raise_reads_back_fifo_10_or_the_old_policy` (unit, on a new thread): `ThreadPolicy.Current()` before; after `Raise`, `(1, 10)` when it returned `Raised`, the old pair when `NotPermitted` (A34, Linux half); fails today because `LinuxThreadScheduling` does not exist.
- `tests/Doment.Simulation.Tests/SimulatedThreadSchedulingTests.cs::ReturnsConfigured` (unit): `new SimulatedThreadScheduling(NotPermitted).Raise()` returns `NotPermitted` and `Calls` is 1; fails today because the class does not exist.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Platform.Linux.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

`sched_setscheduler(0, SCHED_FIFO, &{10})` through `LibraryImport`; `EPERM` gives `NotPermitted`; any other error also gives `NotPermitted` (the session streams either way). `ThreadPolicy.Current` reads `sched_getscheduler(0)` and `sched_getparam(0, ...)`.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Platform.Linux.Tests -c Release && timeout 900 dotnet test --project tests/Doment.Simulation.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Core/Seams/IMediaThreadScheduling.cs src/Doment.Platform.Linux src/Doment.Simulation/SimulatedThreadScheduling.cs tests
git commit -m "feat(seams): add media thread scheduling"
```

### Task 25: Packet marking on datagram sockets

**Files:**
- Create: `src/Doment.Core/Transport/TrafficClassStatus.cs`
- Modify: `src/Doment.Core/Transport/IDatagramSocket.cs` (the default member), `src/Doment.Core/Transport/UdpDatagramSocket.cs`, `src/Doment.Simulation/SimulatedDatagramNetwork.cs` (`Marking`)
- Create: `tests/Doment.Core.Tests/TrafficClassContract.cs`
- Modify: `tests/Doment.Core.Tests/UdpDatagramSocketTests.cs`, `tests/Doment.Simulation.Tests/SimulatedDatagramNetworkTests.cs`, `tests/Doment.Simulation.Tests/Doment.Simulation.Tests.csproj` (`<Compile Include="../Doment.Core.Tests/TrafficClassContract.cs" />`)

**Interfaces:**
- Consumes: nothing
- Produces: `TrafficClassStatus`, `IDatagramSocket.SetTrafficClass` (Contracts)

**Items:** 6

**Evaluation:** files 2 - spec 1 - coupling 2 - risk 2 = 7

The additions are given verbatim:

```csharp
public enum TrafficClassStatus
{
    Marked,
    Unsupported,
    Failed,
}

// in IDatagramSocket
TrafficClassStatus SetTrafficClass(int dscp) => TrafficClassStatus.Unsupported;
```

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Core.Tests/UdpDatagramSocketTests.cs::MarksDscp34` (integration, Linux): `SetTrafficClass(34)` on a loopback `UdpDatagramSocket` returns `Marked` and `GetSocketOption(IP, TypeOfService)` reads 0x88 (A20, UDP socket); fails today because `SetTrafficClass` does not exist.
- `tests/Doment.Core.Tests/TrafficClassContract.cs::MarkingReportsItsStatusAndKeepsTheSocketWorking` (unit, abstract with `abstract IDatagramSocket CreateSocket()`, `abstract IDatagramSocket CreatePeer()` and `abstract TrafficClassStatus Expected`; run by `UdpTrafficClassContract` in `UdpDatagramSocketTests.cs` with `Expected` `Marked` on Linux, and by three subclasses in `SimulatedDatagramNetworkTests.cs`, `SimulatedMarkedContract`, `SimulatedUnsupportedContract` and `SimulatedFailedContract`, each setting the network's `Marking` to its `Expected`): `SetTrafficClass(34)` on a fresh socket returns `Expected`, a second call returns it again, and a 100-byte datagram sent after marking to the peer arrives unchanged (spec section 9, seam rule 6); fails today because `SetTrafficClass` and `Marking` do not exist.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

`UdpDatagramSocket.SetTrafficClass`: on Windows return `Unsupported` without setting anything (spec section 9); otherwise set `TypeOfService` to dscp << 2 for IPv4 (and `IPv6` traffic class for an IPv6 socket), read it back, `Marked` when equal, `Failed` on a `SocketException` or a different value.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release && timeout 900 dotnet test --project tests/Doment.Simulation.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Core/Transport src/Doment.Simulation/SimulatedDatagramNetwork.cs tests
git commit -m "feat(transport): mark datagram sockets with DSCP"
```

### Task 26: TCP stream transport

**Files:**
- Create: `src/Doment.Core/Transport/StreamTransport.cs` (interfaces, enums, `StreamBufferBytes`), `src/Doment.Core/Transport/TcpStreamTransport.cs` (`TcpStreamListener`, `TcpStreamConnection`, `SocketReadiness`)
- Create: `tests/Doment.Core.Tests/TcpStreamTests.cs`

**Interfaces:**
- Consumes: `LengthPrefixFramer` (Task 4), `TrafficClassStatus` (Task 25)
- Produces: `IStreamListener`, `IStreamConnection`, `StreamSend`, `StreamReceive`, `IReadinessWait`, `TcpStreamListener`, `TcpStreamConnection`, `SocketReadiness`, `StreamBufferBytes` (Contracts)

**Items:** 5, 6

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 3 = 8
**Lenses:** security, lang-csharp

- [ ] **Step 1: Write the failing test**

Over loopback:

- `tests/Doment.Core.Tests/TcpStreamTests.cs::RecordsCrossWhole` (integration): 10,000 records of 1 to 1,200 bytes sent from two threads at once on one connection arrive whole, each equal to one sent record, and per thread in order (spec section 8: whole records under one lock); fails today because `TcpStreamConnection` does not exist.
- `tests/Doment.Core.Tests/TcpStreamTests.cs::BufferBound` (integration): with the peer not reading, `Send` returns `Full` once `QueuedBytes` reaches `StreamBufferBytes` less the reserved room, while a `reserved: true` record still queues; `SO_SNDBUF` reads at most 2 × 64 KiB (Linux doubles it); fails today for the same reason.
- `tests/Doment.Core.Tests/TcpStreamTests.cs::BadPrefixCloses` (integration, theory over prefixes 0 and 1,201 written raw by a plain `Socket`): `TryReceive` returns `Closed` and the connection is closed (spec section 12); fails today for the same reason.
- `tests/Doment.Core.Tests/TcpStreamTests.cs::MarksAndWaits` (integration, Linux): the listener and an accepted connection return `Marked` from `SetTrafficClass(34)` and read back 0x88 (A20, TCP); `SocketReadiness.Wait` returns true within 5 ms of a datagram, a connection, or a record arriving, and false after its timeout with none; 1,000 waits with reused lists allocate the bytes the test writes to its output (Assumptions: recorded); fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `TcpStreamListener.Open`: non-blocking listening socket on the given endpoint. `TryAccept` accepts one pending connection, non-blocking.
2. `TcpStreamConnection`: non-blocking socket, `NoDelay`, `SO_SNDBUF` 64 KiB, `TCP_NOTSENT_LOWAT` 16 KiB where the option is accepted; a user-space ring of `StreamBufferBytes` bytes; `Send` writes prefix and record into the ring under one lock, then sends what the kernel takes; `TryReceive` drains the socket into a `LengthPrefixFramer`; `Malformed` closes.
3. `SocketReadiness.Wait`: `Socket.Select` over the UDP socket, the listener and every connection for reading, plus connections with queued bytes for writing, with lists kept between calls; on writability it flushes those connections.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: PASS, three runs in a row; the allocation per wait is recorded in the ledger.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Core/Transport tests/Doment.Core.Tests/TcpStreamTests.cs
git commit -m "feat(transport): carry sealed records over TCP"
```

### Task 27: Simulated networks over the link model

**Files:**
- Modify: `src/Doment.Simulation/SimulatedDatagramNetwork.cs`
- Create: `src/Doment.Simulation/SimulatedStreamNetwork.cs`
- Modify: `tests/Doment.Simulation.Tests/SimulatedDatagramNetworkTests.cs`; Create: `tests/Doment.Simulation.Tests/SimulatedStreamNetworkTests.cs`

**Interfaces:**
- Consumes: `LinkModel` (Task 6), `IStreamListener`, `IStreamConnection`, `IReadinessWait` (Task 26)
- Produces: the `SimulatedDatagramNetwork` and `SimulatedStreamNetwork` members of Contracts

**Items:** 5

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 2 = 7

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Simulation.Tests/SimulatedDatagramNetworkTests.cs::LinkDelaysAndDrops` (unit, `ManualClock`): with `Link(a, b, new LinkModel(profile 10 ms, 10% loss, seed 3))`, datagrams from a are received by b no earlier than 10 ms after sending on the injected clock, about 10% are dropped, and b to a is unaffected; existing `Drop` rules still apply first; fails today because `Link` does not exist.
- `tests/Doment.Simulation.Tests/SimulatedDatagramNetworkTests.cs::RefusesUdpAndSignals` (unit): after `RefuseUdp(true)` no datagram is delivered; `Readiness(socket).Wait` returns as soon as a datagram for that socket is queued; fails today for the same reason.
- `tests/Doment.Simulation.Tests/SimulatedStreamNetworkTests.cs::PipesInOrderAtRate` (unit, `ManualClock`): with `Pipe(a, b, 10,000, 65,536)`, 1,000 records of 1,200 bytes arrive in order, their delivery spaced by the pipe's rate; the sender's kernel buffer fills to 65,536 bytes and further bytes stay in the connection's user-space buffer (`QueuedBytes` grows); `Schedule(a, b, 1 s, 30,000)` triples the delivery rate after 1 s; `Marking` is returned by listener and connections; fails today because `SimulatedStreamNetwork` does not exist.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Simulation.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `SimulatedDatagramNetwork`: an injected clock (default `SystemClock.Instance`), per-direction `LinkModel`s giving each datagram a delivery time; `TryReceive` waits on the injected clock for the earliest due datagram; a shared signal per socket backs `Readiness`.
2. `SimulatedStreamNetwork`: in-order pipes with a rate, a kernel send buffer of the given size, a capacity schedule; connections implement `IStreamConnection` with the user-space buffer of `StreamBufferBytes` and the same whole-record rule as Task 26.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Simulation.Tests -c Release && timeout 1800 bash build/check.sh test`
Expected: PASS; every existing user of `SimulatedDatagramNetwork` passes unchanged.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Simulation tests/Doment.Simulation.Tests
git commit -m "feat(simulation): run networks over the link model"
```

### Task 28: Message router entry points and records

**Files:**
- Modify: `src/Doment.Host/MessageRouter.cs`
- Modify: `tests/Doment.Host.Tests/PolicyTests.cs`

**Interfaces:**
- Consumes: `MediaType`, `RecordKind` (Task 3), `PolicyDecisionPoint`
- Produces: `MediaEntryPoints`, `MediaHostSent`, `RecordEntryPoints`, `HostSentRecords`, `AuthorizeRecord` (Contracts)

**Items:** 7

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 3 = 8
**Lenses:** security

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Host.Tests/PolicyTests.cs::a29_every_inner_type_and_record_kind_is_in_exactly_one_list_and_type_42_is_the_one_both_sides_send` (unit): walking every value of `MediaType` and `RecordKind`, each is in exactly one of `MediaEntryPoints`, `MediaHostSent`, `RecordEntryPoints` and `HostSentRecords`, except `MediaType.Control`, which is in `MediaEntryPoints` and named by the test as the type both sides send; `SecureType.Closed` and `Denied` stay in `HostSentInner` (A29); fails today because the lists do not exist.
- `tests/Doment.Host.Tests/PolicyTests.cs::StreamRequestNeedsVideo` (unit): `AuthorizeRecord(StreamRequest, ...)` for a device whose capabilities refuse `Video` returns `Denied` with channel `Video`; `Bye` from a revoked device returns `Revoked` (A29, record half); fails today because `AuthorizeRecord` does not exist.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Host.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

The four lists of Contracts; `AuthorizeRecord` authorises a record's channel through the policy decision point as `Route` does, returning `Revoked` for a refused `Control`. A Control datagram is authorised on `Control` before any record is read (spec section 2) by the endpoint calling the media route first.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Host.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Host/MessageRouter.cs tests/Doment.Host.Tests/PolicyTests.cs
git commit -m "feat(host): route media types and records"
```

### Task 29: Host media sessions over UDP

**Files:**
- Create: `src/Doment.Host/MediaSession.cs`
- Modify: `src/Doment.Host/HostEndpoint.cs` (a version-1 Sealed plaintext of types 42-49 goes to the media path; version 0 still goes to today's path), `src/Doment.Host/HostConnection.cs` (one `ControlStream` and one `SendHistory` per connection; every sealed send records its packet number, size and time)
- Modify: `tests/Doment.Host.Tests/SecureRawClient.cs`; Create: `tests/Doment.Host.Tests/MediaEndpointTests.cs`

**Interfaces:**
- Consumes: `HostTransport` (18), `ControlStream` (12), `MessageRouter` lists (28), `IMediaLink.Request` (17), `IMediaThreadScheduling` (24), `MediaParser`, `MediaWriter` (3, 4)
- Produces: `MediaSession`, the endpoint's media path, the `rate`, `media priority`, `control-timeout` and `no-bye` output of Contracts

**Items:** 5, 7

**Evaluation:** files 2 - spec 2 - coupling 1 - risk 3 = 8
**Lenses:** lang-csharp, silent-failures

- [ ] **Step 1: Write the failing test**

Over `SimulatedDatagramNetwork` with a `HostSecurity` that pairs the raw client, links from `InProcessWorkerLink` over `SimulatedCapture` and `ReferenceEncoder`:

- `tests/Doment.Host.Tests/MediaEndpointTests.cs::StreamsMedia` (unit): a raw client sends StreamRequest (120 frames, 60 fps, 64 × 64, 8,000 / 8,000 kbit/s) on the control stream, acknowledges and sends Feedback; it receives StreamAccept with the same fields, Media packets that assemble (with `FrameAssembler`) into 120 frames passing `ReferenceSink`, a Timing per frame, and StreamEnd (120 sent, 0, 0, 0, `done`); a Probe (sequence 7, t1 1,000) it sends draws one ProbeReply with sequence 7, t1 1,000 and t2 ≤ t3 on the host's clock; after its Bye the session closes with the existing close line; fails today because the endpoint has no media path.
- `tests/Doment.Host.Tests/MediaEndpointTests.cs::ByeThroughLoss` (unit, a `Drop` rule dropping 20% of the client's datagrams with a fixed seed): after StreamEnd the raw client sends Bye on its `ControlStream`, resending as the stream says; the host acknowledges it and closes the connection with the existing close line, not `no-bye` (A16, host half); fails today for the same reason.
- `tests/Doment.Host.Tests/MediaEndpointTests.cs::BusyAndDenied` (unit): a StreamRequest with bitrate 499 gets StreamBusy 2; one for 216,000 frames gets StreamAccept (A26, host); a StreamRequest from a device without `Video` gets inner `Denied` 2, is still acknowledged, and no link is created (spec section 7); fails today for the same reason.
- `tests/Doment.Host.Tests/MediaEndpointTests.cs::EndsWithoutBye` (unit, `ManualClock`): after StreamEnd is acknowledged and no Bye arrives for 2 s, the connection closes with `end no-bye`; with the client acknowledging nothing on the control stream while still sending Feedback, it closes 10 s after the first unacknowledged datagram with end reason `control-timeout` (A17, host half); fails today for the same reason.
- `tests/Doment.Host.Tests/MediaEndpointTests.cs::PrintsPriorityAndRate` (unit): with `SimulatedThreadScheduling(NotPermitted)` the log holds `media priority not-permitted` once across two sessions (A34, listen half); a Feedback stream reporting a receive rate far below the target produces one `rate <kbps> reason overuse` line; fails today for the same reason.
- `tests/Doment.Host.Tests/MediaEndpointTests.cs::MediaThreadsDoNotAllocate` (integration, `UdpDatagramSocket` on loopback, 1,500 frames at 120 fps, 8,000 kbit/s): `SenderSteadyAllocatedBytes` and `ReceiveSteadyAllocatedBytes` are 0 (device-identity A19 on the media path); fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Host.Tests -c Release`
Expected: FAIL.

- [ ] **Step 3: Implement**

1. `HostEndpoint.Sealed`: Probe (45) is answered at once on the receive thread with ProbeReply (46) carrying the probe's sequence and t1, t2 the receive time and t3 the send time in host clock ticks as nanoseconds, as the version-0 Probe is answered today. After opening, a plaintext with version 1 and type 42-49 is parsed by `MediaParser` (rejections counted under their identifiers) and routed: the type's channel through `MediaEntryPoints`, then each Control record through `AuthorizeRecord`; a denied record is acknowledged and answered with Denied (41) naming the channel. Version-0 plaintexts keep today's path until Task 35.
2. StreamRequest: `InBounds` else StreamBusy 2; one session per connection as today; StreamAccept with the granted fields; the link starts with slot bytes for a key frame at the granted maximum bitrate and fps.
3. `MediaSession`: the sender thread calls `IMediaThreadScheduling.Raise` once (the endpoint prints the `media priority` line once per endpoint), takes leases and outcomes, calls `HostTransport`, waits on `IMonotonicClock.WaitUntil(notBefore)`, seals each plaintext with its own sealer and records the send in the connection's `SendHistory`; Feedback and Recover from the receive thread go to the sender through a preallocated queue under one lock (Global Constraints); requests go to `IMediaLink.Request`; rate changes are printed by the endpoint.
4. Liveness per spec section 7: any opened datagram; `client-lost` after 3 s; StreamEnd on the control stream; `no-bye` 2 s after StreamEnd is acknowledged; `control-timeout` when the control stream times out.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Host.Tests -c Release && timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release`
Expected: PASS, Host.Tests three runs in a row; version-0 suites unchanged.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Host tests/Doment.Host.Tests
git commit -m "feat(host): stream sessions in the media format"
```

### Task 30: Host sessions over TCP

**Files:**
- Create: `src/Doment.Host/StreamAdmission.cs` (pending TCP connections: 64 in all, 4 per source address without its port, 5 s handshake limit)
- Modify: `src/Doment.Host/HostEndpoint.cs` (listener, readiness wait, handshakes and records over TCP, the `dscp` line), `src/Doment.Host/MediaSession.cs` (r = 0, send-buffer occupancy to `HostTransport.SetQueuedBytes`, records through `IStreamConnection.Send`)
- Create: `tests/Doment.Host.Tests/StreamEndpointTests.cs`

**Interfaces:**
- Consumes: `IStreamListener`, `IStreamConnection`, `IReadinessWait` (26), `SimulatedStreamNetwork` (27), `MediaSession` (29), `TrafficClassStatus` (25)
- Produces: the `HostEndpoint` constructor parameters `listener` and `readiness` (Contracts), the `dscp` line

**Items:** 4, 5, 6

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 3 = 8
**Lenses:** security

- [ ] **Step 1: Write the failing test**

Over `SimulatedStreamNetwork` and `SimulatedDatagramNetwork` with a raw TCP client built from `IStreamConnection` and the `SecureRawClient` handshake code:

- `tests/Doment.Host.Tests/StreamEndpointTests.cs::StreamsOverTcp` (unit): a handshake over TCP (ClientHello padded to 1,200, no Retry) and a StreamRequest yield a session whose Media packets carry m = 0 and assemble into every frame; fails today because the endpoint has no listener.
- `tests/Doment.Host.Tests/StreamEndpointTests.cs::PendingLimits` (unit, `ManualClock`): a fifth unfinished connection from one address is closed at accept; a 65th from distinct addresses is closed at accept; an accepted connection without a finished handshake is closed 5 s after accept; none of these uses up UDP's pending handshakes (a UDP client completes meanwhile); a length prefix of 0 closes the connection (spec sections 8, 12); fails today for the same reason.
- `tests/Doment.Host.Tests/StreamEndpointTests.cs::SkipsOnFullBuffer` (unit): on a 10,000 kbit/s pipe with a 20,000 kbit/s request, `QueuedBytes` never exceeds `StreamBufferBytes`, `CongestionSkips` is above 0, Control, ProbeReply and Closed still go out (host half of A19); fails today for the same reason.
- `tests/Doment.Host.Tests/StreamEndpointTests.cs::DscpLine` (unit, theory): with both networks `Marked` the log's first line after start is `dscp 34`; with the datagram network `Failed`, `dscp off failed` and the session still streams every frame (A21); fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Host.Tests -c Release`
Expected: FAIL.

- [ ] **Step 3: Implement**

1. `HostEndpoint.Run` with a listener: one `IReadinessWait.Wait` per loop iteration over the UDP socket, the listener and every connection (no per-socket timeout polling); accepted connections pass `StreamAdmission`; every sealed datagram over TCP takes the same handshake, opening and routing path as UDP, minus Retry.
2. Connections share the 64-connection limit; one TCP connection carries one session.
3. `MediaSession` over TCP: `HostTransport` with `ErrorCorrection` false; each sealed record goes to `IStreamConnection.Send` (Control, ProbeReply and Closed with `reserved: true`); the session calls `HostTransport.SetQueuedBytes(connection.QueuedBytes, now)` after each send and each sender wake, which applies Task 18's TCP skip rule.
4. At start, `SetTrafficClass(34)` on the UDP socket and the listener and on each accepted connection; print `dscp 34` only when both start statuses are `Marked`, else `dscp off <first non-Marked status>`.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Host.Tests -c Release`
Expected: PASS, three runs in a row.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Host tests/Doment.Host.Tests/StreamEndpointTests.cs
git commit -m "feat(host): accept sessions over TCP"
```

### Task 31: Simulated decoder accepts reference frames

**Files:**
- Modify: `src/Doment.Simulation/SimulatedDecoder.cs`
- Modify: `tests/Doment.Simulation.Tests/SimulatedDecoderTests.cs`

**Interfaces:**
- Consumes: `ReferenceFrames.Verify` (15)
- Produces: `SimulatedDecoder` decoding reference frames (Contracts, `Doment.Simulation`, Task 31)

**Items:** 7

**Evaluation:** files 1 - spec 2 - coupling 1 - risk 1 = 5

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Simulation.Tests/SimulatedDecoderTests.cs::DecodesReferenceFrames` (unit, `SimulatedDecoderCases`, started at 64 × 64, 60 fps): a 20,833-byte bitstream written by `ReferenceFrames.Write(5, 4, FrameKind.Delta, ...)` decodes as frame 5 with `Ok`, a 64 × 64 `DecodedFrame` numbered 5 and the processing wait; the same bytes decoded as frame 6, or with one content byte changed, return `InvalidData`; a 64 × 64 × 4 bitstream still decodes `Ok` (the version-0 path until Task 34); fails today because the decoder accepts only width × height × 4 bytes.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Simulation.Tests -c Release`
Expected: FAIL on `DecodesReferenceFrames`.

- [ ] **Step 3: Implement**

`SimulatedDecoder.Decode`: after the fault checks, a bitstream is valid when its length is width × height × 4 or when `ReferenceFrames.Verify(frameNumber, bitstream)` returns true; anything else is `InvalidData`. Faults, processing time, the decoded frame and the release path are unchanged.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Simulation.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Simulation/SimulatedDecoder.cs tests/Doment.Simulation.Tests/SimulatedDecoderTests.cs
git commit -m "feat(simulation): decode reference frames"
```

### Task 32: Client media sessions over UDP

**Files:**
- Create: `src/Doment.Client/MediaClient.cs`, `src/Doment.Client/MediaPath.cs` (moved out of `ClientSession`)
- Modify: `src/Doment.Client/ClientSession.cs` (`WireFormat0`, default true: `Run` delegates to `MediaClient` when false), `src/Doment.Client/ClientResult.cs` (the new fields of Contracts, set to 0 and `udp` on the version-0 path)
- Modify: `tests/Doment.Client.Tests/SecureRawHost.cs`; Create: `tests/Doment.Client.Tests/MediaClientTests.cs`

**Interfaces:**
- Consumes: `ClientTransport` (19), `ControlStream` (12), `ReferenceSink` (15), `HostEndpoint` media path (29), `SimulatedDecoder` decoding reference frames (31)
- Produces: `ClientSession.WireFormat0`, `MediaClient`, `ClientResult`'s new fields (Contracts)

**Items:** 5, 8

**Evaluation:** files 2 - spec 2 - coupling 1 - risk 3 = 8
**Lenses:** lang-csharp, silent-failures

- [ ] **Step 1: Write the failing test**

Host and client in-process over `SimulatedDatagramNetwork` (the `SessionPairTests` arrangement) with `WireFormat0 = false`, a `ReferenceSink`, links over `ReferenceEncoder`:

- `tests/Doment.Client.Tests/MediaClientTests.cs::PlaysAStream` (integration): 600 frames at 120 fps, 8,000 / 8,000 kbit/s: exit 0, complete 600, every frame verified, `Transport` `udp`, `KeyFrames` 0, the session ends with the host's `done` and the client's Bye acknowledged; fails today because `WireFormat0` does not exist.
- `tests/Doment.Client.Tests/MediaClientTests.cs::a17_with_every_datagram_dropped_both_sides_end_within_10_s_and_the_host_ends_a_control_starved_session_with_control_timeout` (integration, theory over three drop rules): all datagrams dropped both ways after the stream starts: host and client both end within 10 s; only the client's datagrams dropped: the host ends with `control-timeout` or `client-lost`; only the client's Control datagrams dropped (Feedback passes): the host ends with `control-timeout` 10 s after its first unacknowledged datagram (A17); fails today for the same reason.
- `tests/Doment.Client.Tests/MediaClientTests.cs::KeepaliveAndProbe` (integration, raw host): with nothing else to send for 500 ms the client sends Keepalive (49); probes and ProbeReplies feed the clock offset estimator as on the version-0 path; fails today for the same reason.
- `tests/Doment.Client.Tests/MediaClientTests.cs::ClientThreadsDoNotAllocate` (integration, `UdpDatagramSocket` on loopback, 1,500 frames at 120 fps): the client's steady allocation figures are 0 (device-identity A19 on the media path); fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `MediaClient`: the handshake as today; StreamRequest on the control stream; on StreamAccept, frame buffers sized for a key frame at the granted maximum; the receive thread opens and parses Media, Timing, ProbeReply and Control and feeds `ClientTransport` and the control stream; the main thread hands `TryTakeFrame` frames to the decoder and presenter path of today (`MediaPath`, today a private class nested in `ClientSession`, moved to `src/Doment.Client/MediaPath.cs` as an `internal sealed class` so both paths share it), calls `Decoded`, sends `TryNextOutgoing` plaintexts, the control stream's datagrams, Keepalive and probes; Bye once on the control stream, exit when acknowledged or after 1 s; the 3 s stall rule stays.
2. Delivery classes of spec section 10 counted on `ClientResult` (`lostInNetwork`, `referenceLost` from the core; the rest as today).
3. The version-0 path is untouched while `WireFormat0` is true.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release`
Expected: PASS, three runs in a row.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Client tests/Doment.Client.Tests
git commit -m "feat(client): play sessions in the media format"
```

### Task 33: Client transport race and TCP sessions

**Files:**
- Modify: `src/Doment.Client/MediaClient.cs` (the race and the TCP path), `src/Doment.Client/ClientSession.cs` (`Transport`, `OpenTcp`)
- Create: `tests/Doment.Client.Tests/TransportRaceTests.cs`

**Interfaces:**
- Consumes: `MediaClient` (32), `IStreamConnection` (26), `SimulatedStreamNetwork` (27), host TCP path (30)
- Produces: `ClientTransportChoice`, `ClientSession.Transport`, `ClientSession.OpenTcp`, the client's `transport` and `dscp` lines (Contracts)

**Items:** 4, 5, 6

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 3 = 8
**Lenses:** lang-csharp

- [ ] **Step 1: Write the failing test**

Host and client in-process over both simulated networks, 1 ms links:

- `tests/Doment.Client.Tests/TransportRaceTests.cs::a18_auto_with_udp_refused_finishes_over_tcp_within_2_s_and_with_udp_working_opens_no_tcp` (integration): with `RefuseUdp(true)` the handshake completes over TCP within 2 s of start and the stream plays every frame, `Transport` `tcp`; with UDP working no TCP connection is opened (the stream network's listener accepted 0) (A18); fails today because `Transport` does not exist.
- `tests/Doment.Client.Tests/TransportRaceTests.cs::BothCompleteUdpWins` (integration, `ManualClock`): with the HostHello delayed 600 ms on UDP so both handshakes complete in the same 10 ms check, UDP wins, the TCP socket is closed, and when TCP completes first a completed UDP handshake is ended with Closed (40) and the host frees that connection at once (spec section 8); fails today for the same reason.
- `tests/Doment.Client.Tests/TransportRaceTests.cs::a19_over_tcp_no_parity_and_the_send_buffer_stays_bounded` (integration): `Transport = Tcp`, a 10,000 kbit/s pipe, 20,000 kbit/s request, 20 s: no Media packet has m > 0, the host's `QueuedBytes` never exceeds `StreamBufferBytes`, `CongestionSkips` is above 0, and from 2 s the buffer holds at most one frame interval at the pipe's rate whenever a lease is taken (A19); fails today for the same reason.
- `tests/Doment.Client.Tests/TransportRaceTests.cs::a32_over_tcp_a_capacity_rise_raises_the_target_and_delay_stays_bounded` (integration): pipe rises from 10,000 to 30,000 kbit/s at 10 s: the encoder target at 11 s is above the one at 10 s and never below it from 11 s to 21 s; from 2 s no presented frame's capture-to-receive time exceeds 100 ms while capacity is below the request (A32); fails today for the same reason.
- `tests/Doment.Client.Tests/TransportRaceTests.cs::PrintsTransportAndDscp` (integration): the client's output holds `transport udp` with its session line and `dscp 34`; over TCP with the stream network's `Marking` `Failed`, `transport tcp` and `dscp off failed`; fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `Auto`: send the UDP ClientHello; at 500 ms without a HostHello, `OpenTcp` and send a second ClientHello (new random, new ephemeral key) over TCP; check every 10 ms; first completed wins, UDP on a tie; close the loser (TCP socket closed; a completed UDP handshake ended with Closed); `Udp` and `Tcp` use one transport only.
2. Over TCP the same media path runs with records from `IStreamConnection`; `SetTrafficClass(34)` on the socket of the transport in use; print `dscp` as Contracts says.
3. Fix at their cause any host or core rule A19 or A32 shows wrong, under Task 21's rule for starting constants.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release && timeout 900 dotnet test --project tests/Doment.Host.Tests -c Release`
Expected: PASS, Client.Tests three runs in a row.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Client src/Doment.Host src/Doment.Core/Transport tests/Doment.Client.Tests/TransportRaceTests.cs
git commit -m "feat(client): race UDP and TCP"
```

### Task 34: Suites and commands move to the media format

**Files:**
- Modify: `src/Doment.Simulation/SimulatedEncoder.cs` (a fault-injecting wrapper over `ReferenceEncoder`, Contracts), `src/Doment.Simulation/SimulatedDecoder.cs` (reference frames only), `tests/Doment.Core.Tests/VideoEncoderContract.cs` (`protected virtual int FrameBytes`), `tests/Doment.Simulation.Tests/SimulatedEncoderTests.cs`, `tests/Doment.Simulation.Tests/SimulatedDecoderTests.cs` (output and bitstreams are reference frames)
- Modify: `src/Doment.Agent/ListenCommand.cs` (links over `ReferenceEncoder`, slot bytes for the granted maximum), `src/Doment.Cli/ConnectCommand.cs` (`ReferenceSink`; no `WireFormat0` assignment), `src/Doment.Client/ClientSession.cs` (`WireFormat0` defaults to false)
- Modify (closed-epic acceptance files rewritten, statement identifiers kept; superseded statements noted for Task 42's register marks): `tests/Doment.Protocol.Tests/walking-skeleton.acceptance.cs`, `tests/Doment.Protocol.Tests/measurement-harness.acceptance.cs`, `tests/Doment.Core.Tests/walking-skeleton.acceptance.cs`, `tests/Doment.Core.Tests/measurement-harness.acceptance.cs`, `tests/Doment.Worker.Tests/walking-skeleton.acceptance.cs`, `tests/Doment.Worker.Tests/measurement-harness.acceptance.cs`, `tests/Doment.Host.Tests/walking-skeleton.acceptance.cs`, `tests/Doment.Host.Tests/measurement-harness.acceptance.cs`, `tests/Doment.Host.Tests/device-identity-sessions.acceptance.cs`, `tests/Doment.Client.Tests/walking-skeleton.acceptance.cs`, `tests/Doment.Client.Tests/measurement-harness.acceptance.cs`, `tests/Doment.Client.Tests/device-identity-sessions.acceptance.cs`, `tests/Doment.Simulation.Tests/walking-skeleton.acceptance.cs`, `tests/Doment.EndToEnd.Tests/AgentProcessTests.cs`, `tests/Doment.EndToEnd.Tests/ClientProcessTests.cs`
- Modify (other suites off version 0): `tests/Doment.Host.Tests/FakeMediaLink.cs`, `tests/Doment.Protocol.Tests/SecureParserTests.cs`, `tests/Doment.Host.Tests/{HostEndpointTests,HostPairingTests,PolicyTests,RevokeTests,SecureEndpointTests,FailingSocket,SecureRawClient}.cs`, `tests/Doment.Client.Tests/{ClientSessionTests,KeyLeakTests,SecureRawHost,SecureSessionTests,SessionPairTests,SlowLink,MediaClientTests,TransportRaceTests}.cs` (the last two only lose their `WireFormat0 = false` lines), `tests/Doment.Core.Tests/{FrameTimelineTests,HarnessReportTests}.cs`, `tests/Doment.Simulation.Tests/PatternTests.cs`, `tests/Doment.Worker.Tests/{MediaRingTests,MediaWorkerTests}.cs`
- Delete: `tests/Doment.Protocol.Tests/ParserTests.cs`, `WriterTests.cs`, `tests/Doment.Core.Tests/FragmenterTests.cs`, `ReassemblerTests.cs` (superseded by A3, A5 and Tasks 3, 4, 7, 8)

**Interfaces:**
- Consumes: every media path above
- Produces: suites and commands with no version-0 use; a list of rewritten and superseded statements in the commit body

**Items:** 7

**Evaluation:** files 2 - spec 2 - coupling 1 - risk 2 = 7

- [ ] **Step 1: No new test, because this task moves existing tests to the media format and deletes the version-0 parser tests that A3 and A5 supersede; every rewritten statement keeps its identifier and assertion, and `rg -n 'Protocol\.Skeleton|Fragmenter|Reassembler|WireFormat0' tests src/Doment.Agent src/Doment.Cli` returning nothing is the check**

- [ ] **Step 2: Record the starting point**

Run: `timeout 3600 bash build/check.sh test`
Expected: PASS; record the test count.

- [ ] **Step 3: Implement**

1. `SimulatedEncoder` and `SimulatedDecoder` per Contracts (`Doment.Simulation`, Task 31). `SimulatedEncoderContract` overrides `FrameBytes` with the size the plain `IVideoEncoder.Encode` writes at the contract's 64 × 64, 60 fps format and the default 20,000 kbit/s target: a delta of 20,000,000 / (8 × 60) = 41,666 bytes, rounded down. `SimulatedEncoderCases` grows its destination to 166,664 bytes (a key frame at that target), asserts `ReferenceFrames.Verify(7, output)` where it asserted `SyntheticPattern.Fill(7, 64, 64, ...)`, and checks `written` against 41,666 where it checked `_destination.Length`; `SimulatedDecoderContract.Bitstream` returns reference frames; every fault case keeps its expected status.
2. Each test that builds version-0 messages builds the media equivalent: Hello → StreamRequest record, Accept → StreamAccept, Busy → StreamBusy, End → StreamEnd, Fragment → Media packets from `Packetiser`, Bye → Bye record, Keepalive, Probe and Timing their media types. Frame payload checks use `ReferenceSink` instead of `VerifyingSink`.
3. A statement that tested version 0's wire itself (fragment layout, 100,000-frame bound, version-0 rejection identifiers) is rewritten to the media statement that replaces it, keeping its identifier, and named in the commit body as superseded by this spec's A-number.
4. `ClientSession.WireFormat0` defaults to false. Every `WireFormat0 =` assignment in `tests` and `src/Doment.Cli` is removed, whether it set true or false, so every suite runs the media path through the default; `ListenCommand` and `ConnectCommand` use the media format.
5. No assertion about delivery counts, timing, reports or exit codes changes except the version-0 wire statements of item 3 and the encoder output of item 1.

- [ ] **Step 4: Run the suites**

Run: `timeout 3600 bash build/check.sh test && rg -n 'Protocol\.Skeleton|Fragmenter|Reassembler|WireFormat0' tests src/Doment.Agent src/Doment.Cli`
Expected: PASS; `rg` prints nothing.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Agent src/Doment.Cli src/Doment.Client src/Doment.Simulation tests
git commit -m "test: move the suites to the media format"
```

### Task 35: Wire format 0 is deleted

**Files:**
- Delete: `src/Doment.Protocol/Skeleton/` (all three files), `src/Doment.Core/Transport/Fragmenter.cs`, `src/Doment.Core/Transport/Reassembler.cs`, `src/Doment.Host/HostSession.cs` (version 0), `src/Doment.Simulation/VerifyingSink.cs`
- Rename: `src/Doment.Host/MediaSession.cs` → `src/Doment.Host/HostSession.cs` (class `HostSession`)
- Modify: `src/Doment.Host/HostEndpoint.cs`, `src/Doment.Host/MessageRouter.cs` (`MediaEntryPoints` → `EntryPoints`, `MediaHostSent` → `HostSent`; the version-0 lists and `SkeletonHandler` go), `src/Doment.Client/ClientSession.cs` (the version-0 path and `WireFormat0` go), `src/Doment.Core/Timing/*.cs`, `src/Doment.Worker/*.cs`, `src/Doment.Client/ClientResult.cs` (`using` and `FrameBytes` users), `src/Doment.Protocol/Media/StreamTypes.cs` (`FrameBytes` goes)
- Modify: `tests/Doment.Host.Tests/PolicyTests.cs` (Task 28's a29 test follows the renamed lists)
- Create: `tests/Doment.Host.Tests/WireFormatTests.cs`, `tests/Doment.Client.Tests/WireFormatTests.cs`

**Interfaces:**
- Consumes: Task 34's suites
- Produces: the final `HostSession`, `MessageRouter.EntryPoints`/`HostSent` over `MediaType`, `ClientSession` without `WireFormat0`

**Items:** 7

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 3 = 8
**Lenses:** silent-failures

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Host.Tests/WireFormatTests.cs::a2_a_version_0_datagram_in_a_sealed_plaintext_is_rejected_as_version` (unit): a paired raw client seals a version-0 Hello; the host counts `rejected version 1` in its stop line and opens no session; reflection over the loaded assemblies finds no type in namespace `Doment.Protocol.Skeleton`, and finds `EndReason`, `BusyReason`, `StreamParameters` and `MediaIdentifiers` in `Doment.Protocol.Media` (A2); fails today because version-0 plaintexts still reach the version-0 path.
- `tests/Doment.Client.Tests/WireFormatTests.cs::a2_a_version_0_accept_is_rejected_as_version` (unit): over `SecureRawHost`, after the handshake the raw host seals a version-0 Accept; the client's `Rejected` holds `version` 1 and no stream starts (A2, client side); a regression check over Tasks 32 and 34, which may already pass, since the client has run only `MediaClient` since Task 34; it guards the deletion.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Host.Tests -c Release && timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release`
Expected: FAIL on the version count and the Skeleton type.

- [ ] **Step 3: Implement**

1. Delete the files above; a Sealed plaintext that is not version 1 is a `MediaParser` rejection `version`, counted on both sides.
2. Rename `MediaSession` to `HostSession`; rename the router lists; remove every version-0 branch and `using Doment.Protocol.Skeleton`.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 3600 bash build/check.sh && rg -n 'Protocol\.Skeleton|SkeletonLimits|SkeletonHandler|Fragmenter|Reassembler|WireFormat0|\bMediaSession\b' src tests`
Expected: PASS; `rg` prints nothing. `StreamParameters.FrameBytes` has no grep: deleting the property makes every remaining user a build error, which `build/check.sh` catches; the `WalkingSkeletonAcceptance` classes and the media `FrameBytes` fields are kept.

- [ ] **Step 5: Commit**

```bash
git add -A src tests
git commit -m "refactor: delete wire format 0"
```

### Task 36: 1,200-byte datagrams

**Files:**
- Modify: `src/Doment.Protocol/Secure/SecureMessages.cs` (`SecureLimits.MaxDatagram = 1200`), the buffers sized by it in `src/Doment.Host/*.cs`, `src/Doment.Client/*.cs`
- Modify: `src/Doment.Core/Security/RecordDirection.cs` (`MaxPlaintext` follows, 1,168)
- Modify: `tests/Doment.Core.Tests/media-transport.acceptance.cs` (A1, in-process half), `tests/Doment.Host.Tests/MediaEndpointTests.cs` (A1, sockets half), `tests/Doment.Protocol.Tests/SecureParserTests.cs`, `tests/Doment.Core.Tests/RecordLayerTests.cs`

**Interfaces:**
- Consumes: Task 35's code
- Produces: `SecureLimits.MaxDatagram = 1200`

**Items:** 1, 7

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 2 = 7

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Host.Tests/MediaEndpointTests.cs::a1_every_datagram_either_side_sends_is_at_most_1200_bytes` (integration, a pass-through `Drop` rule recording sizes both ways): a pairing, a handshake and a 300-frame session at 100,000 kbit/s and 10 fps (key frames of 5 MB, the largest test-stream frame) send no datagram above 1,200 bytes, and the ClientHello is exactly 1,200 (A1); this one may already pass after Task 7, because Media plaintexts are at most 1,168 bytes; the two tests below are the ones that fail today.
- `tests/Doment.Protocol.Tests/SecureParserTests.cs::a1_a_sealed_datagram_above_1200_bytes_is_rejected_as_length` (unit, theory over 1,201 and 1,232 bytes): a well-formed Sealed header followed by bytes to that length returns `SecureRejection.Length`; fails today because `SecureParser` accepts up to `SecureLimits.MaxDatagram` = 1,232 (`src/Doment.Protocol/Secure/SecureParser.cs`, the `datagram.Length > SecureLimits.MaxDatagram` check).
- `tests/Doment.Core.Tests/RecordLayerTests.cs::a1_sealing_more_than_1168_plaintext_bytes_throws` (unit): `RecordSealer.Seal` with a 1,169-byte plaintext throws `ArgumentOutOfRangeException`, and with 1,168 bytes writes a 1,200-byte datagram; fails today because `RecordDirection.MaxPlaintext` is 1,232 − 32 = 1,200.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Protocol.Tests -c Release && timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: FAIL on the two unit tests.

- [ ] **Step 3: Implement**

`SecureLimits.MaxDatagram = 1200`; every receive and seal buffer and every plaintext bound follows (plaintext at most 1,168); a sealed plaintext above 1,168 bytes is a programming error caught by an assertion in the sealer's caller.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 3600 bash build/check.sh test`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src tests
git commit -m "feat(protocol): limit datagrams to 1200 bytes"
```

### Task 37: Test stream moves to Doment.Core.TestStream

**Files:**
- Move: `src/Doment.Simulation/{SimulatedScreen,SimulatedCapture,SimulatedDecoder,SimulatedPresenter,SimulatedVideoFamily,SyntheticPattern}.cs` → `src/Doment.Core/TestStream/{TestScreen,TestCapture,TestDecoder,TestPresenter,TestVideoFamily,SyntheticPattern}.cs` without fault parameters
- Modify: the `Doment.Simulation` classes keep their names and constructors as wrappers that delegate and inject `ScreenFaults` and `CodecFaults`; `SimulatedEncoder` wraps `ReferenceEncoder`

**Interfaces:**
- Consumes: `ReferenceEncoder`, `ReferenceSink` (15)
- Produces: `Doment.Core.TestStream` classes (Contracts)

**Items:** 7

**Evaluation:** files 1 - spec 1 - coupling 2 - risk 1 = 5

- [ ] **Step 1: No new test, because the move keeps every constructor and behaviour the `Doment.Simulation` classes have after Task 34, whose contract suites (`SimulatedCaptureContract`, `SimulatedEncoderContract`, `SimulatedDecoderContract`, `SimulatedPresenterContract` in `tests/Doment.Simulation.Tests`) run unchanged, and the client and host suites use them through those constructors**

- [ ] **Step 2: Run the contract suites before the move**

Run: `timeout 900 dotnet test --project tests/Doment.Simulation.Tests -c Release`
Expected: PASS.

- [ ] **Step 3: Implement**

1. Move the classes with `git mv`, rename, change the namespace, remove fault parameters and members; `CodecFaults` and `ScreenFaults` stay in `Doment.Simulation`.
2. Each `Doment.Simulation` class keeps its constructor and implements its seam by delegating to the test-stream class, applying the faults before delegating.
3. Add contract subclasses for `TestCapture`, `ReferenceEncoder` (overriding `FrameBytes` as `SimulatedEncoderContract` does), `TestDecoder` and `TestPresenter` in `tests/Doment.Simulation.Tests` beside the existing ones, so the release classes run the same contracts.

- [ ] **Step 4: Run the suites**

Run: `timeout 3600 bash build/check.sh test`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add -A src/Doment.Core/TestStream src/Doment.Simulation tests/Doment.Simulation.Tests
git commit -m "refactor: move the test stream into Core"
```

### Task 38: Connect options

**Files:**
- Create: `src/Doment.Client/ConnectOptions.cs` (Contracts: `ConnectOptions`, moved out of `ConnectCommand`'s private `Options` and `TryParse` with their helpers, plus the new options)
- Modify: `src/Doment.Cli/ConnectCommand.cs` (calls `ConnectOptions.TryParse`, passes `Transport` and the bitrates to `ClientSession` and `StreamParameters`, prints the new usage text), `src/Doment.Cli/PairCommand.cs` (calls `ConnectOptions.TryParseHost` where it called `ConnectCommand.TryParseHost`)
- Create: `tests/Doment.Client.Tests/ConnectOptionsTests.cs`
- Modify: the `connect` usage line pinned in `tests/build/walking-skeleton.acceptance.sh` (`CLI_USAGE`), `tests/Doment.EndToEnd.Tests/ClientProcessTests.cs` and `tests/Doment.EndToEnd.Tests/ClientPairProcessTests.cs` (each copy gains `[--transport auto|udp|tcp] [--bitrate <kbps>] [--max-bitrate <kbps>] [--fixed-bitrate <kbps>]` exactly as `ConnectCommand`'s usage text prints it; nothing else in those files changes)

**Interfaces:**
- Consumes: `ClientTransportChoice` (33), `StreamParameters.InBounds` (5)
- Produces: `ConnectOptions` (Contracts), the `connect` usage of spec section 10

**Items:** 8

**Evaluation:** files 2 - spec 2 - coupling 1 - risk 1 = 6

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Client.Tests/ConnectOptionsTests.cs::a26_frames_432000_is_accepted_and_432001_is_a_usage_error` (unit, theory over argument lists, each starting `127.0.0.1:9000`): `--frames 432000` parses with `Frames` 432,000; `--frames 432001`, `--bitrate 499`, `--max-bitrate 100001`, `--bitrate 30000 --max-bitrate 20000`, `--fixed-bitrate 20000 --bitrate 8000`, `--fixed-bitrate 20000 --max-bitrate 50000` and `--transport quic` return false (the command turns false into the usage line and exit 2, as today); `--transport auto`, `udp` and `tcp` parse to `Auto`, `Udp` and `Tcp`; with none of the new options `BitrateKbps` is 20,000, `MaxBitrateKbps` 100,000, `Fixed` false and `Transport` `Auto`; `--fixed-bitrate 20000` gives `BitrateKbps` 20,000 and `Fixed` true (A26, spec section 10); regression rows: `--frames 600` gives `Frames` 600 and no duration; `--duration 30` gives `Duration` 30; `--fps 60 --size 128x72 --timeout 5 --refresh 144 --deadline-ms 20 --decode-ms 2 --report r.json --report-frames --state-dir d` gives exactly those values; a missing `--frames`/`--duration`, a repeated option and `--size 0x72` return false as today; fails today because `ConnectOptions` does not exist.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. Move `Options`, `TryParse`, `TryParseHost`, `TryParseInt`, `TryParseSize` and `TryParseIPv4` from `ConnectCommand` to `ConnectOptions` unchanged, then add the four options with spec section 10's syntax and section 6's bounds through `StreamParameters.InBounds`; `--fixed-bitrate` with `--bitrate` or with `--max-bitrate` is an error (spec section 10: exclusive with both).
2. `ConnectCommand.Run` and `PairCommand` call the moved members; the usage text in `ConnectCommand` and its three pinned copies change together, byte for byte.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release && timeout 1800 dotnet test --project tests/Doment.EndToEnd.Tests -c Release --filter "FullyQualifiedName~ClientProcessTests|FullyQualifiedName~ClientPairProcessTests" && timeout 600 bash tests/build/walking-skeleton.acceptance.sh A16`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Cli src/Doment.Client/ConnectOptions.cs tests/Doment.Client.Tests/ConnectOptionsTests.cs tests/build/walking-skeleton.acceptance.sh tests/Doment.EndToEnd.Tests/ClientProcessTests.cs tests/Doment.EndToEnd.Tests/ClientPairProcessTests.cs
git commit -m "feat(cli): add transport and bitrate options"
```

### Task 39: Run summary fields

**Files:**
- Modify: `src/Doment.Client/ClientResult.cs` (`ToJson` writes the six fields), `src/Doment.Client/ClientSession.cs` (fills the report's fields where it builds `HarnessReportModel`), `src/Doment.Core/Timing/HarnessReport.cs` (`HarnessReportModel` and the report writer gain the six fields)
- Modify: `tests/Doment.Core.Tests/HarnessReportTests.cs`; Create: `tests/Doment.Client.Tests/RunSummaryTests.cs`

**Interfaces:**
- Consumes: `ClientResult` fields (32), `ClientTransport` counters (19), `HostTransport.CongestionSkips` reported in StreamEnd (18)
- Produces: the JSON summary and `doment-harness-report/1` fields (Contracts, `Doment.Client`)

**Items:** 8

**Evaluation:** files 1 - spec 2 - coupling 1 - risk 1 = 5

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Core.Tests/HarnessReportTests.cs::CarriesTransportCounters` (unit): a `HarnessReportModel` with `Transport` `tcp`, `KeyFrames` 2, `RecoveryFrames` 3, `FecRecoveredFrames` 4, `ReferenceLost` 5 and `CongestionSkips` 6 writes `transport`, `keyFrames`, `recoveryFrames`, `fecRecoveredFrames`, `referenceLost` and `congestionSkips` with those values (A27, fields); fails today because the fields do not exist.
- `tests/Doment.Client.Tests/RunSummaryTests.cs::JsonSummaryCarriesTheTransportFields` (unit): `ClientResult.ToJson` for a result with the same six values writes today's thirteen fields, then the six in Contracts' order; fails today because `ToJson` writes thirteen fields.
- `tests/Doment.Client.Tests/RunSummaryTests.cs::DeliveryClassesAreExclusive` (integration, over Task 32's media path): the result of a 600-frame in-process run at 5% loss over `SimulatedDatagramNetwork` satisfies captured = frames sent + ring drops + encode failures + congestion skips, and each frame not shown is in exactly one delivery class of spec section 10; a regression check over Task 32's counting, which may already pass.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release; timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release`
Expected: both FAIL to build.

- [ ] **Step 3: Implement**

The six fields on `HarnessReportModel`, its writer and `ClientResult.ToJson`; `ClientSession` fills them from `ClientResult`.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release && timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Client src/Doment.Core/Timing tests/Doment.Core.Tests/HarnessReportTests.cs tests/Doment.Client.Tests/RunSummaryTests.cs
git commit -m "feat(client): report the transport counters"
```

### Task 40: Release builds

**Files:**
- Modify: `src/Doment.Agent/Program.cs`, `src/Doment.Agent/ListenCommand.cs`, `src/Doment.Agent/PairCommand.cs`, `src/Doment.Agent/DevicesCommand.cs`, `src/Doment.Agent/AgentState.cs`, `src/Doment.Agent/ControlClient.cs`, `src/Doment.Cli/Program.cs`, `src/Doment.Cli/ConnectCommand.cs`, `src/Doment.Cli/PairCommand.cs`, `src/Doment.Cli/HostsCommand.cs`, `src/Doment.Cli/ClientState.cs` (the `#if DOMENT_SIMULATION` guards move to `--yes` only; seams from `Doment.Core.TestStream`; `listen` uses `PreciseClock.Instance` everywhere, `LinuxThreadScheduling`, a `TcpStreamListener` on the UDP port and `SocketReadiness`; `connect` passes `OpenTcp` over `TcpStreamConnection.Connect`)
- Modify: `tests/Doment.EndToEnd.Tests/device-identity-sessions.acceptance.cs` (A31: release `pair` and `devices`/`hosts` now work; release `pair --yes` and `--yes` still print the usage line and exit 2), `tests/build/walking-skeleton.acceptance.sh` and `tests/build/walking-skeleton.qa.acceptance.sh` (A16/A31 rows: a release build answers `listen`, `pair`, `devices`, `connect` and `hosts` with their behaviour, not the usage line; `--yes` keeps it)

**Interfaces:**
- Consumes: Tasks 23-26, 30, 33, 37, 38
- Produces: release `listen`, `connect`, `pair`, `devices`, `hosts`

**Items:** 6, 7, 9

**Evaluation:** files 1 - spec 2 - coupling 1 - risk 3 = 7
**Lenses:** security

- [ ] **Step 1: Write the failing test**

- `tests/Doment.EndToEnd.Tests/device-identity-sessions.acceptance.cs::a31_yes_exists_in_simulation_builds_and_a_release_build_prints_its_usage_line_and_exits_2` (e2e, rewritten, identifier kept): a release build's `doment-agent pair --yes`, `doment pair 127.0.0.1:1 --yes` and a bare `--yes` print the usage line and exit 2, while release `doment-agent devices --state-dir <empty>` exits 0 with no device listed and release `doment hosts --state-dir <empty>` exits 0 with no host listed (A25, release half); fails today because release `devices` and `hosts` print the usage line and exit 2.
- `tests/build/walking-skeleton.acceptance.sh::A16` (e2e, rewritten; its description becomes "a release build runs listen, pair, devices, connect and hosts and answers --yes with its usage line"): a release `doment-agent listen --port <free port> --state-dir <dir>` prints `dscp 34` or `dscp off <status>` and keeps running until SIGINT, then exits 0; fails today because a release build prints its usage line for `listen`.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.EndToEnd.Tests -c Release`
Expected: FAIL on the rewritten row.

- [ ] **Step 3: Implement**

1. Lift the restriction for the five commands (`docs/architecture.md` walking-skeleton commands paragraph); `--yes` stays under `#if DOMENT_SIMULATION`; release builds reference no `Doment.Simulation` type.
2. `listen --encode-ms` and `connect --decode-ms` stay in release builds; `CodecFaults` does not exist there.
3. `listen` prints the `media priority` line at its first session (endpoint) and the `dscp` line at start.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.EndToEnd.Tests -c Release && timeout 3600 bash build/check.sh`
Expected: PASS; the end-to-end module's wall time recorded in the ledger.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Agent src/Doment.Cli tests/Doment.EndToEnd.Tests tests/build/walking-skeleton.acceptance.sh tests/build/walking-skeleton.qa.acceptance.sh
git commit -m "feat: stream the test stream from release builds"
```

### Task 41: Harness, bench and build suites

**Files:**
- Modify: `tools/harness/clean.json`, `tools/harness/offset.json` (`--bitrate 8000 --max-bitrate 8000`), the bench's impaired scenario and one new smoke scenario under `tools/Doment.Bench` scenarios, `build/ci.sh` (`REPO_SUITES` gains `media-transport.acceptance.sh` inside the quick scope), `docs/dforge/gates.md` (the script count), `tests/build/gates-declared.acceptance.sh` (the count)
- Create: `tests/build/media-transport.acceptance.sh`

**Interfaces:**
- Consumes: release builds (40), connect options (38)
- Produces: `tests/build/media-transport.acceptance.sh` with tests named `a20_`, `a25_`, `a27_`, `a28_`

**Items:** 1, 6, 7, 8

**Evaluation:** files 1 - spec 2 - coupling 1 - risk 1 = 5

- [ ] **Step 1: Write the failing test**

`tests/build/media-transport.acceptance.sh`, in the form of `tests/build/device-identity-sessions.acceptance.sh` (a filter argument, a scratch directory, `run_test` per statement), building release binaries once:

- `tests/build/media-transport.acceptance.sh::a25_release_listen_and_connect_stream_over_udp_and_tcp_and_list_the_pairing` (e2e): release `doment-agent pair --state-dir` and `doment pair --state-dir` pair over loopback by answering the prompts on stdin; `listen` and `connect --frames 600` exit 0 with 600 frames verified, again with `--transport tcp`; release `doment-agent devices` and `doment hosts` list the pairing; release `pair --yes` prints the usage line and exits 2 (A25); fails today because the script does not exist.
- `tests/build/media-transport.acceptance.sh::a20_listen_and_connect_print_dscp_34_on_linux` (e2e): in the same runs, `listen` printed exactly one `dscp 34` line and `connect` one (A20, lines); fails today for the same reason.
- `tests/build/media-transport.acceptance.sh::a27_the_clean_harness_scenario_still_shows_600_of_600_on_time_and_reports_the_new_fields` (e2e): `tools/harness.sh run clean` reports requested 600, shown 600, onTime 600 and carries `transport`, `keyFrames`, `recoveryFrames`, `fecRecoveredFrames`, `referenceLost` and `congestionSkips` (A27); fails today for the same reason.
- `tests/build/media-transport.acceptance.sh::a28_the_bench_impaired_scenario_presents_at_least_95_percent` (e2e): the impaired scenario (5% loss, 20 ± 10 ms, `connect --frames 300 --fps 60 --bitrate 8000 --max-bitrate 8000`) presents at least 285 frames (A28); fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 60 bash tests/build/media-transport.acceptance.sh`
Expected: FAIL (`No such file`).

- [ ] **Step 3: Implement**

1. The script; `build/ci.sh` lists it under the quick scope (`build/ci.sh:196-199`); `docs/dforge/gates.md:60` and `tests/build/gates-declared.acceptance.sh` count nine scripts.
2. Harness scenarios pass the two bitrate options (spec section 10); the bench gains one smoke scenario over real sockets with the client's default `--transport auto` and keeps its static profiles.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 3600 bash tests/build/media-transport.acceptance.sh && timeout 3600 bash tests/build/gates-declared.acceptance.sh`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add tests/build build/ci.sh docs/dforge/gates.md tools
git commit -m "test(build): check release media transport"
```

### Task 42: Architecture record and register

**Files:**
- Modify: `docs/architecture.md` (every change spec section 13 lists)
- Modify: `docs/dforge/registers/2026-12-06-media-transport.md`, and the closed epics' registers whose rows tested version 0's wire (each marked superseded by the A-number Task 34 named)

**Interfaces:**
- Consumes: everything above
- Produces: the architecture record

**Items:** 9

**Evaluation:** files 1 - spec 1 - coupling 0 - risk 0 = 2

- [ ] **Step 1: No new test, because the record is prose that no script parses beyond the module-map and seam-table rules `tests/build/repository-build.acceptance.sh` and `tests/build/architecture-decisions.acceptance.sh` already check**

- [ ] **Step 2: Read what changed**

Run: `git diff --stat $(git merge-base master HEAD)..HEAD -- src tests tools build`
Expected: the files of Tasks 1-41.

- [ ] **Step 3: Implement**

1. `docs/architecture.md`: the wire format section (version 0 retired, inner types 42-49, 1,200-byte datagram), the module map (`Doment.Protocol.Media`, `Doment.Core.Transport.ErrorCorrection`, `.Congestion`, `.Pacing`, `Doment.Core.TestStream`, the `Doment.Simulation` and `Doment.Platform.Linux` rows), the seam table rows for high-resolution timers, thread scheduling and packet marking, each naming its simulated implementation and contract suite, the Process model's socket rule, the walking-skeleton commands paragraph (release builds), every sentence of the Walking skeleton, Measurement harness and Device identity sections that became false, and Rules handed to later epics (spec section 13's five).
2. Register: each closed-epic row a Task 34 rewrite superseded gets a note naming this spec's statement.
3. Demo A30: read each section 13 item against the file and list it in the ledger with its line.

- [ ] **Step 4: Run the checks**

Run: `timeout 3600 bash tests/build/repository-build.acceptance.sh && timeout 3600 bash tests/build/architecture-decisions.acceptance.sh`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add docs/architecture.md docs/dforge/registers
git commit -m "docs(architecture): record the media transport"
```
