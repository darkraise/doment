# Review record: 2026-12-06-media-transport

Plan: docs/dforge/plans/2026-12-06-media-transport.md
Retained: 2026-12-09

Review depth: full (spec,task-risk:4)
Acceptance QA: complete — 30 pass, 2 fail, 2 flaky, 0 cannot-test, 1 demo
final review lens security — 0 Critical, 0 Important, 1 Minor; fixed 0, rejected 0
final review lens silent-failures — 0 Critical, 1 Important, 8 Minor; fixed 1, rejected 0
final review lens test-quality — 0 Critical, 3 Important, 5 Minor; fixed 2, rejected 1
final review lens code-quality — 0 Critical, 1 Important, 9 Minor; fixed 3, rejected 2; parts lang-csharp=2,docs-comments=4,lang-bash=2,type-design=2
Test ratio: 14413 test / 10395 code lines (97a985f..00be5ee)
Final review: clean (commits 97a985f..00be5ee, 30 parked)
Final review: clean (commits 97a985f..d8e492f, 30 parked)
Final review: clean (commits 97a985f..f74bdce, 30 parked)

## Amendments

## A1 — Task 29
Reason: Task 18's `HostTransport` and Task 29's `HostConnection` each hold a `SendHistory`, but spec section 5 requires one history of every sealed packet, and the connection's `ControlStream` has no owning thread.
Cost if wrong: Receive-thread sends cost one queue entry each instead of a lock; behaviour is unchanged.
### Old
````text
- Modify: `src/Doment.Host/HostEndpoint.cs` (a version-1 Sealed plaintext of types 42-49 goes to the media path; version 0 still goes to today's path), `src/Doment.Host/HostConnection.cs` (one `ControlStream` and one `SendHistory` per connection; every sealed send records its packet number, size and time)
````
### New
````text
- Modify: `src/Doment.Host/HostEndpoint.cs` (a version-1 Sealed plaintext of types 42-49 goes to the media path; version 0 still goes to today's path), `src/Doment.Host/HostConnection.cs` (one `ControlStream` per connection, called only on the receive thread — `OnControl`, `Enqueue`, `TryTakeRecord`, `TryWrite`, `TimedOut` — the sender thread handing StreamEnd to it through a preallocated queue under one lock. The connection's one send history (spec section 5) is the `SendHistory` inside the session's `HostTransport`; the connection keeps no second one. Once its session exists, every sealed send on the connection, from either thread, reaches `HostTransport.Sent`: the sender thread calls it directly, and each receive-thread send (ProbeReply, Control, Denied, Closed) goes as a (packet number, sealed bytes, send time) entry through the same preallocated queue that carries Feedback and Recover to the sender, in order, so a Feedback is applied only after every send it can name was recorded)
````

## A2 — Task 8
Reason: Spec section 3 starts the loss timer at the first Media packet or Timing of any later frame. Timing from the frame's own first packet declares every key frame lost mid-flight and fails A5.
Cost if wrong: None. The other reading cannot pass A5 at 120 fps.
### Old
````text
- `tests/Doment.Core.Tests/FrameAssemblerTests.cs::LossTimer` (unit): a frame missing more than m shards of a block is reported by `TryTakeLost` exactly when `Advance` passes first packet + max(5 ms, 2 × reordering depth), not before; a later frame's Timing starts the timer of a frame that got no packet at all only when that frame has a packet; with a packet reordered 4 ms behind a higher packet number the timer is 8 ms; after one second without reordering the depth falls back and the timer is 5 ms; fails today for the same reason.
````
### New
````text
- `tests/Doment.Core.Tests/FrameAssemblerTests.cs::LossTimer` (unit): a frame's loss timer starts when the first Media packet or the Timing of any later frame arrives (spec section 3), not at the frame's own first packet: a frame whose packets keep arriving over 20 ms with nothing of a later frame yet is never reported lost; a frame missing more than m shards of a block is reported by `TryTakeLost` exactly when `Advance` passes the arrival of a later frame's first packet + max(5 ms, 2 × reordering depth), not before; with no later Media, a later frame's Timing (outcome 1) starts the timer at its arrival; a frame number that got no packet at all is never reported lost; with a packet reordered 4 ms behind a higher packet number the timer is 8 ms; after one second without reordering the depth falls back and the timer is 5 ms; fails today for the same reason.
````

## A3 — Task 16
Reason: `MediaRing` already takes `slotBytes`, so `SlotSize` passes today. A required `EncoderRequests` parameter breaks `InProcessWorkerLink` and test files that Task 16 neither lists nor builds.
Cost if wrong: None. A null default keeps today's behaviour.
### Old
````text
- `tests/Doment.Worker.Tests/MediaRingTests.cs::SlotSize` (unit): a ring built with slot bytes 1,666,667 holds a key frame of that size and refuses a larger write; fails today because the ring's slot size comes from width × height × 4.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Worker.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `MediaWorker` takes an `EncoderRequests` and, before each captured frame, consumes a pending skip (an outcome, not encoded) or reads the directive and encodes through `IRequestEncoder` when the encoder is one, then calls `Used(kind)`.
````
### New
````text

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Worker.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `MediaWorker` takes an optional trailing `EncoderRequests? requests = null` (null keeps today's behaviour: no skips, plain `Encode`), so every existing `new MediaWorker(...)` in `src/Doment.Worker/InProcessWorkerLink.cs`, `tests/Doment.Worker.Tests` and `tests/Doment.Client.Tests/walking-skeleton.acceptance.cs` compiles unchanged; with requests, before each captured frame it consumes a pending skip (an outcome, not encoded) or reads the directive and encodes through `IRequestEncoder` when the encoder is one, then calls `Used(kind)`. The ring's slot size already comes from its `slotBytes` argument; Task 17's link test checks the link's sizing.
````

## A4 — Task 17
Reason: The new `Start` overload and `Request` break `IMediaLink` implementers in Host.Tests and Client.Tests that Task 17 does not list, so its own Host.Tests step fails to build.
Cost if wrong: A few forwarding lines in test files.
### Old
````text
- Modify: `src/Doment.Worker/IMediaLink.cs`, `src/Doment.Worker/InProcessWorkerLink.cs`, `src/Doment.Host/HostSession.cs` (passes `parameters.FrameBytes` as slot bytes and ignores `RingTake.Outcome`)
- Modify: `tests/Doment.Host.Tests/FakeMediaLink.cs`, `tests/Doment.Worker.Tests/MediaWorkerTests.cs`
````
### New
````text
- Modify: `src/Doment.Worker/IMediaLink.cs`, `src/Doment.Worker/InProcessWorkerLink.cs`, `src/Doment.Host/HostSession.cs` (passes `parameters.FrameBytes` as slot bytes and ignores `RingTake.Outcome`)
- Modify: `tests/Doment.Host.Tests/FakeMediaLink.cs`, `tests/Doment.Worker.Tests/MediaWorkerTests.cs`
- Modify (every other `IMediaLink` implementer, each forwarding `Request` and the three-argument `Start` to its inner link, or recording them; no other edit): `RecordingLink` in `tests/Doment.Host.Tests/measurement-harness.acceptance.cs`, `tests/Doment.Client.Tests/SlowLink.cs`, and the two link classes in `tests/Doment.Client.Tests/walking-skeleton.acceptance.cs`; `rg -n ': IMediaLink' src tests` lists them all. Interface members get no default implementation, so a wrapper cannot silently drop `slotBytes`. Step 4 also runs `timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release`, and Step 5's `git add` also adds `tests/Doment.Host.Tests/measurement-harness.acceptance.cs tests/Doment.Client.Tests`. `LinkPassesRequests` uses a 64 × 64 capture format, so its 83,332-byte key frame fits only because the slots follow `slotBytes` (64 × 64 × 4 is 16,384 bytes).
````

## A5 — Task 22
Reason: `ScenarioSettings.MaxBitrateKbps` defaults to 20,000, so a13's target could never rise and the U1 measurement could not be taken.
Cost if wrong: None. 100,000 is `connect`'s default max.
### Old
````text
- `tests/Doment.Core.Tests/media-transport.acceptance.cs::a13_after_a_step_up_the_target_rises_within_1_s_and_does_not_fall_back_for_10_s` (integration): capacity steps from 20,000 to 50,000 kbit/s at 10 s: the send target at 11 s is above the one at 10 s and is never below that value from 11 s to 21 s; the test writes the time from the step until the target passes 40,000 kbit/s (A13); fails today for the same reason.
````
### New
````text
- `tests/Doment.Core.Tests/media-transport.acceptance.cs::a13_after_a_step_up_the_target_rises_within_1_s_and_does_not_fall_back_for_10_s` (integration, start 20,000, max 100,000; at the scenario's default max of 20,000 the target could not rise): capacity steps from 20,000 to 50,000 kbit/s at 10 s: the send target at 11 s is above the one at 10 s and is never below that value from 11 s to 21 s; the test writes the time from the step until the target passes 40,000 kbit/s (A13); fails today for the same reason.
````

## A6 — Task 33
Reason: With a 600 ms UDP HostHello delay, the TCP handshake, started at 500 ms, completes about 100 ms earlier, so TCP wins and the test's "UDP wins" assertion contradicts its own setup.
Cost if wrong: The implementer tunes one link delay.
### Old
````text
- `tests/Doment.Client.Tests/TransportRaceTests.cs::BothCompleteUdpWins` (integration, `ManualClock`): with the HostHello delayed 600 ms on UDP so both handshakes complete in the same 10 ms check, UDP wins, the TCP socket is closed, and when TCP completes first a completed UDP handshake is ended with Closed (40) and the host frees that connection at once (spec section 8); fails today for the same reason.
````
### New
````text
- `tests/Doment.Client.Tests/TransportRaceTests.cs::BothCompleteUdpWins` (integration, `ManualClock`): the host-to-client UDP link (`Link` with a `LinkModel` delay) is delayed so the UDP HostHello arrives after the TCP handshake, started at 500 ms on 1 ms links, has completed and before the client's next 10 ms check; both completed since the last check, so UDP wins and the TCP socket is closed. With that delay lengthened by 20 ms, TCP completes a check earlier and wins, and the UDP handshake, completed when its HostHello arrives, is ended with Closed (40) and the host frees that connection at once (spec section 8); fails today for the same reason.
````

## A7 — Task 37
Reason: `SyntheticPattern` changes namespace and has users in Client.Tests, Host.Tests and Worker.Tests. Any user left after Task 34 is fixed under Step 4 but would be left out of the commit.
Cost if wrong: None.
### Old
````text
git add -A src/Doment.Core/TestStream src/Doment.Simulation tests/Doment.Simulation.Tests
````
### New
````text
git add -A src/Doment.Core/TestStream src/Doment.Simulation tests
````

## A8 — Header
Reason: A fixed total computed at r = 0.50 is about 32,100 kbit/s at 20,000 kbit/s and 120 fps, which contradicts spec A14's premise that a 30,000 kbit/s link is above the fixed total rate; the current-r total is 23,245 kbit/s.
Cost if wrong: Fixed mode loses its headroom above the delta-frame sealed rate, and pays one setter call per change of r.
### Old
````text
- `CongestionController` in `Doment.Core.Transport.Congestion` (Task 11): `sealed class CongestionController(CongestionSettings settings, long frequency)` with `readonly record struct CongestionSettings(int StartKbps, int MaxKbps, bool Fixed, int FixedTotalKbps)` (`FixedTotalKbps` is computed once by `HostTransport` at session start: F = fixed kbit/s × 1,000 / (8 × fps) bytes, rounded down, and the fixed total is ⌈`Packetiser.Plan(F, 0.50, errorCorrection).SealedBytes` × fps × 8 / 1,000⌉ kbit/s, the sealed rate of fixed-size delta frames at the largest parity share, or with no parity over TCP); `void OnFates(ReadOnlySpan<PacketFate> fates, double lossFraction, long now)`, `void OnTick(bool sentSinceLastFeedback, long now)`, `long SendTargetBytesPerSecond`, `int SendTargetKbps`, `bool TryTakeRateChange(out RateChange change)`; `readonly record struct RateChange(int Kbps, RateReason Reason)`, `enum RateReason { Overuse, Underuse, Loss, Increase }` (printed lowercase).
````
### New
````text
- `CongestionController` in `Doment.Core.Transport.Congestion` (Task 11): `sealed class CongestionController(CongestionSettings settings, long frequency)` with `readonly record struct CongestionSettings(int StartKbps, int MaxKbps, bool Fixed, int FixedTotalKbps)` (`FixedTotalKbps` is the fixed total rate at session start, computed by `HostTransport`: F = fixed kbit/s × 1,000 / (8 × fps) bytes, rounded down, and the fixed total is ⌈`Packetiser.Plan(F, r, errorCorrection).SealedBytes` × fps × 8 / 1,000⌉ kbit/s with r the current parity share — 0.10 at session start, `Packetiser.ParityShare` of the send history's loss fraction after, no parity over TCP — the sealed rate of fixed-size delta frames with their current parity and envelopes (spec section 6); `HostTransport` recomputes it whenever r changes, reports the current value as `HostTransport.FixedTotalKbps`, and passes a changed value to `void SetFixedTotalKbps(int kbps)`, which in fixed mode moves the cap and lowers a send target above it at once); `void OnFates(ReadOnlySpan<PacketFate> fates, double lossFraction, long now)`, `void OnTick(bool sentSinceLastFeedback, long now)`, `long SendTargetBytesPerSecond`, `int SendTargetKbps`, `bool TryTakeRateChange(out RateChange change)`; `readonly record struct RateChange(int Kbps, RateReason Reason)`, `enum RateReason { Overuse, Underuse, Loss, Increase }` (printed lowercase).
````

## A9 — Header
Reason: The Global Constraint both allows serialised calls from two threads and forbids any second calling thread, while Task 32 calls `ClientTransport` and the client's `ControlStream` from its receive and main threads.
Cost if wrong: One uncontended, non-allocating lock per core call on the client.
### Old
````text
- The transport cores (`Packetiser`, `ReedSolomon`, `Pacer`, `SkipTest`, `SendHistory`, `FeedbackBuilder`, `CongestionController`, `ControlStream`, `FrameAssembler`, `RecoveryTracker`, `RecoveryResponder`, `HostTransport`, `ClientTransport`) are single-threaded, read no clock (every time is a `long now` in the caller's clock ticks with the clock's `Frequency` given at construction), start no thread and allocate nothing per frame after construction (A23). A shell that calls one core from two threads serialises the calls; only one thread ever calls a core's methods.
````
### New
````text
- The transport cores (`Packetiser`, `ReedSolomon`, `Pacer`, `SkipTest`, `SendHistory`, `FeedbackBuilder`, `CongestionController`, `ControlStream`, `FrameAssembler`, `RecoveryTracker`, `RecoveryResponder`, `HostTransport`, `ClientTransport`) are single-threaded, read no clock (every time is a `long now` in the caller's clock ticks with the clock's `Frequency` given at construction), start no thread and allocate nothing per frame after construction (A23). A core holds no lock of its own: a shell either calls a core from one thread only or, when two threads call it (as the client's receive and main threads call `ClientTransport` and the client's `ControlStream`), holds a lock around every call to that core so no two calls overlap (one lock may guard several cores), taken without allocating.
````

## A10 — Header
Reason: `HostEndpoint` over both simulated networks needs one readiness wait covering the UDP socket, the listener and every connection (spec section 8), but the simulated wait covers only the datagram socket.
Cost if wrong: A different wiring of the same shared signal, local to `Doment.Simulation`.
### Old
````text
- Task 27: `SimulatedDatagramNetwork(IMonotonicClock clock, ulong seed = 1)` (a parameterless constructor keeps `SystemClock.Instance` for existing tests); `void Link(IPEndPoint from, IPEndPoint to, LinkModel model)`; `IReadinessWait Readiness(IDatagramSocket socket)`; `sealed class SimulatedStreamNetwork(IMonotonicClock clock)` with `IStreamListener Listen(IPEndPoint address)`, `IStreamConnection? Connect(IPEndPoint from, IPEndPoint to)`, `void Pipe(IPEndPoint from, IPEndPoint to, int rateKbps, int kernelBufferBytes)`, `void Schedule(IPEndPoint from, IPEndPoint to, long at, int rateKbps)`, `TrafficClassStatus Marking { get; set; }`, and `SimulatedDatagramNetwork.RefuseUdp(bool refuse)` for the blocked-UDP case.
````
### New
````text
- Task 27: `SimulatedDatagramNetwork(IMonotonicClock clock, ulong seed = 1)` (a parameterless constructor keeps `SystemClock.Instance` for existing tests); `void Link(IPEndPoint from, IPEndPoint to, LinkModel model)`; `IReadinessWait Readiness(IDatagramSocket socket)` (wakes for a datagram for that socket and, when a `SimulatedStreamNetwork` was built with this network as `signals`, for a pending accept on the listener at the socket's address, a record arriving on a connection accepted from it, or the peer closing such a connection: `HostEndpoint`'s one readiness wait in simulation, spec section 8); `sealed class SimulatedStreamNetwork(IMonotonicClock clock, SimulatedDatagramNetwork? signals = null)` with `IStreamListener Listen(IPEndPoint address)`, `IStreamConnection? Connect(IPEndPoint from, IPEndPoint to)`, `void Pipe(IPEndPoint from, IPEndPoint to, int rateKbps, int kernelBufferBytes)`, `void Schedule(IPEndPoint from, IPEndPoint to, long at, int rateKbps)`, `TrafficClassStatus Marking { get; set; }`, and `SimulatedDatagramNetwork.RefuseUdp(bool refuse)` for the blocked-UDP case.
````

## A11 — Task 11
Reason: `OveruseCuts` and `FixedMode` assert rate-change behaviour that Step 3's 10% rule contradicts. `GrowsWhenIdle` needs the loss cap unset at start. The fixed cap follows A1.
Cost if wrong: `listen` prints `rate` lines in fixed mode, which is diagnostic only.
### Old
````text
- `tests/Doment.Core.Tests/CongestionControllerTests.cs::OveruseCuts` (unit): with arrival spacing growing 1 ms per 5 ms group for 100 ms while the receive rate is 18,000 kbit/s, the target falls to 0.85 × 18,000 ± 2% and `TryTakeRateChange` returns `Overuse`; with delay falling, the target holds (`Underuse`); fails today for the same reason.
- `tests/Doment.Core.Tests/CongestionControllerTests.cs::LossCap` (unit, theory): loss fraction 0.2 caps the target at target × 0.9; 0.05 holds the cap; 0.01 lets the cap grow 5% per second; the send target is the lower of the delay and loss targets; fails today for the same reason.
- `tests/Doment.Core.Tests/CongestionControllerTests.cs::SilenceAndBounds` (unit): with packets sent and no Feedback, the target halves at each 500 ms down to 500 kbit/s; with nothing sent and no Feedback, it holds; fails today for the same reason.
- `tests/Doment.Core.Tests/CongestionControllerTests.cs::FixedMode` (unit): with `Fixed` and `FixedTotalKbps` 24,000 the send target starts at 24,000, never exceeds it, falls under overuse like adaptive mode, and `TryTakeRateChange` never reports an encoder target change (spec section 6: in fixed mode the encoder target is not set); fails today for the same reason.
````
### New
````text
- `tests/Doment.Core.Tests/CongestionControllerTests.cs::OveruseCuts` (unit): with arrival spacing growing 1 ms per 5 ms group for 100 ms while the receive rate is 18,000 kbit/s, the target falls to 0.85 × 18,000 ± 2% and `TryTakeRateChange` returns `Overuse`; with delay then falling (underuse), the target holds at that value and `TryTakeRateChange` returns false, since a held target moves by no more than 10%; fails today for the same reason.
- `tests/Doment.Core.Tests/CongestionControllerTests.cs::LossCap` (unit, theory): no loss cap applies until a loss fraction above 0.10 sets one (so `GrowsWhenIdle`'s 8% per second is the delay target's); loss fraction 0.2 caps the target at target × 0.9; 0.05 holds the cap; 0.01 lets the cap grow 5% per second; the send target is the lower of the delay and loss targets; fails today for the same reason.
- `tests/Doment.Core.Tests/CongestionControllerTests.cs::SilenceAndBounds` (unit): with packets sent and no Feedback, the target halves at each 500 ms down to 500 kbit/s; with nothing sent and no Feedback, it holds; fails today for the same reason.
- `tests/Doment.Core.Tests/CongestionControllerTests.cs::FixedMode` (unit): with `Fixed` and `FixedTotalKbps` 24,000 the send target starts at 24,000, never exceeds it, falls under overuse like adaptive mode, and a fall of more than 10% is queued for `TryTakeRateChange` with the send target's new value, as in adaptive mode (the controller has no encoder-target output; Task 18's `FixedTarget` checks that the encoder target stays fixed); after `SetFixedTotalKbps(30000)` the target may grow past 24,000 up to 30,000, and after `SetFixedTotalKbps(20000)` a target above 20,000 is 20,000 at once; fails today for the same reason.
````

## A12 — Task 18
Reason: `FixedTarget` pins the r = 0.50 fixed total, which A1 replaces with the current parity share.
Cost if wrong: Same as A1.
### Old
````text
- `tests/Doment.Core.Tests/HostTransportTests.cs::FixedTarget` (unit): with `Granted.Fixed` and bitrate 20,000, `TryTakeRequest` never returns a `TargetKbps` other than the one for 20,000 kbit/s at its first request, while the send target still falls under overuse; `HostTransport.FixedTotalKbps` for 20,000 kbit/s at 120 fps over UDP equals ⌈`Packetiser.Plan(20833, 0.50, true).SealedBytes` × 120 × 8 / 1,000⌉; fails today for the same reason.
````
### New
````text
- `tests/Doment.Core.Tests/HostTransportTests.cs::FixedTarget` (unit): with `Granted.Fixed` and bitrate 20,000, `TryTakeRequest` never returns a `TargetKbps` other than the one for 20,000 kbit/s at its first request, while the send target still falls under overuse; `HostTransport.FixedTotalKbps` for 20,000 kbit/s at 120 fps over UDP equals ⌈`Packetiser.Plan(20833, 0.10, true).SealedBytes` × 120 × 8 / 1,000⌉ (23,245, below A14's 30,000 kbit/s) before any Feedback, and ⌈`Packetiser.Plan(20833, 0.20, true).SealedBytes` × 120 × 8 / 1,000⌉ after Feedback reporting 5% loss for one second, the controller's cap following it through `SetFixedTotalKbps`; fails today for the same reason.
````

## A13 — Task 27
Reason: A4's contract makes the datagram network's readiness wait also cover stream-network events, and Task 27 must test that before Task 30 relies on it.
Cost if wrong: One extra assertion.
### Old
````text
- `tests/Doment.Simulation.Tests/SimulatedDatagramNetworkTests.cs::RefusesUdpAndSignals` (unit): after `RefuseUdp(true)` no datagram is delivered; `Readiness(socket).Wait` returns as soon as a datagram for that socket is queued; fails today for the same reason.
````
### New
````text
- `tests/Doment.Simulation.Tests/SimulatedDatagramNetworkTests.cs::RefusesUdpAndSignals` (unit): after `RefuseUdp(true)` no datagram is delivered; `Readiness(socket).Wait` returns as soon as a datagram for that socket is queued; with a `SimulatedStreamNetwork` built with this network as `signals` and listening at the socket's address, the same wait also returns as soon as a connection to that listener is pending accept and as soon as a record arrives on a connection accepted from it, and returns false after its timeout with none; fails today for the same reason.
````

## A14 — Task 29
Reason: The linter reads only the first path on a Files line, so the Create of `MediaEndpointTests.cs` after a semicolon on a Modify line is invisible to it.
Cost if wrong: None. The line split changes no work.
### Old
````text
- Modify: `tests/Doment.Host.Tests/SecureRawClient.cs`; Create: `tests/Doment.Host.Tests/MediaEndpointTests.cs`
````
### New
````text
- Modify: `tests/Doment.Host.Tests/SecureRawClient.cs`
- Create: `tests/Doment.Host.Tests/MediaEndpointTests.cs`
````

## A15 — Task 36
Reason: No step defines an "in-process half" of A1, and `MediaEndpointTests.a1_…` covers A1.
Cost if wrong: None.
### Old
````text
- Modify: `tests/Doment.Core.Tests/media-transport.acceptance.cs` (A1, in-process half), `tests/Doment.Host.Tests/MediaEndpointTests.cs` (A1, sockets half), `tests/Doment.Protocol.Tests/SecureParserTests.cs`, `tests/Doment.Core.Tests/RecordLayerTests.cs`
````
### New
````text
- Modify: `tests/Doment.Host.Tests/MediaEndpointTests.cs` (A1), `tests/Doment.Protocol.Tests/SecureParserTests.cs`, `tests/Doment.Core.Tests/RecordLayerTests.cs`
````

## A16 — Header
Reason: Spec section 8 sizes a connection's buffer from the grant, but `TryAccept` and `Connect` take no grant, so `IStreamConnection` needs `SetBufferBytes`, and Tasks 27, 30 and 33 must be told its meaning, who implements it and who calls it.
Cost if wrong: Tasks 27 and 30 carry one interface member more than a later design might need; the client's Feedback is dropped at 16 KiB of uplink backlog.
### Old
````text
- Streams (Task 26), in `StreamTransport.cs`: `interface IStreamListener : IDisposable { SocketAddress LocalAddress { get; } bool TryAccept(out IStreamConnection? connection); TrafficClassStatus SetTrafficClass(int dscp); }`; `interface IStreamConnection : IDisposable { SocketAddress Peer { get; } StreamSend Send(ReadOnlySpan<byte> sealedRecord, bool reserved); StreamReceive TryReceive(Span<byte> record, out int length); int QueuedBytes { get; } TrafficClassStatus SetTrafficClass(int dscp); }`; `enum StreamSend { Queued, Full, Closed }`, `enum StreamReceive { Record, None, Closed }`; `interface IReadinessWait { bool Wait(TimeSpan timeout, CancellationToken stop); }`; `sealed class TcpStreamListener : IStreamListener` (`static TcpStreamListener Open(IPEndPoint bind)`), `sealed class TcpStreamConnection : IStreamConnection` (`static TcpStreamConnection? Connect(IPEndPoint host, TimeSpan timeout, CancellationToken stop)`), `sealed class SocketReadiness(IDatagramSocket udp, IStreamListener? listener, Func<IReadOnlyList<IStreamConnection>> connections) : IReadinessWait`. A connection's buffer is sized by `static int StreamBufferBytes(StreamParameters granted)` (one key frame at the granted maximum plus one frame interval at the maximum bitrate, plus 16 KiB reserved for `reserved: true` records).
````
### New
````text
- Streams (Task 26), in `StreamTransport.cs`: `interface IStreamListener : IDisposable { SocketAddress LocalAddress { get; } bool TryAccept(out IStreamConnection? connection); TrafficClassStatus SetTrafficClass(int dscp); }`; `interface IStreamConnection : IDisposable { SocketAddress Peer { get; } StreamSend Send(ReadOnlySpan<byte> sealedRecord, bool reserved); StreamReceive TryReceive(Span<byte> record, out int length); int QueuedBytes { get; } void SetBufferBytes(int bytes); TrafficClassStatus SetTrafficClass(int dscp); }`; `enum StreamSend { Queued, Full, Closed }`, `enum StreamReceive { Record, None, Closed }`; `interface IReadinessWait { bool Wait(TimeSpan timeout, CancellationToken stop); }`; `sealed class TcpStreamListener : IStreamListener` (`static TcpStreamListener Open(IPEndPoint bind)`), `sealed class TcpStreamConnection : IStreamConnection` (`static TcpStreamConnection? Connect(IPEndPoint host, TimeSpan timeout, CancellationToken stop)`), `sealed class SocketReadiness(IDatagramSocket udp, IStreamListener? listener, Func<IReadOnlyList<IStreamConnection>> connections) : IReadinessWait` (over `UdpDatagramSocket`, `TcpStreamListener` and `TcpStreamConnection` only: another `IDatagramSocket` or `IStreamListener` throws `ArgumentException` at construction and another `IStreamConnection` throws in `Wait`; over the simulated networks the wait is `SimulatedDatagramNetwork.Readiness`). `static class StreamTransport` holds `const int PrefixBytes = 2`, `const int ReservedBytes = 16384` (room only `reserved: true` records may use), `const int InitialBufferBytes = 32768`, `const int MinimumBufferBytes = ReservedBytes + PrefixBytes + MediaLimits.MaxDatagram` (17,586) and `static int StreamBufferBytes(StreamParameters granted)` (one key frame at the granted maximum bitrate plus one frame interval at that bitrate, as sealed records with their length prefixes and no parity, plus `ReservedBytes`; for a low grant the result is below `InitialBufferBytes`, 18,991 for 500 kbit/s at 120 fps, and for every in-bounds grant it is at least `MinimumBufferBytes`). `QueuedBytes` counts the user-space send buffer, length prefixes included, not the kernel's. `TryAccept` and `Connect` take no grant, so every connection, real or simulated, starts with a send-buffer bound of `InitialBufferBytes` (a connection that never authenticates holds no more), and `SetBufferBytes(bytes)` sets the bound: it throws `ArgumentOutOfRangeException` below `MinimumBufferBytes`, grows the buffer keeping its queued bytes when `bytes` is above the buffer's size, and otherwise only moves the bound. A non-reserved `Send` returns `Full` when the record with its prefix would take `QueuedBytes` past the bound less `ReservedBytes`; a reserved `Send`, past the bound. Task 27's simulated connections implement `SetBufferBytes` with this meaning (where Task 27 says "the user-space buffer of `StreamBufferBytes`", that is the bound a caller sets through `SetBufferBytes`; a new simulated connection starts at `InitialBufferBytes`). The host (Task 30) calls `connection.SetBufferBytes(StreamTransport.StreamBufferBytes(granted))` each time it grants a stream on a TCP connection, before that stream's first Media record. The client (Task 33) does not call it: it sends Control and Closed with `reserved: true`, and a Feedback, Recover, Probe or Keepalive that gets `Full` is dropped.
````

## A17 — Task 30
Reason: Nothing in Task 30 calls `SetBufferBytes` or says what the session does when `Send` returns `Full`, and no test fails when the call is missing, so a TCP session would run against the 32 KiB starting bound unnoticed.
Cost if wrong: One assertion's kernel buffer size is tuned by Task 30's implementer; a stalled session wakes its sender once per millisecond.
### Old
````text
3. `MediaSession` over TCP: `HostTransport` with `ErrorCorrection` false; each sealed record goes to `IStreamConnection.Send` (Control, ProbeReply and Closed with `reserved: true`); the session calls `HostTransport.SetQueuedBytes(connection.QueuedBytes, now)` after each send and each sender wake, which applies Task 18's TCP skip rule.
````
### New
````text
3. `MediaSession` over TCP: `HostTransport` with `ErrorCorrection` false. When the endpoint grants a StreamRequest on a TCP connection it calls `connection.SetBufferBytes(StreamTransport.StreamBufferBytes(granted))` before it starts the session, so before the first Media record (Contracts, Streams: without the call the connection keeps its 32 KiB starting bound and Media gets `Full` at 16 KiB). Each sealed record goes to `IStreamConnection.Send` (Control, ProbeReply and Closed with `reserved: true`). A Media or Timing record that gets `Full` is neither dropped nor sealed again: the session keeps the sealed bytes, waits 1 ms on the injected clock and offers the same bytes again before any later Media or Timing record (spec section 5: the host drops nothing it already encoded); `Closed` ends the session. The session calls `HostTransport.SetQueuedBytes(connection.QueuedBytes, now)` after each send and each sender wake, which applies Task 18's TCP skip rule. `SkipsOnFullBuffer` (Step 1) builds its pipe with `kernelBufferBytes` 8,192 and also asserts that the host connection's `QueuedBytes` at some time exceeds 16,384 (the unreserved room of a connection whose bound was never set), so a missing `SetBufferBytes` call fails the test.
````

## A18 — Task 29
Reason: Task 29 names no method for the type's route and does not know `RouteOutcome.Ignored`, so its implementer can authorise by hand or let a non-entry-point through by copying the version-0 `if Denied / else if Revoked` shape.
Cost if wrong: Two counter names, or the route moves in front of the parser; one extra assertion in `BusyAndDenied`.
### Old
````text
1. `HostEndpoint.Sealed`: Probe (45) is answered at once on the receive thread with ProbeReply (46) carrying the probe's sequence and t1, t2 the receive time and t3 the send time in host clock ticks as nanoseconds, as the version-0 Probe is answered today. After opening, a plaintext with version 1 and type 42-49 is parsed by `MediaParser` (rejections counted under their identifiers) and routed: the type's channel through `MediaEntryPoints`, then each Control record through `AuthorizeRecord`; a denied record is acknowledged and answered with Denied (41) naming the channel. Version-0 plaintexts keep today's path until Task 35.
````
### New
````text
1. `HostEndpoint.Sealed`: after opening, a plaintext with version 1 and type 42-49 is parsed by `MediaParser` (rejections counted under their identifiers). When the parser returns `None`, the endpoint routes the datagram before it does anything else with it: it calls `MessageRouter.Route(message.Type, connection, out Channel channel)`, the overload `RouteOutcome Route(MediaType type, HostConnection connection, out Channel channel)` that Task 28 added beside the Contracts' members, which authorises the type's `MediaEntryPoints` channel through the policy decision point; the endpoint does not look the channel up or ask the policy itself. `RouteOutcome` has four members since Task 28: `Handled` (from this overload and from `AuthorizeRecord` it always means the policy allowed the channel), `Denied`, `Revoked`, and `Ignored` (not something a client may send; the policy was not asked). The endpoint acts on a datagram or a record only when the outcome is `Handled`, written as a test for `Handled` and never as "not `Denied` and not `Revoked`", so that `Ignored` reaches no handler. For the type: `Revoked` is answered as the version-0 path answers it today (Closed with the revoked reason, the connection ended with `revoked`) and nothing the datagram carries is used; `Ignored` (Media, Timing or ProbeReply sent by a client) is dropped with no reply and counted under `MediaRejection.Type` (`type`). Only after `Handled`: Probe (45) is answered at once on the receive thread with ProbeReply (46) carrying the probe's sequence and t1, t2 the receive time and t3 the send time in host clock ticks as nanoseconds, as the version-0 Probe is answered today; a Control (42) datagram goes to the connection's `ControlStream.OnControl`, and neither that call nor any `RecordReader` or `TryTakeRecord` read of its records comes before the type's route (spec section 2: type 42 is authorised on `Control` before any record is read). Each record the stream then delivers is passed to `AuthorizeRecord(kind, connection, out channel)` before the endpoint acts on it: a `Denied` record is acknowledged, consumed and answered with Denied (41) naming the channel (spec section 7) and counted in the connection's `denied` as the version-0 path counts it; `Revoked` is answered as for the type; `Ignored` (StreamAccept, StreamBusy or StreamEnd sent by a client) is acknowledged, consumed and dropped with no answer, counted under `MediaRejection.ControlRecordKind` (`control-record-kind`). `BusyAndDenied` (Step 1) also asserts that a StreamAccept record the client sends on its control stream and a Timing (44) datagram the client sends each draw no reply beyond the control stream's ack, create no link and leave the connection open, and that a StreamRequest sent after them is answered as it would be without them. Version-0 plaintexts keep today's path until Task 35.
````

## A19 — Task 41
Reason: Task 40 passes `LinuxThreadScheduling` to `HostEndpoint` from `listen`, but no test of Task 40 or Task 41 asserts the `media priority` line, so a missed wiring leaves spec section 9's `listen` line unprinted with every suite green.
Cost if wrong: One extra grep in the acceptance script; it accepts `raised` or `not-permitted`, so it does not depend on the host's privileges.
### Old
````text
- `tests/build/media-transport.acceptance.sh::a25_release_listen_and_connect_stream_over_udp_and_tcp_and_list_the_pairing` (e2e): release `doment-agent pair --state-dir` and `doment pair --state-dir` pair over loopback by answering the prompts on stdin; `listen` and `connect --frames 600` exit 0 with 600 frames verified, again with `--transport tcp`; release `doment-agent devices` and `doment hosts` list the pairing; release `pair --yes` prints the usage line and exits 2 (A25); fails today because the script does not exist.
````
### New
````text
- `tests/build/media-transport.acceptance.sh::a25_release_listen_and_connect_stream_over_udp_and_tcp_and_list_the_pairing` (e2e): release `doment-agent pair --state-dir` and `doment pair --state-dir` pair over loopback by answering the prompts on stdin; `listen` and `connect --frames 600` exit 0 with 600 frames verified, again with `--transport tcp`; each `listen` process of these runs printed exactly one line that is `media priority raised` or `media priority not-permitted`, however many sessions it served (spec section 9 and A34 at the process: Task 40 passes `LinuxThreadScheduling` to `HostEndpoint`, and a host that refuses realtime scheduling prints `not-permitted`); release `doment-agent devices` and `doment hosts` list the pairing; release `pair --yes` prints the usage line and exits 2 (A25); fails today because the script does not exist.
````

## A20 — Task 30
Reason: Task 30 names no limit on how often a handshake starts over TCP or how many one connection may start, so an unauthenticated peer could drive unbounded signing on the receive thread; neither spec says whether TCP shares UDP's 64-a-second bucket.
Cost if wrong: Worst-case handshake starts are 128 a second across both transports instead of 64; a shared limit would be one bucket instance passed to both paths.
### Old
````text
2. Connections share the 64-connection limit; one TCP connection carries one session.
````
### New
````text
2. Connections share the 64-connection limit; one TCP connection carries one session and starts at most one handshake. A ClientHello on a TCP connection starts a handshake (`HostHandshake.Start`: the key agreement and the signature) only when that connection has started none before and a start is left in a token bucket TCP has to itself: at most 64 starts a second with a burst of 64, the rule UDP's ClientHello has (device-identity spec, "at most 64 new handshakes start per second"), kept apart from UDP's bucket as the pending limits are (spec section 8: "These do not use up UDP's 64 pending handshakes"), so a flood on one transport cannot take the other's starts. The two buckets are one internal type used twice (by `HandshakeAdmission` for UDP and by the TCP path), not two copies of the arithmetic. A connection has started its one handshake from the moment a start is taken for it, whatever `Start` or a later ClientFinish returns and whether or not the handshake was forgotten since: every later ClientHello on it is dropped without an answer and counted with the dropped handshakes, except a byte-identical repeat while its handshake is still pending, which gets the HostHello already made. A ClientHello that finds the bucket empty is dropped without an answer and counted the same way; it starts nothing and does not use up the connection's one handshake, and the connection stays under its 5 s limit. Step 1 gains `tests/Doment.Host.Tests/StreamEndpointTests.cs::HandshakeStarts` (unit, `ManualClock`): (a) on one connection a ClientHello, then a ClientFinish with the right connection id and a corrupt body, then a different ClientHello draw exactly one HostHello, and the dropped-handshake count rises by 1; (b) with the clock held, 64 connections from 64 addresses each send a ClientHello and each gets a HostHello; one of them is closed by its client, and once the host has dropped it a 65th connection from a new address is accepted and stays open, its ClientHello draws no HostHello and the dropped-handshake count rises by 1, while a UDP ClientHello sent at that moment gets its HostHello; after the clock advances 20 ms the same ClientHello sent again on the 65th connection gets a HostHello.
````

## A21 — Task 35
Reason: Task 35 says the version-0 path goes from `ClientSession.cs` but nothing makes its implementer delete the handshake and probe-reply window there, which name no `Skeleton` type and which `MediaClient` has carried as its own copy since Task 32.
Cost if wrong: None; the item lists deletions the task already implies and one grep.
### Old
````text
2. Rename `MediaSession` to `HostSession`; rename the router lists; remove every version-0 branch and `using Doment.Protocol.Skeleton`.
````
### New
````text
2. Rename `MediaSession` to `HostSession`; rename the router lists; remove every version-0 branch and `using Doment.Protocol.Skeleton`.
3. `ClientSession` keeps no session logic of its own: `Run` always builds a `MediaClient` and returns its result. Since Task 32 the media path has had its own handshake and its own probe-reply window (copies of `ClientSession`'s, changed by Task 33), so the ones in `src/Doment.Client/ClientSession.cs` are version-0 code although they name no `Skeleton` type, and they are deleted, not kept and not moved: `RunSession`, `Result`, `Handshake` and the `Handshaken` enum, `Send`, `Reply`, `Unseal`, `Receive`, `End`, `Heard` and `FirstReply`, with every field and constant only they use (the session id, both sealers, the handshake, keys and ClientFinish, the clock offset estimator, the rejection counts, the receive, reply, sealed and plaintext buffers, and the busy, end, probe and steady-allocation counters). What stays in `ClientSession`: the constructor, its `MediaPath`, `Timeline`, `MainSteadyAllocatedBytes`, `ReceiveSteadyAllocatedBytes`, `PresentSteadyAllocatedBytes`, `HostHellosDropped` and `SealedDropped` (the four that are not the present thread's read the `MediaClient` only), and Task 33's `Transport` and `OpenTcp`. `src/Doment.Client/MediaPath.cs`, which the Files list does not name, changes too: its `Reassembler` property and the construction from `requested.FrameBytes` go, with its `Frame` method and `IFrameSink` base if nothing else uses them. Step 4 also runs `rg -n 'OnHostHello|WriteClientHello|FirstReply|RecordSealer|ClockOffsetEstimator' src/Doment.Client/ClientSession.cs`, which prints nothing.
````

## A22 — Task 33
Reason: Task 18's TCP skip count ("less one") requests no skip between one and two frame intervals, against spec section 8 and A19; Task 33 must carry the corrected rule, run Core.Tests and commit `HostTransportTests.cs`, and its 20 s a19 run does not reach the case it bounds in most runs.
Cost if wrong: One line of `HostTransport`, two lines of one unit test and 20 s more per a19 run; A19's margin is the gap between the measured and the nominal drain rate, and the non-empty assertion depends on the target's climb time.
### Old
````text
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
````
### New
````text
- `tests/Doment.Client.Tests/TransportRaceTests.cs::a19_over_tcp_no_parity_and_the_send_buffer_stays_bounded` (integration): `Transport = Tcp`, a 10,000 kbit/s pipe, 20,000 kbit/s request, 40 s (4,800 frames; the spec names no run length, and the send target takes 15 to 20 s to climb back to the pipe's capacity after its first cut, so a 20 s run mostly ends before the buffer holds anything at a lease): no Media packet has m > 0, the host's `QueuedBytes` never exceeds `StreamBufferBytes`, `CongestionSkips` is above 0, and from 2 s the buffer holds at most one frame interval at the pipe's rate (10,416 bytes) whenever a lease is taken, with at least one lease from 2 s on finding the buffer non-empty, so the bound is tested against a buffer that filled (A19); fails today for the same reason.
- `tests/Doment.Client.Tests/TransportRaceTests.cs::a32_over_tcp_a_capacity_rise_raises_the_target_and_delay_stays_bounded` (integration): pipe rises from 10,000 to 30,000 kbit/s at 10 s: the encoder target at 11 s is above the one at 10 s and never below it from 11 s to 21 s; from 2 s no presented frame's capture-to-receive time exceeds 100 ms while capacity is below the request (A32); fails today for the same reason.
- `tests/Doment.Client.Tests/TransportRaceTests.cs::PrintsTransportAndDscp` (integration): the client's output holds `transport udp` with its session line and `dscp 34`; over TCP with the stream network's `Marking` `Failed`, `transport tcp` and `dscp off failed`; fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `Auto`: send the UDP ClientHello; at 500 ms without a HostHello, `OpenTcp` and send a second ClientHello (new random, new ephemeral key) over TCP; check every 10 ms; first completed wins, UDP on a tie; close the loser (TCP socket closed; a completed UDP handshake ended with Closed); `Udp` and `Tcp` use one transport only.
2. Over TCP the same media path runs with records from `IStreamConnection`; `SetTrafficClass(34)` on the socket of the transport in use; print `dscp` as Contracts says.
3. Fix at their cause any host or core rule A19 or A32 shows wrong, under Task 21's rule for starting constants.
4. A19 shows the TCP skip rule wrong, and this item replaces the count in Task 18's Step 3 item 6 and in its `SkipsOnSendBuffer` line, both of which say "less one": while the send buffer holds more than one frame interval at the measured drain rate, the skip count is the buffer's whole frame intervals at that rate, with no "less one" (spec section 8: the host skips while the buffer holds more than one frame interval; A19: at most one at a lease). "Less one" is the UDP skip test's count (spec section 5) and stays there: the UDP backlog is read after the leased frame is admitted and so holds one interval in the normal case, while the TCP occupancy is read before the leased frame's records enter the buffer. With "less one" a buffer between one and two intervals requests no skip and stays near two (measured: 19,832 and 20,198 bytes at leases against a bound of 10,416). This task therefore also edits two files its Files list does not name. In `src/Doment.Core/Transport/HostTransport.cs`, `SendBufferSkip` keeps its two guards (no measured rate yet, and an occupancy of at most one interval, both returning 0) and its last line becomes `return (int)Math.Min(int.MaxValue, Math.Floor(_queuedBytes / interval));`; the comment above it says the count is the buffer's whole frame intervals at its measured drain rate while it holds more than one, and that it is not less one as the UDP count is because the occupancy does not yet hold the leased frame. In `tests/Doment.Core.Tests/HostTransportTests.cs::SkipsOnSendBuffer`, the expected count in `AssertBufferSkips` becomes `intervals > 1 ? (int)Math.Floor(intervals) : 0`, and the precondition of the refilled phase (`Assert.Contains(rig.Leases.Skip(refilled), ...)`) becomes `l.Reported > interval`, since the rule now holds the buffer under two intervals there; the first phase's `l.Reported > 2 * interval` stays (the opening key frame leaves about eight intervals), and no other assertion of the test changes. `SkipTest`, `SkipsOnBacklog` and the UDP path are not touched. If a19's last clause still fails, the bound is not loosened and the run is not shortened: the failing lease's occupancy and the measured interval go back to the ruling seat. Run a19 alone five times before Step 4.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release && timeout 900 dotnet test --project tests/Doment.Host.Tests -c Release && timeout 1800 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: PASS, Client.Tests three runs in a row.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Client src/Doment.Host src/Doment.Core/Transport tests/Doment.Client.Tests/TransportRaceTests.cs tests/Doment.Core.Tests/HostTransportTests.cs
````

## A23 — Task 33
Reason: A22's count (`floor(queued / interval)`) requests a skip only after a lease has already found more than one interval, and a19 failed its last clause once in nine runs (10,613 bytes against 10,416); the count spec section 8 points to is section 5's, whose backlog holds the leased frame.
Cost if wrong: A few lines of `SendBufferSkip` and of one unit test; A19 then rests on the skip reaching the encoder before its next capture and on the measured drain rate not exceeding the pipe's, and a stale measured rate can request extra skips for up to a second after a capacity rise.
### Old
````text
4. A19 shows the TCP skip rule wrong, and this item replaces the count in Task 18's Step 3 item 6 and in its `SkipsOnSendBuffer` line, both of which say "less one": while the send buffer holds more than one frame interval at the measured drain rate, the skip count is the buffer's whole frame intervals at that rate, with no "less one" (spec section 8: the host skips while the buffer holds more than one frame interval; A19: at most one at a lease). "Less one" is the UDP skip test's count (spec section 5) and stays there: the UDP backlog is read after the leased frame is admitted and so holds one interval in the normal case, while the TCP occupancy is read before the leased frame's records enter the buffer. With "less one" a buffer between one and two intervals requests no skip and stays near two (measured: 19,832 and 20,198 bytes at leases against a bound of 10,416). This task therefore also edits two files its Files list does not name. In `src/Doment.Core/Transport/HostTransport.cs`, `SendBufferSkip` keeps its two guards (no measured rate yet, and an occupancy of at most one interval, both returning 0) and its last line becomes `return (int)Math.Min(int.MaxValue, Math.Floor(_queuedBytes / interval));`; the comment above it says the count is the buffer's whole frame intervals at its measured drain rate while it holds more than one, and that it is not less one as the UDP count is because the occupancy does not yet hold the leased frame. In `tests/Doment.Core.Tests/HostTransportTests.cs::SkipsOnSendBuffer`, the expected count in `AssertBufferSkips` becomes `intervals > 1 ? (int)Math.Floor(intervals) : 0`, and the precondition of the refilled phase (`Assert.Contains(rig.Leases.Skip(refilled), ...)`) becomes `l.Reported > interval`, since the rule now holds the buffer under two intervals there; the first phase's `l.Reported > 2 * interval` stays (the opening key frame leaves about eight intervals), and no other assertion of the test changes. `SkipTest`, `SkipsOnBacklog` and the UDP path are not touched. If a19's last clause still fails, the bound is not loosened and the run is not shortened: the failing lease's occupancy and the measured interval go back to the ruling seat. Run a19 alone five times before Step 4.
````
### New
````text
4. A19 shows the TCP skip rule wrong, and this item replaces the count in Task 18's Step 3 item 6 and in its `SkipsOnSendBuffer` line. What Task 18's count leaves out is the leased frame, not the "less one": over TCP the count is spec section 5's count with the send buffer as the backlog and the buffer's measured drain rate as the rate (spec section 8: the host "skips frames (section 5)"; section 5's backlog is the bytes admitted, the leased frame among them). The backlog is the occupancy last passed to `SetQueuedBytes` plus what the leased frame adds to `QueuedBytes`, its sealed bytes with their length prefixes (`plan.SealedBytes + StreamTransport.PrefixBytes * plan.Packets`). When that occupancy is above 0 and the backlog is above one frame interval at the measured drain rate, the skip count is the backlog's whole frame intervals at that rate less one; otherwise it is 0. An occupancy of 0 requests nothing whatever the frame's size (spec section 8: the host skips "while the buffer holds" more than a frame interval): the last frame drained inside its interval, and the measured rate may be older than the path, because time with an empty buffer does not count toward it. A skipped frame adds nothing to the buffer, so the lease after a request finds the backlog's remainder, less than one measured interval (A19), whenever the skip reaches the encoder before its next capture. Three other counts were tried and are refused: Task 18's whole intervals of the occupancy less one requests nothing between one and two intervals (19,832 and 20,198 bytes at leases against A19's 10,416); the whole intervals of the occupancy with no "less one" requests nothing until a lease has already found more than one interval (10,613 bytes at a lease 36,991 ms in, 1 failure in 9 runs); and the count above without the occupancy guard requests a skip on every 20,000 kbit/s frame over an empty buffer whose measured rate is still 10,000 kbit/s. This task therefore also edits two files its Files list does not name. In `src/Doment.Core/Transport/HostTransport.cs`, `OnLease` passes the frame to the rule, `skip = Math.Max(skip, SendBufferSkip(plan.SealedBytes + StreamTransport.PrefixBytes * plan.Packets));`, and `SendBufferSkip(int leased)` is, in this order and with nothing else: return 0 when `_drainTotalTicks == 0 || _queuedBytes == 0`; `double interval = (double)_drainTotalBytes * _interval / _drainTotalTicks;`; `double backlog = (double)_queuedBytes + leased;`; return 0 when `interval <= 0 || backlog <= interval`; `return (int)Math.Min(int.MaxValue, Math.Floor(backlog / interval) - 1);`. The comment above the method is replaced, wrapped at the file's 120 columns, by one that says two things and nothing about a task or an earlier count: the TCP skip count (spec sections 5 and 8) is the send buffer with the leased frame's records in it, in whole frame intervals at the buffer's measured drain rate, less one; and an empty buffer asks for nothing whatever the frame's size, because the last frame drained inside its interval and the measured rate may be older than the path, since time with an empty buffer does not count toward it. In `tests/Doment.Core.Tests/HostTransportTests.cs::SkipsOnSendBuffer`, `AssertBufferSkips` computes for each lease `FramePlan plan = Packetiser.Plan(lease.Bytes, 0, false);`, `double intervals = (lease.Reported + plan.SealedBytes + StreamTransport.PrefixBytes * plan.Packets) / interval;` and `int expected = lease.Reported > 0 && intervals > 1 ? (int)Math.Floor(intervals) - 1 : 0;`. The block that passes over the opening lease (`if (lease.At == from.Leases[0].At) { continue; }` with its comment) is deleted: that lease reports 0 bytes, so its expected count is 0 by the formula and it is checked like every other lease; if the test then fails at that lease only, the block is restored and the lease's request is recorded in the ledger. The two-line comment about the buffer's last millisecond goes directly above the `Math.Abs(intervals - Math.Round(intervals)) < 0.01` test, which it explains. The refilled phase's precondition stays `l.Reported > interval` (a frame of two intervals entering an empty buffer leaves more than one at the next lease), the first phase's `l.Reported > 2 * interval` stays, and no other assertion of the test changes. `SkipTest`, `SkipsOnBacklog`, the UDP path and `MediaSession` are not touched, and a19 stays as its line above says (40 s, the non-empty assertion, the bound of 10,416 bytes). The six a19 runs of 40 s already made with this `SendBufferSkip` (worst lease 9,599 bytes) stand for five runs alone before Step 4 as long as the method's statements are unchanged from those runs; otherwise run a19 alone five times first. Step 4 is the first run of `StreamEndpointTests.SkipsOnFullBuffer`, `StreamEndpointTests.KeepsRecordsOnAFullBuffer` and a32 against this count. If any of those three fails, or a19's last clause fails again, the count, the bound and the run length are not edited further: the failure goes back to the ruling seat with the failing lease's occupancy and the occupancies of the three leases before it (from `rig.Host.Leases()` for a19). Record for the final review, as one ledger line: the TCP skip rule counts the leased frame, which is one of two readings of spec section 8's sentence; A19 holds by construction only when a skip reaches the encoder before its next capture and the measured drain rate does not exceed the pipe's; and for up to a second of non-empty time after a capacity rise the measured rate is stale and can request skips the path does not need.
````

## A24 — Task 41
Reason: Task 41's a20 says "`connect` one" without naming the stream, nothing checks the `session … transport` line of spec section 8 at the process, and nothing shows that A25's `--transport tcp` run went over TCP.
Cost if wrong: Two greps in the acceptance script; the `udp` assertion on the default run fails if a loopback handshake takes more than 500 ms on a heavily loaded host.
### Old
````text
- `tests/build/media-transport.acceptance.sh::a20_listen_and_connect_print_dscp_34_on_linux` (e2e): in the same runs, `listen` printed exactly one `dscp 34` line and `connect` one (A20, lines); fails today for the same reason.
````
### New
````text
- `tests/build/media-transport.acceptance.sh::a20_listen_and_connect_print_dscp_34_on_linux` (e2e): in the same runs, `listen` printed exactly one `dscp 34` line, and each `connect` wrote to its standard error (where Task 38 sends `ClientSession.Log`; standard output stays the one JSON summary line) exactly one line matching `^session [0-9a-f]{8} transport (udp|tcp)$` followed by exactly one `dscp 34` line; the session line names `udp` in the run without `--transport` and `tcp` in the `--transport tcp` run, which is what shows that run went over TCP (A20, lines; spec section 8, "prints `transport udp|tcp` with its session line"; A25's two transports); fails today for the same reason.
````

## A25 — Task 38
Reason: `ConnectOptions.Transport` defaults to `Auto`, `MediaClient` throws for `Auto` or `Tcp` without `OpenTcp`, and Task 38 names neither `OpenTcp`, a connect timeout, `Log` nor a stream, so `connect` would throw on every run until Task 40 and print neither line of spec sections 8 and 9.
Cost if wrong: One constant (the 2 s timeout) and one argument (the stream) in `ConnectCommand`.
### Old
````text
2. `ConnectCommand.Run` and `PairCommand` call the moved members; the usage text in `ConnectCommand` and its three pinned copies change together, byte for byte.
````
### New
````text
2. `ConnectCommand.Run` and `PairCommand` call the moved members; the usage text in `ConnectCommand` and its three pinned copies change together, byte for byte.
3. `ConnectCommand.Connect` sets three init members on the `ClientSession` it builds and leaves a fourth unset. Task 33 added `IReadinessWait? Readiness` and `TextWriter? Log` to `ClientSession` beside the Contracts' `Transport` and `OpenTcp`. `Transport = options.Transport`. `OpenTcp = stop => TcpStreamConnection.Connect(options.Host, TimeSpan.FromSeconds(2), stop)`, the host's address with the same port number as UDP (spec section 8): without `OpenTcp` the session throws `InvalidOperationException` for `Auto` and `Tcp`, and `Auto` is the default, so every `connect` would throw. The timeout is 2 s and is not raised without a ledger ruling: the session calls `OpenTcp` once, on its main thread, so the timeout is how long UDP ClientHello resends can be held in `Auto`, and 2 s covers one retransmitted SYN; `Connect` returns null when the connection is refused or times out, after which `Auto` goes on over UDP alone and `Tcp` ends with exit 4. `Log = stderr`, the `TextWriter stderr` that `Run` receives, passed down to `Connect`: once the handshake has completed the session writes `session <connection id as 8 hex digits> transport udp|tcp` and then `dscp 34` or `dscp off failed|unsupported` there (spec sections 8 and 9). Neither line goes to standard output, which stays exactly the one JSON summary line that `ClientProcessTests` parses. `Readiness` is not set: null makes the session build a `SocketReadiness` over the command's `UdpDatagramSocket` and the `TcpStreamConnection`. No test of this task reads the two lines; Task 41's a20 does, in release builds. Until Task 40 gives `listen` a TCP listener, `connect --transport tcp` against it exits 4, which no test of this task runs. Task 40's Files line also says `connect` passes `OpenTcp`; that is then already done here and Task 40 keeps it.
````

## A26 — Task 33
Reason: With the client reading each TCP record as it arrives, a19 and a32 show that nothing lowers the send target while the TCP skip rule holds the send buffer level, so Task 33 must add the rule that does, its unit tests, the files it touches and a Step 4 that shows the fix.
Cost if wrong: One controller method, a few lines of `OnLease`, one new unit test, one reworked phase of `SkipsOnSendBuffer` and one a19 assertion; a spurious skip after a capacity rise would also cut the target.
### Old
````text
- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release && timeout 900 dotnet test --project tests/Doment.Host.Tests -c Release && timeout 1800 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: PASS, Client.Tests three runs in a row.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Client src/Doment.Host src/Doment.Core/Transport tests/Doment.Client.Tests/TransportRaceTests.cs tests/Doment.Core.Tests/HostTransportTests.cs
````
### New
````text
5. A19 and A32 show a second rule wrong, and this item adds what spec section 8 leaves out; it is carried out inside fix round 1, which stays open until Step 4 below passes. Section 8 says the delay-based controller is enough over TCP because arrival-time growth shows the queue wherever it sits. Item 4's skip rule holds the send buffer level at about one frame interval, so arrival times stop growing, the trend line reads the path as normal and nothing lowers the send target: through the 10,000 kbit/s pipe the encoder target stayed at 19,025 kbit/s for 40 s at 59 to 60 frames a second in a19 (leases found 17,480 and 18,027 bytes against 10,416), and in a32 it grew 8 % a second from 19,025 to 28,179 kbit/s while the frame rate fell from 55 to 43 (717 frames decoded from 2 s to 10 s). Both tests passed before only because the rig's client read records in 20 ms batches; fix round 1's change to `src/Doment.Simulation/SimulatedStreamNetwork.cs` (the connecting side's readiness wait wakes for a record and for the host's close) and its two tests in `tests/Doment.Simulation.Tests/SimulatedDatagramNetworkTests.cs` stay and are not withdrawn. The rule: over TCP, a lease whose send-buffer skip count (item 4's `SendBufferSkip`) is above 0 is also an overuse signal, answered as spec section 6 answers overuse with the send buffer's measured drain rate in place of the receive rate. The delay target becomes 0.85 × that drain rate when that is lower than the delay target; otherwise nothing changes, growth included. The rule never raises the target, fires at every such lease (a repeat with the same rate changes nothing), runs in fixed mode too (it moves the send target; the encoder target stays fixed), and is reported through the controller's existing report as `rate <kbps> reason overuse` (more than 10 %, at most once a second). The drain rate is used and not the Feedback receive rate because a stream sending under the path's capacity has its own rate as its receive rate, and a later key frame would then cut a target that fits the path. This task therefore also edits files its Files list does not name: `src/Doment.Core/Transport/Congestion/CongestionController.cs`, `tests/Doment.Core.Tests/CongestionControllerTests.cs`, and the two simulation files above; `HostTransport.cs` and `HostTransportTests.cs` are already named by item 4. `CongestionController` gains one public member beyond its Contracts entry, `void OnSendBufferSkip(double drainBytesPerSecond, long now)`, with these statements in this order and nothing else: `Start(now);` `double before = SendTarget;` `double cut = Math.Max(_floor, DecreaseFactor * drainBytesPerSecond);` then, only when `drainBytesPerSecond > 0 && cut < _delayTarget`: `_delayTarget = cut;` `_decreaseRate = drainBytesPerSecond;` `_increasing = false;` and then always `Moved(before, RateReason.Overuse);` `Report(now);`. It does not touch `_lastFeedback`, the trend line or the loss cap, and `RateReason` gains no member. Its comment says only why: over TCP the skip rule holds the send buffer level, so arrival times stop growing and the trend line reads a path the stream overruns as normal (spec section 8). In `HostTransport.OnLease` the block `if (!_settings.ErrorCorrection) { skip = Math.Max(skip, SendBufferSkip(...)); }` becomes: `int buffered = SendBufferSkip(plan.SealedBytes + StreamTransport.PrefixBytes * plan.Packets);` then, when `buffered > 0`, `_controller.OnSendBufferSkip((double)_drainTotalBytes * _frequency / _drainTotalTicks, now);` and `ApplyTarget(now);`, then `skip = Math.Max(skip, buffered);`. The call comes after `_skipTest.SkipFor`, so the section 5 count of this lease is taken at the old target, and the new target leaves in the same `EncoderRequest` as the skip. `SendBufferSkip`'s statements, its guards and item 4's count are not edited; `SkipTest`, the UDP path and `MediaSession` are not touched. Tests, written first and seen failing (the controller test fails to build until the member exists; the new assertions of `SkipsOnSendBuffer` fail on today's code because the target stays 20,000). (a) New `tests/Doment.Core.Tests/CongestionControllerTests.cs::SendBufferSkipCuts` (unit): with start 20,000 and maximum 100,000, after 600 ms of clean Feedback a call with 10,000 kbit/s (`10_000 * 125.0`) at the feed's current time makes `SendTargetKbps` 8,500 and `TryTakeRateChange` returns 8,500 with `Overuse`; one more second of clean Feedback then raises the target by less than 4 % (additive, not 8 % a second); a call with 20,000 kbit/s leaves the target as it is and queues no rate change, and so does a call with 0; a call with 400 kbit/s gives the floor, 500; a controller with `Fixed` and `FixedTotalKbps` 24,000 called with 10,000 kbit/s gives 8,500. (b) `tests/Doment.Core.Tests/HostTransportTests.cs::SkipsOnSendBuffer`: after `AssertBufferSkips(rig, 0)` of the first phase, `rig.Transport.SendTargetKbps` is within 8,300 to 8,700 and the first request of `rig.Requests` that carries a skip also carries a `TargetKbps` below 10,000. The empty phase no longer runs one second: it runs in steps of one second until `rig.Transport.SendTargetKbps` is 20,000 again, for at most 120 s of virtual time, and asserts that it got there; its three assertions stay (every lease reports 0, no request since `emptyFrom` carries a skip, more than 100 leases), and they now cover frames of two frame intervals at the measured rate over an empty buffer, which is item 4's zero-occupancy guard; the comment above the phase says the buffer stays empty while the target climbs back. The refilled phase keeps its precondition `l.Reported > interval` and `AssertBufferSkips(rig, refilled)`, and gains the same 8,300 to 8,700 check after it. `AssertBufferSkips`, the first phase's `l.Reported > 2 * interval` and the last three assertions of the test are not edited. The two ranges may be widened to within 5 % of 8,500 and the 120 s bound raised if the run shows the need, each with a ledger line; if any other assertion of the test fails, it returns to the ruling seat. (c) `TransportRaceTests.a19` gains one assertion and loses none: the last entry of `rig.Host.Targets()` before 2 s and every entry from 2 s on is at most 12,000 kbit/s, with `rig.Describe(start)` in the message (the stuck state held 19,025; a target that approaches the pipe from below is cut at its first skip, a few percent above 10,000). (d) `TransportRaceTests.a32` keeps every assertion, the 900-frame count included, and the messages of its first two assertions gain `"\n" + rig.Describe(start)` so a failure there carries its per-second table. The run length, the bound of 10,416 bytes, the non-empty assertion and the skip count stay as items 4 and the a19 line say. How Step 4 counts: a19 alone five times and a32 alone three times, each in a fresh process, all passing, come first. A whole-project run in which a19 or a32 fails is a failure and goes back to the ruling seat with the test's message; nothing is edited to meet it. A whole-project run whose only failures are tests outside `TransportRaceTests` that this task's diff does not touch, each of which then passes three times alone at the same tree, is void and is run again, with `cat /proc/loadavg` recorded before it; a third void run goes back to the ruling seat. Fix round 1 then makes three commits, one per concern, in this order: the simulation wake with its two tests (`fix(simulation): wake the connecting side's wait`), the `OpenTcp` fix in `MediaClient.cs` with `SlowOpenTcpLeavesUdpItsAnswer`, and this rule with its tests and the a19 and a32 edits (`fix(core): cut the target on a TCP buffer skip`). Record for the final review, as one ledger line that replaces the earlier line "over TCP the send target can keep growing above the pipe's rate": over TCP a send-buffer skip also cuts the send target to 0.85 × the buffer's measured drain rate, a rule spec sections 6 and 8 do not state and the owner should confirm; on a real kernel buffer the first measured rate is too high and the target settles only after about half a second of non-empty time; a skip requested on a stale measured rate after a capacity rise now also costs a cut; and spec section 11 places A32 in `TransportScenario` while this plan runs it on the system clock.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 1800 dotnet test --project tests/Doment.Core.Tests -c Release && timeout 900 dotnet test --project tests/Doment.Simulation.Tests -c Release && timeout 900 dotnet test --project tests/Doment.Host.Tests -c Release`; then a19 alone five times and a32 alone three times; then `timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release -- --filter-class Doment.Client.Tests.TransportRaceTests` three times; then `timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release` three times.
Expected: PASS. The class `TransportRaceTests` alone passes three runs in a row (a32 failed three of three there before item 5), then Client.Tests passes three runs in a row, counted as item 5 says.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Client src/Doment.Host src/Doment.Core/Transport src/Doment.Simulation/SimulatedStreamNetwork.cs tests/Doment.Client.Tests/TransportRaceTests.cs tests/Doment.Core.Tests/HostTransportTests.cs tests/Doment.Core.Tests/CongestionControllerTests.cs tests/Doment.Simulation.Tests/SimulatedDatagramNetworkTests.cs
````

## A27 — Task 33
Reason: `SetQueuedBytes` counts a report period in which the buffer emptied as time spent draining, so the drain rate that item 5's cut and item 4's count use reads low (refilled phase of `SkipsOnSendBuffer`: 7,770 against 8,300 to 8,700), against spec section 8's "intervals when it was non-empty"; Task 33 must carry the corrected measurement and rerun Step 4.
Cost if wrong: One condition in `HostTransport.SetQueuedBytes`, one comment in `HostTransportTests.cs` and a second full Step 4; A19's last clause loses the margin the low reading gave it.
### Old
````text
- [ ] **Step 4: Run test to verify it passes**
````
### New
````text
6. Item 5 shows the send buffer's drain rate measured wrongly at one edge, and this item replaces item 5's sentence "The two ranges may be widened to within 5 % of 8,500 and the 120 s bound raised if the run shows the need, each with a ledger line": neither range of `SkipsOnSendBuffer` is widened (both stay 8,300 to 8,700); the 120 s bound may still be raised with a ledger line. `HostTransport.SetQueuedBytes` (Task 18's code) counts the whole time since the last report whenever that report was above 0, also when this report finds the buffer empty, so the time after the buffer emptied counts as time it drained and the rate reads low by up to one report period per busy spell: with item 5's rule the refilled phase of `SkipsOnSendBuffer` gave 7,770 kbit/s, which is 0.85 × about 9,141 on a buffer that drains 10,000. Spec section 8 measures the rate "over intervals when it was non-empty"; a period in which the buffer emptied is not one, and when inside it the buffer emptied is unknown, so the period is left out, not estimated. The low rate defeats item 5's reason for using the drain rate: a target that fits the path would be cut to about 0.78 × the pipe at the next sudden refill. The change is one condition in `src/Doment.Core/Transport/HostTransport.cs`: in `SetQueuedBytes`, `if (_queuedKnown && _queuedBytes > 0 && now > _queuedAt)` becomes `if (_queuedKnown && _queuedBytes > 0 && bytes > 0 && now > _queuedAt)`. No other statement of the method changes: the block's body is as it is, and `_queuedKnown`, `_queuedBytes`, `_queuedAt` and `_sentSinceQueued` are still set on every call. The comment above the method keeps its first sentence and its second up to "less this one", and its last clause ("the time between counts only when the buffer was not empty") is replaced, wrapped at the file's 120 columns, by: "The time between counts only when the buffer was not empty at both calls: a call that finds it empty cannot tell when it emptied, and counting that time reads the rate low." `SendBufferSkip`, `OnLease`, `CongestionController`, `SkipTest`, the UDP path and `MediaSession` are not touched (`MediaSession.Stream` already reports after every send and at every wake before its next send, so in the host every sample that spans empty time ends in a report of 0 and is left out). In `tests/Doment.Core.Tests/HostTransportTests.cs::SkipsOnSendBuffer` no assertion changes. The refilled phase's failure already seen (7,770 against 8,300 to 8,700) is this item's failing run; its output is kept as `task-33-fix1-red-drain.log` (taken from the Step 4 log's Core.Tests run, or by running the test once before the edit). In `AssertBufferSkips` the `if (Math.Abs(intervals - Math.Round(intervals)) < 0.01) { continue; }` block stays and the two-line comment above it, which is now false, becomes: "The measured rate is the rig's 1,250 bytes a millisecond, but the transport computes its interval from sums, so a backlog within a hundredth of a whole number of intervals may round either way." If either range, or any other assertion of `SkipsOnSendBuffer` or of `SendBufferSkipCuts`, fails after the change, nothing is widened or edited to meet it: the failing value goes back to the ruling seat. Step 4 below starts again from its first command after this edit, and no run made before it counts (the Step 4 sequence that was running when this item was written is void); it is the first run of `StreamEndpointTests.SkipsOnFullBuffer`, `StreamEndpointTests.KeepsRecordsOnAFullBuffer`, a19 and a32 against this measurement, and a19 and a32 must show what items 4 and 5 say, every assertion unchanged, counted as item 5 says. From the five solo a19 runs, write one ledger line with the largest occupancy a lease found from 2 s on in each run (from `rig.Host.Leases()`), because the bound of 10,416 bytes is now held by the measured rate being the pipe's and no longer by a rate that read low; a failure of a19's last clause returns to the ruling seat as item 4 says, and the bound, the run length and the skip count are not edited. The change and the comment go into item 5's third commit (`fix(core): cut the target on a TCP buffer skip`), not a commit of their own, because the only test that fails without the change is the refilled-phase range that item 5 adds; the commit's body says that a report that finds the send buffer empty no longer counts toward the drain rate, and why. Record for the final review, as one ledger line beside item 5's: spec section 8's "the rate measured over intervals when it was non-empty" is implemented as report periods with the buffer non-empty at both ends, a period in which it emptied being left out; A19's last clause holds by the skip rule only while the measured drain rate does not exceed the pipe's; with fewer samples kept, the one second of non-empty time the rate covers spans more wall time, so the rate is staler after a capacity change; and a lease admitted from the sender's idle take still uses an occupancy up to 1 ms old.

- [ ] **Step 4: Run test to verify it passes**
````

## A28 — Task 34
Reason: Step 3 item 5 forbids changing delivery and timing assertions and Step 4 expects the whole check to pass, but with the commands on the media format three impaired-run expectations state version 0's missing error correction and two receive-stage tests expose a `sent` instant stamped after the parity shards.
Cost if wrong: One stamp in `HostTransport`, one unit assertion and four end-to-end assertions; if the receive stage still reads about 9.0 ms the session returns to the ruling seat with the measured values and no bound has moved.
### Old
````text
5. No assertion about delivery counts, timing, reports or exit codes changes except the version-0 wire statements of item 3 and the encoder output of item 1.

- [ ] **Step 4: Run the suites**

Run: `timeout 3600 bash build/check.sh test && rg -n 'Protocol\.Skeleton|Fragmenter|Reassembler|WireFormat0' tests src/Doment.Agent src/Doment.Cli`
Expected: PASS; `rg` prints nothing.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Agent src/Doment.Cli src/Doment.Client src/Doment.Simulation tests
git commit -m "test: move the suites to the media format"
```
````
### New
````text
5. No assertion about delivery counts, timing, reports or exit codes changes except the version-0 wire statements of item 3, the encoder output of item 1, the four impaired-run assertions of item 6 and the one unit assertion of item 7. The receive-stage bounds (9.5 to 12 ms in `HarnessScenarioTests.Attribution` and measurement-harness a1; -0.5 to 2 ms in `HarnessScenarioTests.Offset` and measurement-harness a3) do not change.
6. Impaired runs (amendment A28). Version 0 lost a frame with any one of its fragments; error correction and the recovery loop now deliver it, and spec A28 (at least 95% of frames) replaces walking-skeleton A3's "`complete` is between 90 and 210" and measurement-harness A17's "impaired run's report has `lostInNetwork` above 0". These files join this task's Files: `tests/Doment.EndToEnd.Tests/BenchScenarioTests.cs`, `tests/Doment.EndToEnd.Tests/walking-skeleton.acceptance.cs`, `tests/Doment.EndToEnd.Tests/measurement-harness.acceptance.cs`. Exactly four assertions change and nothing else in the three tests; no method is renamed and no `connect` option is added (Task 38 adds the bitrate options; A28's own run at `--bitrate 8000 --max-bitrate 8000` is Task 41's):
   - `BenchScenarioTests.ImpairedPath`: `Assert.InRange(complete, 90, 210);` becomes `Assert.True(complete >= 285, $"complete {complete}");`.
   - `WalkingSkeletonAcceptance.a3_the_impaired_scenario_ends_with_loss_on_the_agents_up_queue_and_the_nat_address_as_peer`: the same `InRange` line becomes the same `complete >= 285` line, and `Assert.True(delivery.GetProperty("lostInNetwork").GetInt64() > 0, $"lostInNetwork in {delivery}");` becomes the same call with `<= 15`.
   - `MeasurementHarnessAcceptance.a17_an_impaired_run_with_report_loses_frames_in_the_network_and_keeps_the_offset_within_its_bound_of_zero`: `Assert.True(Long(delivery, "lostInNetwork") > 0, $"lostInNetwork in {delivery}");` becomes the same call with `<= 15`.
   The loss on the agent's `up` queue (`Assert.NotEmpty(run.Packets("agent/up", "loss"))`), `complete + incomplete` against the close line, the delivery sums, the offset bound and the peer address stay as they are. a3 and a17 get the comment this task's other superseded statements carry, and the commit body names walking-skeleton A3 and the impaired half of measurement-harness A17 as superseded by this spec's A28. Write one ledger line: `Task 39: minor (deferred): once the report carries fecRecoveredFrames, walking-skeleton a3 and measurement-harness a17 (impaired) can assert it above 0; until then a17's impaired run does not itself show that the path lost anything`.
7. The sent instant (amendment A28). These files join this task's Files: `src/Doment.Core/Transport/HostTransport.cs`, `tests/Doment.Core.Tests/HostTransportTests.cs`. Today `HostTransport.TryNextPacket` writes a sent frame's Timing with the `now` of the call that finds `_packetiser.Remaining == 0`, which is after the frame's parity shards have left; the client stamps `received` when the k-th shard completes the frame, so the receive stage reads short by the time the parity shards take to pace. Change only the value written as sent ns: it is the `now` of the first `TryNextPacket` call made after the frame's last data shard was handed out. A frame's first `FramePlan.Shards` packets are its data shards (every round sends data before parity), so count the packets handed out for the current frame and take the stamp at the next call once the count reaches `Packetiser.Plan(...).Shards`; with no parity (TCP) that call is the one that writes the Timing, as today. The Timing still follows the frame's last packet, and capture, encoded and outcome Timings are unchanged. In `HostTransportTests.SendsFramesPaced`, `Assert.Equal(rig.Packets[last].At, timing.SentNs);` becomes an assertion that `timing.SentNs` equals the `At` of the frame's last data packet (`rig.Media(frame)[rig.Media(frame)[0].DataShards - 1].At`; every frame of that run is one block), plus one assertion that for at least one of frames 0 to 10 that `At` is earlier than the `At` of the frame's last packet, so the test fails against today's stamp. Write the test change first and see it fail. Write two ledger lines: `Task 42: note — docs/architecture.md's Measurement harness section defines sent as the instant after the frame's last data shard is handed to the socket (amendment A28)`, and a Ruling line that this definition is one neither spec states, for the owner to confirm.
8. If, after item 7, `HarnessScenarioTests.Attribution` or measurement-harness a1 run alone still reads a receive p50 below 9.5 ms, the cause is not the stamp: change no bound, leave item 7 uncommitted, and send the ruling seat both p50 values with one `--report-frames` report of the run.

- [ ] **Step 4: Run the suites**

Run: `timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`, then each of these four alone from `tests/Doment.EndToEnd.Tests` (the `-- --filter-method` form of the bp-5-1 run in the ledger; `timeout 1800` each): `HarnessScenarioTests.Attribution`, `MeasurementHarnessAcceptance.a1_each_stages_p50_matches_the_injected_encode_delay_and_decode_time_and_counts_equal_on_time_plus_late`, `HarnessScenarioTests.Offset`, `MeasurementHarnessAcceptance.a3_the_offset_scenario_estimates_minus_1000_seconds_within_its_bound_and_receive_p50_is_near_zero`. Then: `timeout 3600 bash build/check.sh test && rg -n 'Protocol\.Skeleton|Fragmenter|Reassembler|WireFormat0' tests src/Doment.Agent src/Doment.Cli`
Expected: Core.Tests PASS. Attribution and a1 PASS with receive p50 between 9.5 and 12 ms; record both values in the ledger. Offset and a3 are in `build/timing-tests.txt`, so the gated check does not run them: their receive p50 must read between -0.5 and 2 ms (record both values); a failure of any other assertion of those two under machine load is judged by Task 2's timing-list ruling. The whole check PASS, judged on the gated set as Task 2's ledger rulings do (timing-listed tests left out with `DOMENT_CHECK_TIMING_TESTS=skip`; `HarnessScenarioTests.Delivery` re-run alone if it is the only failure); the five tests of ruling item bp-34-1 pass in it. `rg` prints nothing.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Core/Transport/HostTransport.cs tests/Doment.Core.Tests/HostTransportTests.cs
git commit -m "fix(core): stamp sent at the last data shard"
git add src/Doment.Agent src/Doment.Cli src/Doment.Client src/Doment.Simulation tests
git commit -m "test: move the suites to the media format"
```
````

## A29 — Task 39
Reason: Spec section 10 puts congestion skips in captured and makes `lostInNetwork` and `referenceLost` exclusive, `FrameTimeline.Summarize` does neither, tests in four projects pin the five-class sum and the thirteen-field summary, and the task that fixes all of it is too large for Rule S as one unit.
Cost if wrong: Part C reverts as one commit (one statement group in `MediaClient.Result` and about twenty assertion lines); Parts A and B stay valid without it.
### Old
````text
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
````
### New
````text
**Items:** 8

This task is three parts, done in the order A, B, C, with one commit each; the suites a part names pass after its commit. Part A reports the six fields. Part B gives the timeline the arithmetic of spec section 10 without changing any number an existing caller gets. Part C makes the report use it and rewrites every sum that pinned the five classes. Each commit stages only the paths its Step 5 names: `src/Doment.Core/Timing` and `tests/Doment.Client.Tests` hold work of more than one part.

What each delivery number of the report means after Part C (spec section 10, which replaces measurement-harness section 8's five classes; `TimelineSummary` and the JSON carry the same numbers):

- `delivery.captured` = StreamEnd's frames sent + ring drops + encode failures + congestion skips. A congestion skip is a captured frame with its own frame number that the encoder was told to skip.
- `delivery.skipped` = requested less captured when the worker ended `done`, null otherwise, as today. It now holds only the frames the capture never produced; congestion skips are no longer in it (they are in the top-level `congestionSkips`).
- `delivery.dropped` = captured less shown, as today. It is now the sum of seven classes: `delivery.ringDrops` + `delivery.encodeFailed` + top-level `congestionSkips` + `delivery.lostInNetwork` + top-level `referenceLost` + `delivery.decodeFailed` + `delivery.replaced`.
- `delivery.lostInNetwork` = frames sent less the frames handed to the decoder less `referenceLost`: the frames the host sent that never arrived whole. Null without a StreamEnd, as today.
- Top-level `referenceLost` = `ClientTransport.ReferenceLost`: frames that arrived whole and were never handed to the decoder because their reference was lost. Top-level `congestionSkips` = StreamEnd's count. Both stay at the top level after `delivery`, where the ledger ruling put the six fields; neither is copied into `delivery`.
- The per-frame `class` in `frames` is not changed by this task: a frame with a record that was never handed to the decoder still reads `lostInNetwork`, a reference-lost frame included, so at most `lostInNetwork` + `referenceLost` records carry that class. The timeline is not told which frames were reference-lost, and this task does not add that.
- The JSON summary's `incomplete` stays `ClientTransport.LostInNetwork` (the Task 32 ruling) and is not tied to the report's `lostInNetwork`.

#### Part A: The six transport fields

**Files:**
- Modify: `src/Doment.Client/ClientResult.cs` (`ToJson` writes the six fields)
- Modify: `src/Doment.Client/MediaClient.cs` (fills the model's six fields where it builds `HarnessReportModel`; since Task 35 the model is built there, not in `ClientSession.cs`)
- Modify: `src/Doment.Core/Timing/HarnessReport.cs` (`HarnessReportModel` and the report writer gain the six fields)
- Modify: `tests/Doment.Core.Tests/HarnessReportTests.cs`
- Create: `tests/Doment.Client.Tests/RunSummaryTests.cs`
- Modify: `tests/Doment.Client.Tests/measurement-harness.acceptance.cs` (the pinned list of top-level report fields)
- Modify: `tests/Doment.Client.Tests/walking-skeleton.acceptance.cs` (the pinned list of summary fields)
- Modify: `tests/Doment.Client.Tests/ClientSessionTests.cs` (the pinned list of summary fields)
- Modify: `tests/Doment.EndToEnd.Tests/measurement-harness.acceptance.cs` (the pinned list of summary fields; Global Constraints allow this edit for this task)
- Modify: `tests/Doment.EndToEnd.Tests/ClientProcessTests.cs` (the pinned count of summary fields; Global Constraints allow this edit for this task)

**Interfaces:**
- Consumes: `ClientResult` fields (32), `ClientTransport` counters (19), `HostTransport.CongestionSkips` reported in StreamEnd (18)
- Produces: the JSON summary and `doment-harness-report/1` fields (Contracts, `Doment.Client`)

**Evaluation:** files 2 - spec 2 - coupling 1 - risk 1 = 6

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Core.Tests/HarnessReportTests.cs::CarriesTransportCounters` (unit, already written in the worktree): a `HarnessReportModel` with `Transport` `tcp`, `KeyFrames` 2, `RecoveryFrames` 3, `FecRecoveredFrames` 4, `ReferenceLost` 5 and `CongestionSkips` 6 writes `transport`, `keyFrames`, `recoveryFrames`, `fecRecoveredFrames`, `referenceLost` and `congestionSkips` with those values (A27, fields).
- `tests/Doment.Client.Tests/RunSummaryTests.cs::JsonSummaryCarriesTheTransportFields` (unit, already written in the worktree): `ClientResult.ToJson` for a result with the same six values writes today's thirteen fields, then the six in Contracts' order.
- The worktree's `RunSummaryTests.cs` also holds `DeliveryClassesAreExclusive`, which is Part C's. Copy the file whole, as it stands, to `.dforge/sdd/2026-12-06-media-transport/task-39-RunSummaryTests.cs.txt` (never committed). Then remove from the file that method, the `HostAddress` and `ClientAddress` fields and the usings the build then reports as unnecessary. The class keeps `[Collection(ClientGroup.Name)]`.
- The pinned field lists (existing tests, edited in Step 3 item 2) are this part's failing tests: each fails on the worktree today because the six fields are already written.

- [ ] **Step 2: Run test to verify it fails**

Run, after the copy and the removal and before any edit of Step 3 item 2: `timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release`
Expected: FAIL only in tests that pin a field list: the callers of `AssertSchema` in `measurement-harness.acceptance.cs` (the two a2 tests and the a23 start-unavailable test), the callers of `AssertSummary` in `walking-skeleton.acceptance.cs`, and `ClientSessionTests.JsonLine`. Record the failing test names in the ledger.

- [ ] **Step 3: Implement**

1. The six fields on `HarnessReportModel`, its writer and `ClientResult.ToJson`, and `MediaClient.Result` filling the model's six fields, all as already written in the worktree. Nothing else under `src` changes in this part: `FrameTimeline.cs` and `TimelineSummary.cs` are not touched, and `MediaClient.Result` still calls `Summarize(end, requested.Frames)`.
2. The pinned field lists. The six names are `"transport"`, `"keyFrames"`, `"recoveryFrames"`, `"fecRecoveredFrames"`, `"referenceLost"`, `"congestionSkips"`, in that order. Each edit below is the whole change to its test; no test method is renamed.
   - `tests/Doment.Client.Tests/measurement-harness.acceptance.cs`: `TopFields` gains the six names after `"delivery"`.
   - `tests/Doment.Client.Tests/walking-skeleton.acceptance.cs`: `Fields` gains the six names after `"ended"`; in `AssertSummary`, `Assert.Equal(13, root.EnumerateObject().Count());` becomes the same call with `19`, the array of names checked as numbers gains the five numeric ones, and one assertion is added that `transport` is the string `udp` or `tcp`. One comment above `Fields`: the thirteen fields of walking-skeleton A24, then the six the media transport spec adds (section 10).
   - `tests/Doment.Client.Tests/ClientSessionTests.cs::JsonLine`: the expected list of names gains the six after `"ended"` (the comparison is ordered).
   - `tests/Doment.EndToEnd.Tests/measurement-harness.acceptance.cs`: the array `ThirteenFields` is renamed `SummaryFields` (its declaration and its one use in a12) and gains the six names after `"ended"`. One comment above it: the thirteen fields of measurement-harness A12, then the six the media transport spec adds (section 10).
   - `tests/Doment.EndToEnd.Tests/ClientProcessTests.cs::ReportFile`: `Assert.Equal(13, JsonLine(result.Output).EnumerateObject().Count());` becomes the same call with `19`.
3. If another test fails only because it pins the exact set of the summary's or the report's field names, it gains the six names and a ledger line. Any other failure of a test this part did not edit is judged by Task 2's timing-list ruling or goes back to the ruling seat.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 1800 dotnet test --project tests/Doment.Core.Tests -c Release && timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release`; then `timeout 1800 dotnet test --project tests/Doment.EndToEnd.Tests -c Release -- --filter-method "*ReportFile"` and the same command with `--filter-method "*a12_without_report_no_file_is_written*"`; then `dotnet build-server shutdown`.
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Client/ClientResult.cs src/Doment.Client/MediaClient.cs src/Doment.Core/Timing/HarnessReport.cs tests/Doment.Core.Tests/HarnessReportTests.cs tests/Doment.Client.Tests/RunSummaryTests.cs tests/Doment.Client.Tests/measurement-harness.acceptance.cs tests/Doment.Client.Tests/walking-skeleton.acceptance.cs tests/Doment.Client.Tests/ClientSessionTests.cs tests/Doment.EndToEnd.Tests/measurement-harness.acceptance.cs tests/Doment.EndToEnd.Tests/ClientProcessTests.cs
git commit -m "feat(client): report the transport counters"
```

#### Part B: The timeline counts captured and lost as spec section 10 says

**Files:**
- Modify: `src/Doment.Core/Timing/TimelineSummary.cs` (`EndCounts` gains `CongestionSkips`)
- Modify: `src/Doment.Core/Timing/FrameTimeline.cs` (`Summarize` only)
- Modify: `tests/Doment.Core.Tests/FrameTimelineTests.cs`

**Interfaces:**
- Consumes: nothing of Part A
- Produces: `EndCounts.CongestionSkips` and `FrameTimeline.Summarize(EndCounts? end, uint requested, long referenceLost = 0)`, which Part C calls

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 1 = 6

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Core.Tests/FrameTimelineTests.cs::SevenClasses` (unit, a new `[Fact]`): a `FrameTimeline(20, 33)` with frames 0 to 7 arrived and shown as the `end-counts` row of `Delivery` builds them (`Arrive(timeline, f, f * 17)` and `Refresh(timeline, (f * 17) + 10, f, true)`), summarised with `timeline.Summarize(new EndCounts(10, 2, 1, EndReason.Done) { CongestionSkips = 3 }, 20, referenceLost: 1)`, gives `Captured` 16, `Skipped` 4, `Shown` 8, `Dropped` 8, `RingDrops` 2, `EncodeFailed` 1, `LostInNetwork` 1, `DecodeFailed` 0 and `Replaced` 0, and 2 + 1 + 3 + 1 + 1 + 0 + 0 equals `Dropped`; fails today because `EndCounts` has no `CongestionSkips` and `Summarize` takes two arguments. The rows of `Delivery` are not edited: with no skips and no reference-lost count they must give the numbers they give today.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `src/Doment.Core/Timing/TimelineSummary.cs`: `EndCounts` keeps its four positional members and gains one init property, so every existing `new EndCounts(a, b, c, reason)` compiles unchanged and means no skips: `public readonly record struct EndCounts(uint FramesSent, uint RingDrops, uint EncodeFailures, EndReason Reason) { public uint CongestionSkips { get; init; } }` (formatted by CSharpier). `TimelineSummary` gains no member.
2. `src/Doment.Core/Timing/FrameTimeline.cs`, `Summarize` only, three edits and no other: the signature becomes `public TimelineSummary Summarize(EndCounts? end, uint requested, long referenceLost = 0)`; `captured` becomes `end is { } e ? (long)e.FramesSent + e.RingDrops + e.EncodeFailures + e.CongestionSkips : null`; `LostInNetwork` becomes `end is { } sentEnd ? sentEnd.FramesSent - completed - referenceLost : null`. `Skipped`, `Dropped`, every other member and the per-frame `cls` values are not edited, and `LostInNetwork` is not clamped at 0 (a negative value is a counting defect a test should see). One comment at the `LostInNetwork` line says why, with no task or ruling named: a frame that arrived whole and was never handed to the decoder is the transport's `referenceLost`, not a network loss (media transport spec, section 10).
3. No file under `src/Doment.Client` changes in this part, so no report number changes yet.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 1800 dotnet test --project tests/Doment.Core.Tests -c Release && timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release`; then `dotnet build-server shutdown`.
Expected: PASS. The rows of `FrameTimelineTests.Delivery` and `tests/Doment.Core.Tests/measurement-harness.acceptance.cs` pass unedited.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Core/Timing/TimelineSummary.cs src/Doment.Core/Timing/FrameTimeline.cs tests/Doment.Core.Tests/FrameTimelineTests.cs
git commit -m "feat(core): count seven delivery classes"
```

#### Part C: The report's delivery classes are exclusive

**Files:**
- Modify: `src/Doment.Client/MediaClient.cs` (`Result` gives the timeline the congestion skips and the reference-lost count)
- Modify: `tests/Doment.Client.Tests/RunSummaryTests.cs` (`DeliveryClassesAreExclusive` comes back)
- Modify: `tests/Doment.Client.Tests/MediaClientTests.cs`
- Modify: `tests/Doment.Client.Tests/SessionPairTests.cs` (the pinned sum)
- Modify: `tests/Doment.Client.Tests/measurement-harness.acceptance.cs` (the pinned sums)
- Modify: `tests/Doment.EndToEnd.Tests/walking-skeleton.acceptance.cs` (the pinned sums only; Global Constraints allow these edits for this task)
- Modify: `tests/Doment.EndToEnd.Tests/measurement-harness.acceptance.cs` (the pinned sums only)
- Modify: `tests/Doment.EndToEnd.Tests/HarnessScenarioTests.cs` (the pinned sums only)
- Modify: `tests/build/device-identity-sessions.acceptance.sh` (one line of its Python block)

**Interfaces:**
- Consumes: Part B's `EndCounts.CongestionSkips` and `Summarize(end, requested, referenceLost)`; Part A's six fields; `ClientTransport.ReferenceLost` (19)
- Produces: the report's delivery numbers as the list at the top of this task defines them

**Evaluation:** files 2 - spec 1 - coupling 2 - risk 2 = 7

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Client.Tests/MediaClientTests.cs::CarriesTheTransportCounters` (integration, existing, extended): `Scripted.End` becomes `End(uint framesSent = 0, uint congestionSkips = 0)` and writes `framesSent` as the StreamEnd record's frames sent, in place of the first `0` of its `MediaWriter.WriteRecord` call; its two other callers are not edited. This test calls `scripted.End(framesSent: 8, congestionSkips: 4)`, keeps every assertion it has, and adds, with `TimelineSummary delivery = result.Report.Timeline`: `delivery.Captured` is 12; `delivery.LostInNetwork` is 1 (frame 4; frames 5 and 6 are the 2 reference-lost frames); `result.Report.ReferenceLost` is 2 and `result.Report.CongestionSkips` is 4; `delivery.Dropped` equals 12 less `delivery.Shown`; and 4 + 1 + 2 + `delivery.DecodeFailed` + `delivery.Replaced` equals `delivery.Dropped`. `delivery.Skipped` is not asserted (the scripted host's counts do not add up to the 8 frames requested). Fails before Step 3 on `Captured`, which reads 8.
- `tests/Doment.Client.Tests/RunSummaryTests.cs::DeliveryClassesAreExclusive` (integration, over Task 32's media path): copy `.dforge/sdd/2026-12-06-media-transport/task-39-RunSummaryTests.cs.txt` back over the file, which restores the test as it stood (600 frames, 120 fps, 8,000 and 8,000 kbit/s, 5% loss both ways over `SimulatedDatagramNetwork`), then make two edits and no other. The line `Assert.Equal<long?>(result.Incomplete, delivery.LostInNetwork);` becomes two lines, `Assert.Equal<long?>(sent - result.Complete - result.ReferenceLost, delivery.LostInNetwork);` and `Assert.True(delivery.LostInNetwork >= 0, $"lostInNetwork {delivery.LostInNetwork}");`, because the transport's count of frames it declared lost and the report's remainder are different counts (a frame that got no packet at all is in the second only). The comment above the seven-class assertion keeps its first clause, and its second clause becomes "and the frames lost in the network are the frames the host sent less those handed to the decoder and those whose reference was lost". What the test then asserts: captured = the close line's frames + ring drops + encode failures + congestion skips; requested = captured + skipped; captured less shown = `RingDrops` + `EncodeFailed` + `report.CongestionSkips` + `LostInNetwork` + `report.ReferenceLost` + `DecodeFailed` + `Replaced`; `LostInNetwork` = the close line's frames less `result.Complete` less `result.ReferenceLost`, and is not negative; `LostInNetwork` + `ReferenceLost` is above 0; the report's six fields equal the result's and `FecRecoveredFrames` is above 0. Fails before Step 3 by the run's `referenceLost` (21 against 29, 22 against 35, 18 against 27 in three earlier runs).

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release -- --filter-class "*RunSummaryTests"`, then the same command with `--filter-class "*MediaClientTests"`
Expected: `DeliveryClassesAreExclusive` FAILS on the seven-class sum and `CarriesTheTransportCounters` FAILS on `Captured`; the other tests of the two classes pass.

- [ ] **Step 3: Implement**

1. `src/Doment.Client/MediaClient.cs`, `Result` only: it reads `long referenceLost = _transport.ReferenceLost;` once, builds `new EndCounts(_framesSent, _ringDrops, _encodeFailures, reason) { CongestionSkips = _congestionSkips }`, calls `media.Timeline.Summarize(end, requested.Frames, referenceLost)` and sets the model's `ReferenceLost = referenceLost`, so the report's two uses of the count cannot differ. `HarnessReport.Write`, `ClientTransport`, `RecoveryTracker` and `ClientResult`'s `Incomplete` and `Missing` are not touched.
2. The pinned sums. Each edit below is the whole change to its test; no bound is loosened and no test is renamed. Where an edit adds `referenceLost` to a bound, the bound keeps the number it asserts today, because today's `lostInNetwork` holds the reference-lost frames.
   - `tests/Doment.Client.Tests/measurement-harness.acceptance.cs`: in `AssertSums`, the five-term sum gains `+ Long(report, "congestionSkips") + Long(report, "referenceLost")`. In a24, `Assert.True(Count("lostInNetwork") <= Long(delivery, "lostInNetwork"));` becomes `Assert.True(Count("lostInNetwork") <= Long(delivery, "lostInNetwork") + Long(report, "referenceLost"));`; the assertion that frame 12's record reads `lostInNetwork` stays. In `a23_a_decoder_lost_on_every_call_...`, the last assertion becomes `Assert.Equal(result.Report.Timeline.Captured - result.Report.CongestionSkips - result.Report.Timeline.LostInNetwork - result.ReferenceLost, result.Report.Timeline.DecodeFailed);` (the frames handed to the decoder all failed, as today). In `a9_the_client_receives_exactly_one_timing_per_frame_sent_...`, the expression compared with `framesSent` (`captured` less `ringDrops` less `encodeFailed`) also subtracts `Long(report, "congestionSkips")`. `DeliveryFields` is not edited.
   - `tests/Doment.Client.Tests/SessionPairTests.cs`: `AssertAccounted(TimelineSummary timeline)` becomes `AssertAccounted(HarnessReportModel report)` with `TimelineSummary timeline = report.Timeline;` as its first statement, and its five-term sum gains `+ report.CongestionSkips + report.ReferenceLost`; its three callers pass `result.Report`. Its comment becomes "every captured frame is shown or in one of the seven drop classes (media transport spec, section 10), and the stages count the timed shows".
   - `tests/Doment.EndToEnd.Tests/walking-skeleton.acceptance.cs`: `AssertDeliverySums(JsonElement delivery, string closeLine)` becomes `AssertDeliverySums(JsonElement report, string closeLine)` with `JsonElement delivery = report.GetProperty("delivery");` and `long congestionSkips = report.GetProperty("congestionSkips").GetInt64();` (the close line prints no skip count); the `captured` assertion's expected value gains `+ congestionSkips`, and `sum` gains `+ congestionSkips + report.GetProperty("referenceLost").GetInt64()`. Its comment becomes "Media transport spec section 10, replacing measurement-harness A17's five classes: captured is what the agent sent plus what its worker dropped or skipped, and the seven classes sum to dropped." Both callers pass the report: a1 keeps the report in a local (`JsonElement report = ReportOf(run);`, or another free name) and takes `delivery` from it. In a1, after the `lostInNetwork` 0 assertion, add `Assert.Equal(0, report.GetProperty("referenceLost").GetInt64());`. In a3, the `<= 15` assertion's left side becomes `delivery.GetProperty("lostInNetwork").GetInt64() + report.GetProperty("referenceLost").GetInt64()` and its message also prints `referenceLost`.
   - `tests/Doment.EndToEnd.Tests/measurement-harness.acceptance.cs`: `AssertCleanSums(string output, JsonElement delivery)` becomes `AssertCleanSums(string output, JsonElement report)` with `JsonElement delivery = report.GetProperty("delivery");`; the `captured` assertion's expected value gains `+ Long(report, "congestionSkips")`; the five-term sum gains `+ Long(report, "congestionSkips") + Long(report, "referenceLost")`; its third assertion stays. Both a17 tests pass the report (the clean one keeps `ReadReport(output)` in a local and takes `delivery` from it). In the clean a17, after the `lostInNetwork` 0 assertion, add `Assert.Equal(0, Long(report, "referenceLost"));`. In the impaired a17, the `<= 15` assertion's left side becomes `Long(delivery, "lostInNetwork") + Long(report, "referenceLost")` and its message also prints `referenceLost`. In a18, `lost` gains `+ Long(report, "referenceLost")`.
   - `tests/Doment.EndToEnd.Tests/HarnessScenarioTests.cs::Delivery`: `lost` gains `+ report.GetProperty("referenceLost").GetInt64()`, and `Assert.True(frames.LongCount(f => Class(f) == "lostInNetwork") <= Count("lostInNetwork"));` becomes the same call with `Count("lostInNetwork") + report.GetProperty("referenceLost").GetInt64()` on the right.
   - `tests/build/device-identity-sessions.acceptance.sh`: in the Python block, `loss` gains `+ report["referenceLost"]`.
   - Not edited, because their runs have no skip and pass no reference-lost count: the rows of `FrameTimelineTests.Delivery`, `tests/Doment.Core.Tests/measurement-harness.acceptance.cs`, `ClientSessionTests`.
3. Nothing is loosened to meet a failure. If `DeliveryClassesAreExclusive` or `CarriesTheTransportCounters` fails after items 1 and 2 on any assertion this part names, or `LostInNetwork` reads negative in either of them or in `SevenClasses`, the failing values go back to the ruling seat. Any other failure of a test this part did not edit is judged by Task 2's timing-list ruling or goes back to the ruling seat.
4. The commit has a body: the report's `captured` now holds congestion skips, `lostInNetwork` no longer holds reference-lost frames, the seven classes of spec section 10 sum to `dropped`, and measurement-harness A17, A18 and A24 are asserted with the two new classes.
5. Write these ledger lines. `Task 42: note — docs/architecture.md's Measurement harness Delivery paragraph (captured, the five classes) and every sentence that says the summary has thirteen fields are false since Task 39: captured includes congestion skips, dropped frames fall in one of seven classes, and the summary has nineteen fields (spec section 10); the closed register rows for walking-skeleton A24 and measurement-harness A12, A17, A18 and A24 get a superseded note`. `Task 39: Ruling (final review): the per-frame class of a reference-lost frame still reads lostInNetwork, so at most lostInNetwork + referenceLost records carry that class; a per-frame referenceLost class needs a per-frame output from ClientTransport and is the owner's to ask for`. `Task 39: Ruling (final review): the JSON summary's incomplete is the transport's count of frames it declared lost and the report's lostInNetwork is frames sent less frames decoded less referenceLost; they differ for a frame that got no packet, frames drained unsent on a host stop, and a complete frame that left the 64-frame window untaken`. `Task 39: Ruling (final review): delivery.skipped no longer holds congestion skips; a consumer that read skipped as "requested less sent-or-dropped" reads congestionSkips too`. The deferred line "once the report carries fecRecoveredFrames, walking-skeleton a3 and measurement-harness a17 (impaired) can assert it above 0" stays deferred: this task does not add that assertion.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 1800 dotnet test --project tests/Doment.Core.Tests -c Release && timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release`; then `timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release -- --filter-class "*RunSummaryTests"` three times; then `bash -n tests/build/device-identity-sessions.acceptance.sh && timeout 1800 dotnet test --project tests/Doment.EndToEnd.Tests -c Release`; then `dotnet build-server shutdown`.
Expected: PASS. `RunSummaryTests` passes three runs in a row (`DeliveryClassesAreExclusive` failed three of three before item 1). The end-to-end project is judged on the gated set as Task 2's ledger rulings do (`HarnessScenarioTests.Delivery` re-run alone if it is the only failure). Record in the ledger the `lostInNetwork`, `referenceLost` and `congestionSkips` of the three `DeliveryClassesAreExclusive` runs. The shell script itself runs with the integration check, not here. This part changes the report's arithmetic and is scored risk 2: it is reviewed as a risk-2 task before Task 39 closes.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Client/MediaClient.cs tests/Doment.Client.Tests tests/Doment.EndToEnd.Tests tests/build/device-identity-sessions.acceptance.sh
git commit -m "fix(client): make delivery classes exclusive"
```
````

## A30 — Header
Reason: The Global Constraint lets this plan edit existing end-to-end classes only for wire format 0, the release restriction and the usage line, but two of them pin the JSON summary at thirteen fields and three pin the five-class delivery sum, and spec section 10 changes both, so they fail once Task 39 makes the summary and the report meet the spec.
Cost if wrong: None beyond the edits Task 39 lists; the constraint names one more task and two kinds of pinned assertion, and still forbids a new end-to-end test class.
### Old
````text
- New behaviour is tested in-process. This plan adds no test class to `tests/Doment.EndToEnd.Tests`; it edits existing ones only where wire format 0 or the release restriction leaves them (Task 34, Task 40) and where they pin the `connect` usage line (Task 38). Release-build process checks go in `tests/build/media-transport.acceptance.sh` (Task 41).
````
### New
````text
- New behaviour is tested in-process. This plan adds no test class to `tests/Doment.EndToEnd.Tests`; it edits existing ones only where wire format 0 or the release restriction leaves them (Task 34, Task 40), where they pin the `connect` usage line (Task 38) and where they pin the JSON summary's field list or the report's delivery sums, both of which spec section 10 changes (Task 39). Release-build process checks go in `tests/build/media-transport.acceptance.sh` (Task 41).
````
