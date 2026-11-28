# Review record: 2026-11-27-walking-skeleton

Plan: docs/dforge/plans/2026-11-27-walking-skeleton.md
Retained: 2026-11-28

Review depth: full (spec,task-risk:5)
Acceptance QA: complete — 23 pass, 0 fail, 0 flaky, 0 cannot-test, 3 demo
final review lens security — 0 Critical, 1 Important, 0 Minor; fixed 0, rejected 1
final review lens silent-failures — 0 Critical, 2 Important, 0 Minor; fixed 1, rejected 1
final review lens test-quality — 0 Critical, 5 Important, 0 Minor; fixed 5, rejected 0
final review lens code-quality — 0 Critical, 1 Important, 0 Minor; fixed 1, rejected 0; parts lang-bash=1
Test ratio: 7333 test / 3069 code lines (395f340..6af19d1)
Final review: clean (commits 395f340..6af19d1, 1 parked)

## Amendments

## A1 — Header
Reason: both build suites fail once a test project references Doment.Simulation, and no task updates them.
Cost if wrong: a test project could hide a Simulation reference; the DOMENT030 publish guard still blocks shipping one.
### Old
````text
- Task 1 replaces the `Doment.Core.Tests` and `Doment.Bench.Tests` special cases of `repository-build.acceptance.sh`'s "module map" case with one rule: a project under `tests/` without a Module map row is expected `portable`, unless its name is `Doment.Bench.Tests` or `Doment.EndToEnd.Tests` (expected `linux`).
````
### New
````text
- Task 1 replaces the `Doment.Core.Tests` and `Doment.Bench.Tests` special cases of `repository-build.acceptance.sh`'s "module map" case with one rule: a project under `tests/` without a Module map row is expected `portable`, unless its name is `Doment.Bench.Tests` or `Doment.EndToEnd.Tests` (expected `linux`).
- Task 3, whose `Doment.Simulation.Tests` is the first test project to reference `Doment.Simulation`, narrows both suites' Simulation-reach cases to shipped projects: in `repository-build.acceptance.sh` t_A3, the "simulation reaches no other project" loop also skips every project under `tests/` (`[[ $proj == src/Doment.Simulation/* || $proj == tests/* ]] && continue`); in `repository-build-nativeaot.acceptance.sh` t_A3, the "no Doment.Simulation outside the simulation library" loop also skips every short name ending in `.Tests`. Without this both cases fail for the test projects of Tasks 3, 5, 8 and 9. The DOMENT030 publish guard (`build/Doment.Simulation.targets`) is unchanged.
````

## A2 — Task 7
Reason: on ManualClock the worker can outrun the consumer and the ring drops frames, so "all 30 arrive" is flaky, and "Stop() mid-stream" has no clock.
Cost if wrong: a weaker contiguity assertion, which the A13 and host tests cover anyway.
### Old
````text
- `tests/Doment.Worker.Tests/MediaWorkerTests.cs::PublishesRequestedFrames` (unit, `ManualClock`, consumer releasing each lease): 30 frames of 64 x 64 at 60 fps arrive numbered 0 to 29, each `First` and `Last`, each matching `SyntheticPattern` for its number; the ring ends `Done`; fails today because `MediaWorker` does not exist.
- `tests/Doment.Worker.Tests/MediaWorkerTests.cs::RecreatesAfterDeviceLost` (unit): with `LoseDeviceOnceAt = 10` on a 30-frame stream, frame numbers increase across the recreation, every frame matches the pattern for its number, the stream ends `Done`, and `Recreations` is 1 (A13); fails today for the same reason.
- `tests/Doment.Worker.Tests/MediaWorkerTests.cs::EndReasons` (unit, theory): `LoseDeviceAlways` ends `DeviceLost`; `TimeoutOnly` ends `CaptureStalled` (on `SystemClock`, between 1 and 2 s after `Start`); `Stop()` mid-stream ends `Stopped`; `StartUnavailable` makes `Start` return `Unavailable` and publishes nothing; a capture factory returning an `IFrameCapture` stub that does not implement `IPixelReadback` makes `Start` return `Unsupported` (A26); fails today for the same reason.
````
### New
````text
- `tests/Doment.Worker.Tests/MediaWorkerTests.cs::PublishesRequestedFrames` (unit, `ManualClock`, consumer releasing each lease): of a 30-frame stream of 64 x 64 at 60 fps, every taken frame is numbered within 0 to 29, numbers strictly increase, each is `First` and `Last` and matches `SyntheticPattern` for its number, and taken frames plus the ring's `Drops` equal 30 (on `ManualClock` no frame is skipped, but the worker can outrun the consumer, so ring drops are allowed); the ring ends `Done`; fails today because `MediaWorker` does not exist.
- `tests/Doment.Worker.Tests/MediaWorkerTests.cs::RecreatesAfterDeviceLost` (unit): with `LoseDeviceOnceAt = 10` on a 30-frame stream, frame numbers increase across the recreation, every frame matches the pattern for its number, the stream ends `Done`, and `Recreations` is 1 (A13); fails today for the same reason.
- `tests/Doment.Worker.Tests/MediaWorkerTests.cs::EndReasons` (unit, theory): `LoseDeviceAlways` ends `DeviceLost`; `TimeoutOnly` ends `CaptureStalled` (on `SystemClock`, between 1 and 2 s after `Start`); `Stop()` mid-stream (on `SystemClock`, a 600-frame stream at 60 fps stopped 200 ms after `Start`) ends `Stopped`; `StartUnavailable` makes `Start` return `Unavailable` and publishes nothing; a capture factory returning an `IFrameCapture` stub that does not implement `IPixelReadback` makes `Start` return `Unsupported` (A26); fails today for the same reason.
````

## A3 — Task 6
Reason: spec section 3 says every datagram the rule does not drop is delivered; a bounded queue with no stated behaviour when full allows loss nobody scripted.
Cost if wrong: unbounded memory in a test-only type when a reader stalls, bounded by the test's stream length.
### Old
````text
3. `SimulatedDatagramNetwork`: per address a bounded queue under a lock with a wait handle; `Send` looks up the destination, applies the `DropRule` with the per-direction ordinal, copies the bytes into a pooled buffer.
````
### New
````text
3. `SimulatedDatagramNetwork`: per address an unbounded queue under a lock with a wait handle, so a datagram the `DropRule` does not drop is always delivered (spec section 3) and no test sees loss it did not script; `Send` looks up the destination, applies the `DropRule` with the per-direction ordinal, copies the bytes into a pooled buffer; a datagram to an address with no open socket is dropped silently, as UDP does.
````

## A4 — Header
Reason: ConnectCommand prints the Busy reason (A5), but ClientResult carries no reason.
Cost if wrong: one property that is null except on exit 5.
### Old
````text
**`Doment.Client`:** `sealed class ClientSession(IDatagramSocket socket, IPEndPoint host, StreamParameters requested, IFrameSink sink, IMonotonicClock clock, TimeSpan timeout)` with `ClientResult Run(CancellationToken interrupt)` and `long? ReceiveSteadyAllocatedBytes`; `sealed record ClientResult` holding the thirteen fields of spec section 5 and `int ExitCode`, with `string ToJson()` writing one line through `Utf8JsonWriter` (no reflection), fields in the spec's order.
````
### New
````text
**`Doment.Client`:** `sealed class ClientSession(IDatagramSocket socket, IPEndPoint host, StreamParameters requested, IFrameSink sink, IMonotonicClock clock, TimeSpan timeout)` with `ClientResult Run(CancellationToken interrupt)` and `long? ReceiveSteadyAllocatedBytes`; `sealed record ClientResult` holding the thirteen fields of spec section 5, `int ExitCode` and `BusyReason? Busy` (the reason of the Busy that ended the session, null otherwise; `ToJson()` does not write it, and `ConnectCommand` prints it on standard error), with `string ToJson()` writing one line through `Utf8JsonWriter` (no reflection), the thirteen fields in the spec's order.
````

## A5 — Task 12
Reason: A20's "a second client exits 0 with ended true after a Bye" is never run with the real `doment`.
Cost if wrong: about 2 s more end-to-end time.
### Old
````text
- `tests/Doment.EndToEnd.Tests/ClientProcessTests.cs::StreamsOverLoopback` (e2e): `doment connect 127.0.0.1:<p> --frames 120` exits 0 with one JSON line whose `ended` is true, `corrupt` 0 and `complete` equal to the agent's close-line `frames` (A24); fails today because `connect` is a usage error.
````
### New
````text
- `tests/Doment.EndToEnd.Tests/ClientProcessTests.cs::StreamsOverLoopback` (e2e): `doment connect 127.0.0.1:<p> --frames 120` exits 0 with one JSON line whose `ended` is true, `corrupt` 0 and `complete` equal to the agent's close-line `frames` (A24); after that session closes `end bye`, a second `doment connect` against the same agent also exits 0 with `ended` true (A20); fails today because `connect` is a usage error.
````

## A6 — Header
Reason: A9 reassembles every frame length from 1 up, but a StreamParameters-built Reassembler only accepts lengths of the form `w * h * 4`.
Cost if wrong: none at runtime; the client still rejects lengths other than the accepted size.
### Old
````text
  - `sealed class Reassembler(StreamParameters accepted, IFrameSink sink)` with `Rejection Offer(in SkeletonMessage fragment)` (returns `FrameSize` or `FrameNumber`, else `None`), `void End()`, and counters `Complete`, `Incomplete`, `Late`, `Corrupt`, `OutOfOrder`; window 64 frames, rules of spec section 5.
````
### New
````text
  - `sealed class Reassembler(uint frames, int frameBytes, IFrameSink sink)` (the client passes the accepted `Frames` and `FrameBytes`; `frameBytes` is any length from 1 to `MaxFrameBytes`, so A9's test can reassemble lengths that are no `width * height * 4`) with `Rejection Offer(in SkeletonMessage fragment)` (returns `FrameSize` for a frame length other than `frameBytes`, `FrameNumber` for a frame number at or above `frames`, else `None`), `void End()`, and counters `Complete`, `Incomplete`, `Late`, `Corrupt`, `OutOfOrder`; window 64 frames, rules of spec section 5.
````

## A7 — Task 7
Reason: the IPixelReadback decision is made both in MediaWorker.Start (the test) and in InProcessWorkerLink (Step 3.3), and the link calls the factory twice.
Cost if wrong: none; the link's result is the same.
### Old
````text
3. `InProcessWorkerLink`: builds the ring (8 slots of `w * h * 4`) and the worker at `Start`; checks `IPixelReadback` on the first capture before starting the thread.
````
### New
````text
3. `InProcessWorkerLink`: builds the ring (8 slots of `w * h * 4`) and the worker at `Start` and returns `MediaWorker.Start()`'s status, with no capability check of its own. `MediaWorker.Start` creates the first capture from the factory; when it does not implement `IPixelReadback` it disposes it and returns `Unsupported`; otherwise it returns the capture's `Start` status and starts its thread only on `Ok`.
````

## A8 — Task 9
Reason: A26 requires the client to end with ended true in each mid-stream case, but no test sends capture-stalled to a client.
Cost if wrong: about 1.5 s of test time.
### Old
````text
- `tests/Doment.Client.Tests/SessionPairTests.cs::ScriptedDrops` (integration, theory): first two Hellos dropped — the session completes with `ended` true; first Bye dropped — the host closes `end bye`; every second Keepalive dropped over a 10-second stream — `ended` true and no `client-lost` (A4); ring drops reach the client: `tests/Doment.Client.Tests/SlowLink.cs`, an `IMediaLink` wrapping `InProcessWorkerLink` that sleeps 50 ms before each `Take`, on a 60-frame stream at 60 fps gives `ringDrops` ≥ 1 in the client's result (A14); a screen with `StartUnavailable` gives the client `ExitCode` 5; a screen with `LoseDeviceAlways` gives the client `ended` true and the host's log a `worker device-lost` line (A26); fails today for the same reason.
````
### New
````text
- `tests/Doment.Client.Tests/SessionPairTests.cs::ScriptedDrops` (integration, theory): first two Hellos dropped — the session completes with `ended` true; first Bye dropped — the host closes `end bye`; every second Keepalive dropped over a 10-second stream — `ended` true and no `client-lost` (A4); ring drops reach the client: `tests/Doment.Client.Tests/SlowLink.cs`, an `IMediaLink` wrapping `InProcessWorkerLink` that sleeps 50 ms before each `Take`, on a 60-frame stream at 60 fps gives `ringDrops` ≥ 1 in the client's result (A14); a screen with `StartUnavailable` gives the client `ExitCode` 5; a screen with `LoseDeviceAlways` gives the client `ended` true and the host's log a `worker device-lost` line; a screen with `TimeoutOnly` gives the client `ended` true and the host's log a `worker capture-stalled` line (A26); fails today for the same reason.
````

## A9 — Task 10
Reason: nativeaot t_A28 notes any linux project other than Agent, Bench and Bench.Tests, so raising only the count still fails once EndToEnd.Tests joins projects_all.
Cost if wrong: none.
### Old
````text
- Modify: `doment.slnx`, `build/Doment.Platform.targets` (`Doment.EndToEnd.Tests` in the `linux` list), `tests/build/repository-build.acceptance.sh` (linux-project assertion `Doment.Agent Doment.Bench Doment.Bench.Tests Doment.EndToEnd.Tests`), `tests/build/repository-build-nativeaot.acceptance.sh` (linux count 3 to 4)
````
### New
````text
- Modify: `doment.slnx`, `build/Doment.Platform.targets` (`Doment.EndToEnd.Tests` in the `linux` list), `tests/build/repository-build.acceptance.sh` (linux-project assertion `Doment.Agent Doment.Bench Doment.Bench.Tests Doment.EndToEnd.Tests`, and the A28 case's description in the case list), `tests/build/repository-build-nativeaot.acceptance.sh` (in t_A28: the linux count 3 to 4 and its message, and `EndToEnd.Tests` added beside `Agent`, `Bench` and `Bench.Tests` among the names exempt from the `Doment.$p is linux` note)
````

## A10 — Task 11
Reason: spec section 8 makes a simulation build's usage line list the command, but Step 3.1 sends other usage errors to the release line.
Cost if wrong: one more branch in Program.cs; release builds unchanged (A16).
### Old
````text
1. `Program.cs`: under `#if DOMENT_SIMULATION`, `listen` goes to `ListenCommand.Run`, `--help` prints the simulation usage line of Contracts; everything else stays `StandardOptions.Run`. Without the symbol the file is today's one line in effect.
````
### New
````text
1. `Program.cs`: under `#if DOMENT_SIMULATION`, `listen` goes to `ListenCommand.Run`, `--version` goes to `StandardOptions.Run`, `--help` prints the simulation usage line of Contracts on standard output with exit 0, and any other argument list prints that line on standard error with exit 2 (spec section 8: in a simulation build the usage line lists the command); `UsageAndBindErrors` also runs `doment-agent bogus` and expects that line and exit 2. Without the symbol the file is today's one line in effect.
````

## A11 — Task 12
Reason: same as A10 for `doment`; "else unchanged" leaves the release usage line on simulation-build usage errors.
Cost if wrong: one more branch in Program.cs; release builds unchanged (A16).
### Old
````text
1. `Program.cs`: under `#if DOMENT_SIMULATION`, `connect` goes to `ConnectCommand.Run`, `--help` prints the simulation usage line; else unchanged.
````
### New
````text
1. `Program.cs`: under `#if DOMENT_SIMULATION`, `connect` goes to `ConnectCommand.Run`, `--version` goes to `StandardOptions.Run`, `--help` prints the simulation usage line on standard output with exit 0, and any other argument list prints it on standard error with exit 2 (spec section 8; the same dispatch as Task 11's agent); without the symbol, unchanged.
````

## A12 — Task 6
Reason: Step 3.2 says `TryReceive` returns false on `SocketError.ConnectionReset`, but spec section 3 and the Contracts say receive treats it as no datagram and keeps receiving. Step 3.2 also gives `Send` no error rule, and fix round 1 settled that rule.
Cost if wrong: none on Linux. On Windows, a receive after an ICMP port-unreachable waits out its timeout rather than returning early, which is the same "no datagram" outcome for the caller.
### Old
````text
2. `UdpDatagramSocket` over `System.Net.Sockets.Socket` (`AddressFamily.InterNetwork`, `SocketType.Dgram`): `Send` uses `SendTo(ReadOnlySpan<byte>, SocketFlags.None, SocketAddress)`; `TryReceive` uses `Poll` with the timeout and `ReceiveFrom(Span<byte>, SocketFlags.None, SocketAddress)`, returns false on timeout, on `ObjectDisposedException` and on `SocketError.ConnectionReset` (then keeps no state), per spec section 3.
````
### New
````text
2. `UdpDatagramSocket` over `System.Net.Sockets.Socket` (`AddressFamily.InterNetwork`, `SocketType.Dgram`): `Send` uses `SendTo(ReadOnlySpan<byte>, SocketFlags.None, SocketAddress)` and treats `ObjectDisposedException` and the transient loss codes (`NoBufferSpaceAvailable`, `WouldBlock`, `HostUnreachable`, `NetworkUnreachable`, `NetworkDown`, `ConnectionRefused`, `ConnectionReset`, `MessageSize`) as a lost datagram, while a failed first-send bind and any other `SocketException` propagate; `TryReceive` uses `Poll` with the timeout and `ReceiveFrom(Span<byte>, SocketFlags.None, SocketAddress)`, returns false on timeout and on `ObjectDisposedException`, and on `SocketError.ConnectionReset` (and `MessageSize`) treats it as no datagram and keeps receiving until the deadline (then keeps no state), per spec section 3.
````
