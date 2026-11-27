# Walking skeleton Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: dforge:executing-plans. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** `doment-agent listen` and `doment connect`, in simulation builds only, carry a synthetic frame stream over UDP through the network test bench: a simulated capture behind `IFrameCapture`, an in-process media ring, the host's endpoint, wire format version 0, the client's reassembly and a byte-for-byte verifying sink.

**Architecture:** Layered per the Module map (spec decision 6). `Doment.Protocol` holds the version 0 wire format; `Doment.Core` the capture seam, the clock, the datagram socket, the fragmenter and the reassembler; `Doment.Simulation` the simulated screen, capture, pattern, sink and datagram network; `Doment.Worker` the media ring, the media worker and `IMediaLink`; `Doment.Host` and `Doment.Client` the two session state machines. `Doment.Agent` and `Doment.Cli` only wire them up under `DOMENT_SIMULATION`.

**Tech Stack:** C# on .NET 10 (SDK 10.0.404), `System.Net.Sockets` with `SocketAddress` overloads, `System.Buffers.Binary.BinaryPrimitives`, `System.Text.Json.Utf8JsonWriter`, `PosixSignalRegistration`, xUnit v3 on Microsoft Testing Platform, bash, the network test bench (`tools/Doment.Bench`).

**Spec:** docs/dforge/specs/2026-11-27-walking-skeleton-design.md

**Execution:** inline — `claude --model opus --effort high` — the highest task total is 8 (Tasks 5 to 9, risk 3), and the floor row for 6 to 8 is opus/high

**Parallelism:** sequential — inline execution

**Task check:** none — full suite every 3 tasks

**Integration check:** `bash build/check.sh && bash build/ci.sh acceptance`

**CI:** `.github/workflows/ci.yml` — platforms: self-hosted doment-linux — local: `bash build/ci.sh check`; `bash build/ci.sh acceptance` — uncovered: none

**Worktree setup:** `bash tools/framework.sh sync && dotnet tool restore`

**Plan review:** 2026-11-27 — dforge:judge-opus — executability 16 / coherence 17 / coverage 16 / assumptions 16 (round 2)

## Global Constraints

- Every project targets `net10.0`, inherits `build/Doment.Conventions.props` (warnings as errors, `latest-recommended` analysis, code style in the build), and passes the CSharpier 1.2.6 format check every build runs (`dotnet csharpier format <files>` before committing).
- No project gains a `ProjectReference` the Module map does not list (spec section 3); test projects reference only what they test plus `Doment.Simulation`, `Doment.Protocol` and, for `Doment.Client.Tests`, `Doment.Host` and `Doment.Worker`; `Doment.EndToEnd.Tests` references `src/Doment.Core` (from Task 11) and `tools/Doment.Bench` (from Task 13). No new package; no new row in `docs/third-party-exceptions.md`. Test projects copy `tests/Doment.Core.Tests/Doment.Core.Tests.csproj` (xUnit v3 at `$(XunitV3Version)`, `Microsoft.Testing.Extensions.TrxReport` at `$(TestingPlatformVersion)`).
- `Doment.Protocol` is safe code: no `unsafe`, no native calls, no `Unsafe` or `MemoryMarshal`; fields are read and written with `BinaryPrimitives` over spans. The parser never throws on input (spec section 4).
- Portable projects call no operating-system-specific API (DOMENT033, CA1416). Only `Doment.Agent` and `Doment.EndToEnd.Tests` may use `PosixSignalRegistration` for SIGTERM or POSIX-only behaviour; `Doment.Cli` handles SIGINT through `Console.CancelKeyPress`.
- Frame path: dedicated threads owned by the caller, no `async`, no thread-pool work, no allocation at steady state (seam rule 3; A12, A17).
- `listen` and `connect` exist only under `#if DOMENT_SIMULATION`; a release build's usage line and exit 2 stay as `src/Doment.Core/StandardOptions.cs` has them (spec decision 3).
- Every interval in `HostEndpoint` and `ClientSession` is measured on the injected `IMonotonicClock`; their tests use `SystemClock`. `ManualClock` is used only with one waiting thread (spec section 3, "Clocks").
- Every test, build and network command run during execution has an explicit timeout. Timed tests (A4, A6, A11, A20, A25) never run in parallel with another test of their project: each project holding one puts all its tests in one xUnit collection with `DisableParallelization = true`.
- A task that adds a test project registers it in the same task: `doment.slnx` (`/tests/` folder), and the pinned project set of the build suites (Contracts, "Project registration").
- Every text file LF; bash scripts start `#!/usr/bin/env bash` and `set -uo pipefail`, as `tools/bench.sh` does.

## Contracts

**Wire format:** spec section 4 verbatim — header, the seven types and their totals, the bounds (frames 1 to 100,000; frames per second 10 to 120; width and height 1 to 256; frame bytes `w * h * 4`; payload at most 1,180; datagram at most 1,200), fragment `i` covering `[i * 1180, min(L, (i + 1) * 1180))`, and the fifteen rejection identifiers in its table, spelled exactly as there.

**`Doment.Protocol`** (namespace `Doment.Protocol.Skeleton`, public):

- `enum MessageType : byte { Hello = 1, Accept, Busy, Fragment, End, Bye, Keepalive }`; `enum BusyReason : byte { Busy = 1, OutOfRange, CaptureUnavailable }`; `enum EndReason : byte { Done = 1, Stopped, DeviceLost, CaptureStalled }` with `static string Identifier(this EndReason r)` returning `done`, `stopped`, `device-lost`, `capture-stalled`.
- `readonly record struct StreamParameters(uint Frames, ushort FramesPerSecond, ushort Width, ushort Height)` with `bool InBounds` and `int FrameBytes` (`Width * Height * 4`).
- `static class SkeletonLimits` with `HeaderBytes = 8`, `FragmentHeaderBytes = 20`, `MaxPayload = 1180`, `MaxDatagram = 1200`, `MaxFrames = 100000`, `MinFramesPerSecond = 10`, `MaxFramesPerSecond = 120`, `MaxSide = 256`, `MaxFrameBytes = 262144`.
- `enum Rejection { None, Short, Magic, Version, Type, Length, AcceptBounds, BusyReason, EndReason, FragmentLength, FragmentCount, FragmentIndex, FragmentPayload, FrameSize, FrameNumber, AcceptMismatch }` and `static string Identifier(this Rejection r)` returning the spec's identifier (`short`, `magic`, ..., `accept-mismatch`).
- `readonly ref struct SkeletonMessage` with `Type`, `Session`, `Parameters`, `Busy`, `FrameNumber`, `FrameLength`, `FragmentIndex`, `FragmentCount`, `Payload` (`ReadOnlySpan<byte>`), `FramesSent`, `RingDrops`, `End`.
- `static class SkeletonParser { static Rejection Parse(ReadOnlySpan<byte> datagram, out SkeletonMessage message); }` — `None` means parsed; a well-formed Hello parses whatever its field values.
- `static class SkeletonWriter` with `WriteHello`, `WriteAccept` (`Span<byte>`, `uint session`, `StreamParameters`), `WriteBusy(span, session, BusyReason)`, `WriteFragment(span, session, uint frameNumber, uint frameLength, ushort index, ushort count, ReadOnlySpan<byte> payload)`, `WriteEnd(span, session, uint framesSent, uint ringDrops, EndReason)`, `WriteBye(span, session)`, `WriteKeepalive(span, session)`; each returns the bytes written.

**`Doment.Core`** (public):

- Namespace `Doment.Core.Seams`: `IFrameCapture`, `IPixelReadback`, `CaptureStatus`, `CaptureFormat`, `CaptureCapabilities`, `CapturedFrame`, `IFrameSurface`, `IMonotonicClock`, exactly as spec section 6's code block.
- `sealed class SystemClock : IMonotonicClock` with `static SystemClock Instance`; `Frequency` is `Stopwatch.Frequency`.
- Namespace `Doment.Core.Transport`:
  - `interface IDatagramSocket : IDisposable { SocketAddress LocalAddress { get; } void Send(ReadOnlySpan<byte> datagram, SocketAddress to); bool TryReceive(Span<byte> buffer, SocketAddress from, TimeSpan timeout, out int length); }` — `TryReceive` returns false on timeout or after `Dispose`, never throws for those.
  - `sealed class UdpDatagramSocket : IDatagramSocket` with `static UdpDatagramSocket Open(IPEndPoint? bind)` (`null`: unbound until the first send); receive treats `SocketError.ConnectionReset` as no datagram (spec section 3).
  - `interface IFrameSink { bool Frame(uint frameNumber, ReadOnlySpan<byte> bytes); }` — false means the frame is corrupt.
  - `static class Fragmenter { static int Count(int frameLength); static int Write(Span<byte> datagram, uint session, uint frameNumber, ReadOnlySpan<byte> frame, int index); }`.
  - `sealed class Reassembler(StreamParameters accepted, IFrameSink sink)` with `Rejection Offer(in SkeletonMessage fragment)` (returns `FrameSize` or `FrameNumber`, else `None`), `void End()`, and counters `Complete`, `Incomplete`, `Late`, `Corrupt`, `OutOfOrder`; window 64 frames, rules of spec section 5.

**`Doment.Simulation`** (public):

- `sealed class ManualClock : IMonotonicClock` (`Frequency` 1,000,000; `WaitUntil` sets `Now` to the target at once unless `stop` is cancelled).
- `sealed record ScreenFaults(long? LoseDeviceOnceAt = null, bool LoseDeviceAlways = false, bool StartUnavailable = false, bool TimeoutOnly = false)`.
- `sealed class SimulatedScreen(IMonotonicClock clock, ScreenFaults? faults = null)`; `sealed class SimulatedCapture(SimulatedScreen screen) : IFrameCapture, IPixelReadback`, capabilities 256 x 256 at 120.
- `static class SyntheticPattern { static void Fill(long sequence, int width, int height, Span<byte> destination); static bool Verify(long sequence, int width, int height, ReadOnlySpan<byte> bytes); }`.
- `sealed class VerifyingSink(StreamParameters accepted) : IFrameSink`.
- `sealed class SimulatedDatagramNetwork` with `IDatagramSocket Open(IPEndPoint address)` and `void Drop(IPEndPoint from, IPEndPoint to, DropRule rule)`, `delegate bool DropRule(ReadOnlySpan<byte> datagram, long ordinal)` (ordinal counts datagrams in that direction from 0); every other datagram is delivered at once and in order.

**`Doment.Worker`** (public):

- `sealed class MediaRing(int slots, int slotBytes)`: producer `bool TryAcquire(out RingSlot slot)` (false counts a drop), `void Publish(in RingSlot slot, uint frameNumber, int length, bool first, bool last)`, `void Complete(EndReason reason)`; consumer `RingTake Take(TimeSpan timeout, CancellationToken stop, out RingLease lease)`, `void Release(in RingLease lease)`; `long Drops`; `EndReason? Ended`. `enum RingTake { Lease, Timeout, End, Stopped }`; `RingLease` exposes `FrameNumber`, `First`, `Last`, `Bytes` (`ReadOnlySpan<byte>`).
- `interface IMediaLink : IDisposable { CaptureStatus Start(CaptureFormat format, uint frames); RingTake Take(TimeSpan timeout, CancellationToken stop, out RingLease lease); void Release(in RingLease lease); EndReason? EndReason { get; } void Stop(); long RingDrops { get; } int Recreations { get; } }`.
- `sealed class MediaWorker(Func<IFrameCapture> captures, MediaRing ring, CaptureFormat format, uint frames)` with `CaptureStatus Start()`, `void Stop()`, `int Recreations`, `long? SteadyAllocatedBytes`.
- `sealed class InProcessWorkerLink(Func<IFrameCapture> captures) : IMediaLink`, 8 slots of the format's frame size.

**`Doment.Host`:** `sealed class HostEndpoint(IDatagramSocket socket, Func<IMediaLink> links, IMonotonicClock clock, TextWriter log)` with `void Run(CancellationToken stop)` (returns after the stop's End is sent and the socket closed) and `long? SenderSteadyAllocatedBytes`. Log lines exactly as spec section 5 (`listening` is printed by the agent, not by `HostEndpoint`).

**`Doment.Client`:** `sealed class ClientSession(IDatagramSocket socket, IPEndPoint host, StreamParameters requested, IFrameSink sink, IMonotonicClock clock, TimeSpan timeout)` with `ClientResult Run(CancellationToken interrupt)` and `long? ReceiveSteadyAllocatedBytes`; `sealed record ClientResult` holding the thirteen fields of spec section 5 and `int ExitCode`, with `string ToJson()` writing one line through `Utf8JsonWriter` (no reflection), fields in the spec's order.

**`SteadyAllocatedBytes` properties:** the owning thread reads its own `GC.GetAllocatedBytesForCurrentThread()` when it has handled its 100th and its 1,100th frame of a stream (a count of frames that thread published, sent or completed, not a frame number) and stores the difference; null until then (A17). `IMediaLink.EndReason` is null until `Take` has returned `End`.

**Commands** (simulation builds; spec section 5):

- `doment-agent listen --port <0-65535> [--bind <ipv4>]`; prints `listening <addr>:<port>` (the bound port) on standard error; exit 0 after SIGINT or SIGTERM, 1 bind failure, 2 usage. Simulation usage line: `usage: doment-agent [--version | --help] | listen --port <n> [--bind <ipv4>]`.
- `doment connect <ipv4>:<port> --frames <n> [--fps <n>] [--size <w>x<h>] [--timeout <s>]`; JSON line on standard output on every exit but 2; exit codes 2, 4, 5, 3, 1, 0 in that order. Simulation usage line: `usage: doment [--version | --help] | connect <ipv4>:<port> --frames <n> [--fps <n>] [--size <w>x<h>] [--timeout <s>]`.
- `bash tools/simulation.sh build` (spec section 8): runs `timeout 600 dotnet build <project> -c Debug -p:DomentSimulation=true -o <root>/artifacts/simulation/bin -nologo -v q` for `src/Doment.Agent/Doment.Agent.csproj` then `src/Doment.Cli/Doment.Cli.csproj`, build output to standard error; prints the absolute `artifacts/simulation/bin` path as its only standard output line; exit 0, 1 build failed, 2 usage (`usage: tools/simulation.sh build` on standard error).

**Project registration** (each task that adds a test project does all of it for that project):

- `doment.slnx`: a `<Project Path="tests/<name>/<name>.csproj" />` line in `/tests/`, sorted.
- `tests/build/repository-build.acceptance.sh`: a row in `A3_ROWS` (`tests/<name>/<name>.csproj|<direct references, space separated, sorted as the existing rows>`); the name in `A19_NAMES`; for a portable project, its name in the portable-step list (the `for p in Doment.Protocol ... Doment.Core.Tests` loop).
- `tests/build/repository-build-nativeaot.acceptance.sh`: the short name in `projects_all` and `proj_path`'s `tests/` case; its `want` entry in t_A3; the project count in "solution lists the ... projects" and its `eq` count; for a portable project, its name in the portable case list and the `count_is` total raised by 2.
- Task 1 replaces the `Doment.Core.Tests` and `Doment.Bench.Tests` special cases of `repository-build.acceptance.sh`'s "module map" case with one rule: a project under `tests/` without a Module map row is expected `portable`, unless its name is `Doment.Bench.Tests` or `Doment.EndToEnd.Tests` (expected `linux`).

## Assumptions (evidence)

- A Debug `DomentSimulation=true` build of `doment-agent`, built with `-o <dir>` and started by the bench as a node from `PATH`, runs: `dotnet build src/Doment.Agent/Doment.Agent.csproj -c Debug -p:DomentSimulation=true -o <dir>` (0 warnings, 24 s) and a scenario `["doment-agent","--version"]`, 2026-11-27, printed `doment-agent 0.1.0+7a9df2d...`, bench exit 0.
- The bench delivers back-to-back 1,200-byte datagrams without local loss at the clean scenario's rate: `probe send --count 4200 --size 1200 --interval-us 0` on one clean network, 2026-11-27, 4,200 of 4,200 delivered, `rcvbufErrors` and `tunTxDropped` 0 on both nodes.
- A node's log file exists before its command runs, so a client node can poll `../agent.log`: `tools/Doment.Bench/Nodes.cs:214-218` (checked by the Fable spec review, round 2).
- A test module with zero tests fails `dotnet test` under Microsoft Testing Platform (exit code 8), so every task that creates a test project gives it its tests in the same task: inference from Microsoft Testing Platform's documented exit codes; no task creates an empty project.
- `Socket.SendTo(ReadOnlySpan<byte>, SocketFlags, SocketAddress)` and `Socket.ReceiveFrom(Span<byte>, SocketFlags, SocketAddress)` do not allocate per call: unverified — Task 6 verifies it with an allocation test on loopback, and A17 (Tasks 8 and 9) rests on it.
- A Debug simulation build run by `tools/simulation.sh` from inside `dotnet test --solution` (Release) does not disturb the Release outputs: inference from Debug and Release using separate `bin/` and `obj/` subdirectories; Task 10's Step 4 Integration check shows it.
- `PosixSignalRegistration.Create(PosixSignal.SIGTERM, ...)` with `context.Cancel = true` lets the agent run its shutdown and exit 0: documentation, https://learn.microsoft.com/dotnet/api/system.runtime.interopservices.posixsignalregistration ; Task 11's A20 test checks it.
- `tests/Doment.Bench.Tests/BenchRun.cs` and `BenchProcess.cs` use no `Doment.Bench` internal type, so linking them into `Doment.EndToEnd.Tests` needs no `InternalsVisibleTo`: checked by the plan review, round 2, 2026-11-27 (`tools/Doment.Bench/Doment.Bench.csproj:10` names only `Doment.Bench.Tests`).
- Register row 1 keeps A22 in its Acceptance cell although no task covers it, so finishing marks the row `verify` for the owner's CI check instead of `done`.

- A22 (CI `check` success on both `doment-linux` machines, and the `acceptance` job) needs a push, which an auto run never performs (auto-run.md, "Never performed in an auto run"); no task covers it, and finishing lists it among the spec's `demo` statements for the owner after the merge.
- The executing skill runs the full suite every 3 tasks (the Task check line); Tasks 10, 13 and 15 also name it in Step 4 because their own checks need it there.

## Task index

1. Wire format version 0
2. Fragmenter and reassembler
3. Clocks and synthetic pattern
4. Capture seam and simulated capture
5. Media ring
6. Datagram sockets
7. Media worker and in-process link
8. Host endpoint
9. Client session
10. Simulation build and end-to-end project
11. Agent listen command
12. Client connect command
13. Bench scenarios
14. Release check and build suite
15. Architecture record and test time

---

### Task 1: Wire format version 0

**Files:**
- Create: `src/Doment.Protocol/Skeleton/Messages.cs`, `src/Doment.Protocol/Skeleton/SkeletonParser.cs`, `src/Doment.Protocol/Skeleton/SkeletonWriter.cs`
- Create: `tests/Doment.Protocol.Tests/Doment.Protocol.Tests.csproj`, `tests/Doment.Protocol.Tests/ParserTests.cs`, `tests/Doment.Protocol.Tests/WriterTests.cs`
- Modify: `doment.slnx`, `tests/build/repository-build.acceptance.sh`, `tests/build/repository-build-nativeaot.acceptance.sh`

**Interfaces:**
- Consumes: none
- Produces: Contracts "Wire format" and "`Doment.Protocol`"; "Project registration" (the generalized test-project rule)

**Items:** 1

**Depends on:** none

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 2 = 7

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Protocol.Tests/WriterTests.cs::EachMessageRoundTrips` (unit): for each of the seven types, writing it with fixed values and parsing the bytes returns `Rejection.None` and the same type, session and fields; the written lengths are 18, 18, 9, 20 + payload, 17, 8, 8; fails today because `SkeletonWriter` does not exist.
- `tests/Doment.Protocol.Tests/WriterTests.cs::FieldsAreBigEndian` (unit): `WriteHello(span, 0x01020304, new(5, 60, 64, 64))` produces exactly `44 4D 00 01 01 02 03 04 00 00 00 05 00 3C 00 40 00 40`; fails today for the same reason.
- `tests/Doment.Protocol.Tests/ParserTests.cs::EachRejectionHasItsIdentifier` (unit, theory with one row per parser case of spec section 4's table): `short` (7 bytes), `magic`, `version` (1), `type` (8), `length` (a Bye of 9 bytes, a Fragment of 19 bytes, a datagram of 1,201 bytes), `accept-bounds` (Accept with fps 121), `busy-reason` (4), `end-reason` (0 and 5), `fragment-length` (0 and 262,145), `fragment-count` (length 2,361 with count 2), `fragment-index` (index equal to count), `fragment-payload` (a last fragment one byte short); each returns that `Rejection` and `Identifier()` returns the spelling of the table; fails today because the parser does not exist.
- `tests/Doment.Protocol.Tests/ParserTests.cs::HelloOutOfBoundsStillParses` (unit): a Hello with fps 121, size 257 x 1 or frames 0 returns `Rejection.None` and `Parameters.InBounds` false; fails today for the same reason.
- `tests/Doment.Protocol.Tests/ParserTests.cs::RandomBytesNeverThrow` (unit): 100,000 datagrams from a fixed-seed `Random(20261127)`, lengths 0 to 1,300, some prefixed with the valid magic and version, each return without an exception (A8's last clause); fails today for the same reason.
- `tests/Doment.Protocol.Tests/ParserTests.cs::ClientOnlyIdentifiersAreSpelled` (unit): `FrameSize`, `FrameNumber` and `AcceptMismatch` give `frame-size`, `frame-number`, `accept-mismatch`; fails today because `Rejection` does not exist.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Protocol.Tests -c Release`
Expected: FAIL to build (types not defined).

- [ ] **Step 3: Implement**

1. `Messages.cs`: the enums, `StreamParameters`, `SkeletonLimits`, `Rejection` and `Identifier`, `SkeletonMessage` (Contracts).
2. `SkeletonParser.Parse`: check in this order — length below 8 (`Short`), magic, version, type, then a datagram above 1,200 bytes or a Fragment below 20 bytes (`Length`), then per type the exact total (`Length`), the Accept bounds, the Busy and End reasons, and for a Fragment the frame length, count, index and payload length, per spec section 4. Read every field with `BinaryPrimitives.Read*BigEndian` over the span; no exceptions for any input.
3. `SkeletonWriter`: write each message big-endian and return its length; a span too short is the caller's bug (`ArgumentException`).
4. The test project copies `Doment.Core.Tests.csproj` with a reference to `src/Doment.Protocol`; register it (Contracts "Project registration"), and in `repository-build.acceptance.sh` replace the two `tests/` special cases of the "module map" case with the general rule there.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 600 dotnet test --project tests/Doment.Protocol.Tests -c Release` then `timeout 900 bash build/check.sh build portable`
Expected: PASS; `check: 2 steps run, 0 failed`.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Protocol tests/Doment.Protocol.Tests doment.slnx tests/build/repository-build.acceptance.sh tests/build/repository-build-nativeaot.acceptance.sh
git commit -m "feat(protocol): add skeleton wire format v0"
```

### Task 2: Fragmenter and reassembler

**Files:**
- Create: `src/Doment.Core/Transport/IFrameSink.cs`, `src/Doment.Core/Transport/Fragmenter.cs`, `src/Doment.Core/Transport/Reassembler.cs`
- Create: `tests/Doment.Core.Tests/FragmenterTests.cs`, `tests/Doment.Core.Tests/ReassemblerTests.cs`

**Interfaces:**
- Consumes: Contracts "`Doment.Protocol`"
- Produces: Contracts "`Doment.Core`" — `IFrameSink`, `Fragmenter`, `Reassembler`

**Items:** 1

**Depends on:** Task 1

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 1 = 6

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Core.Tests/FragmenterTests.cs::EveryLengthRoundTrips` (unit): for lengths 1, 2, 1,179, 1,180, 1,181, 2,359, 2,360, 2,361, every multiple of 1,180 up to the maximum and its neighbours, 16,384 and 262,144, `Count` equals `ceil(L / 1180)`, each written datagram is at most 1,200 bytes and parses with `Rejection.None`, and a `Reassembler` fed them gives the sink the original bytes once (A9); fails today because `Fragmenter` does not exist.
- `tests/Doment.Core.Tests/ReassemblerTests.cs::OrderAndDuplicatesDoNotMatter` (unit): the 14 fragments of a 64 x 64 frame fed reversed and with every fragment twice complete it exactly once (`Complete` 1, sink called once); fails today because `Reassembler` does not exist.
- `tests/Doment.Core.Tests/ReassemblerTests.cs::Rules` (unit, theory): a frame missing one fragment counts `Incomplete` 1 when a fragment of frame +64 arrives, and also when `End()` is called; a fragment of that closed frame afterwards counts `Late` 1 and changes no other counter; a fragment of a frame already delivered counts `Late`; a fragment of a frame 64 or more behind the newest, never seen before, counts `Late` and opens nothing; frame 5 completed after frame 6 counts `OutOfOrder` 1 and still reaches the sink; a fragment with frame number equal to the accepted `Frames` returns `Rejection.FrameNumber`; one with a frame length other than `FrameBytes` returns `Rejection.FrameSize`; a sink returning false counts `Corrupt` 1 (A10); fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `IFrameSink` and `Fragmenter` per Contracts; `Fragmenter.Write` calls `SkeletonWriter.WriteFragment` with the slice spec section 4 assigns to the index.
2. `Reassembler`: a fixed pool of 64 frame buffers of `FrameBytes` each, allocated in the constructor; per in-flight frame a received-fragment bitmap; the newest frame number seen; the rules of spec section 5 ("Its receive thread reassembles ..."), in the order the tests name. It takes only parsed fragments; no allocation per fragment.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 600 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Core/Transport tests/Doment.Core.Tests
git commit -m "feat(core): add frame fragmenter and reassembler"
```

### Task 3: Clocks and synthetic pattern

**Files:**
- Create: `src/Doment.Core/Seams/IMonotonicClock.cs`, `src/Doment.Core/SystemClock.cs`
- Create: `src/Doment.Simulation/ManualClock.cs`, `src/Doment.Simulation/SyntheticPattern.cs`, `src/Doment.Simulation/VerifyingSink.cs`
- Create: `tests/Doment.Simulation.Tests/Doment.Simulation.Tests.csproj`, `tests/Doment.Simulation.Tests/ClockTests.cs`, `tests/Doment.Simulation.Tests/PatternTests.cs`
- Modify: `doment.slnx`, `tests/build/repository-build.acceptance.sh`, `tests/build/repository-build-nativeaot.acceptance.sh`

**Interfaces:**
- Consumes: Contracts "`Doment.Core`" — `IFrameSink`; "`Doment.Protocol`" — `StreamParameters`
- Produces: Contracts "`Doment.Core`" — `IMonotonicClock`, `SystemClock`; "`Doment.Simulation`" — `ManualClock`, `SyntheticPattern`, `VerifyingSink`

**Items:** 1

**Depends on:** Task 2

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 0 = 5

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Simulation.Tests/ClockTests.cs::ManualClockJumps` (unit): `WaitUntil(5_000_000, none)` returns true and `Now` is 5,000,000 without a real wait (the test's `Stopwatch` shows under 100 ms); with a cancelled token it returns false and `Now` is unchanged; fails today because `ManualClock` does not exist.
- `tests/Doment.Simulation.Tests/ClockTests.cs::SystemClockWaitsAndCancels` (unit): `SystemClock.Instance.WaitUntil(Now + 50 ms)` returns true after at least 50 ms; cancelling the token from another thread 50 ms into a 5-second wait returns false within 500 ms; fails today because `SystemClock` does not exist.
- `tests/Doment.Simulation.Tests/PatternTests.cs::PatternDetectsAnyChange` (unit): `Verify` accepts what `Fill` wrote for (sequence 7, 64 x 64); it rejects the same bytes with any one of bytes 0, 1, 4095, 16383 changed, and rejects them checked as sequence 8; two different sequences give different bytes; fails today because `SyntheticPattern` does not exist.
- `tests/Doment.Simulation.Tests/PatternTests.cs::VerifyingSinkReportsCorrupt` (unit): a `VerifyingSink` for 64 x 64 returns true for a filled frame and false for the same frame with one byte changed or with the wrong length; fails today because `VerifyingSink` does not exist.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Simulation.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `IMonotonicClock` exactly as spec section 6; `SystemClock` on `Stopwatch`, `WaitUntil` waiting on the token's wait handle with the remaining time, then spinning the last millisecond.
2. `ManualClock` per Contracts.
3. `SyntheticPattern`: byte `i` of frame `s` is a fixed mixing function of `s` and `i` (for example the low byte of a SplitMix64 step over `s * 2^32 + i / 8`, taking byte `i % 8`), written in a loop with no allocation; `Verify` recomputes and compares.
4. `VerifyingSink.Frame` returns `SyntheticPattern.Verify(frameNumber, w, h, bytes)` and false for a wrong length.
5. Create and register `Doment.Simulation.Tests` (references `Doment.Simulation`).

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 600 dotnet test --project tests/Doment.Simulation.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Core src/Doment.Simulation tests/Doment.Simulation.Tests doment.slnx tests/build
git commit -m "feat(simulation): add clocks and synthetic pattern"
```

### Task 4: Capture seam and simulated capture

**Files:**
- Create: `src/Doment.Core/Seams/IFrameCapture.cs` (with `IPixelReadback`, `CaptureStatus`, `CaptureFormat`, `CaptureCapabilities`, `CapturedFrame`, `IFrameSurface`)
- Create: `src/Doment.Simulation/SimulatedScreen.cs`, `src/Doment.Simulation/SimulatedCapture.cs`
- Create: `tests/Doment.Core.Tests/FrameCaptureContract.cs`, `tests/Doment.Simulation.Tests/SimulatedCaptureTests.cs`
- Modify: `tests/Doment.Simulation.Tests/Doment.Simulation.Tests.csproj` (compile the abstract contract as a linked file, `<Compile Include="../Doment.Core.Tests/FrameCaptureContract.cs" />`); `Doment.Core.Tests` runs none of its cases, because the class is abstract

**Interfaces:**
- Consumes: Contracts "`Doment.Core`" — `IMonotonicClock`; "`Doment.Simulation`" — `ManualClock`, `SyntheticPattern`
- Produces: Contracts "`Doment.Core`" — the seam types; "`Doment.Simulation`" — `ScreenFaults`, `SimulatedScreen`, `SimulatedCapture`

**Items:** 2

**Depends on:** Task 3

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 1 = 6

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Core.Tests/FrameCaptureContract.cs::FrameCaptureContract` (abstract, unit cases run by every derived class): `Start` with a format beyond `Capabilities` returns `Unsupported`; after a supported `Start`, 20 `WaitFrame` calls return strictly increasing sequences; `WaitFrame` with a timeout shorter than the next frame's due time returns `Timeout`; after `Stop`, and with a cancelled token, it returns `Stopped`; no call throws; `Release` and `Dispose` work after each status; after 100 warm-up frames, 1,000 `WaitFrame` + `ReadPixels` (when the capture implements `IPixelReadback`) + `Release` calls allocate 0 bytes on the test thread (`GC.GetAllocatedBytesForCurrentThread`) (A12); fails today because the seam types do not exist.
- `tests/Doment.Simulation.Tests/SimulatedCaptureTests.cs::SimulatedCaptureContract` (unit): derives `FrameCaptureContract` with a `SimulatedCapture` over a `SimulatedScreen` on a `ManualClock`; fails today because `SimulatedCapture` does not exist.
- `tests/Doment.Simulation.Tests/SimulatedCaptureTests.cs::SimulationOnlyCases` (unit, on `ManualClock`): at 60 fps frame `k` is due `k / 60` s after the first `Start`; after the clock moves 5 frames ahead, `WaitFrame` returns sequence 5 and never 1 to 4; `ReadPixels` writes 16,384 bytes equal to `SyntheticPattern.Fill(5, 64, 64)`; `StartUnavailable` makes `Start` return `Unavailable`; `LoseDeviceOnceAt = 10` returns `DeviceLost` when frame 10 is next, and a second capture created over the same screen returns sequences from 10 on; `LoseDeviceAlways` returns `DeviceLost` on every `WaitFrame`; `TimeoutOnly` returns `Timeout` only once the full timeout has passed on the screen's clock (A12); fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Simulation.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. The seam types exactly as spec section 6's code block, in `Doment.Core.Seams`.
2. `SimulatedScreen` holds the clock, the faults, the format and the tick of the first `Start` over it (spec section 6, "One sequence for the whole stream").
3. `SimulatedCapture`: `Start` checks capabilities (256 x 256 at 120) and the `StartUnavailable` fault; `WaitFrame` computes the highest due sequence not yet returned, waits on the clock with the timeout and the token, applies the faults; one preallocated surface object per capture so `WaitFrame` and `Release` allocate nothing; `ReadPixels` calls `SyntheticPattern.Fill`.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 600 dotnet test --project tests/Doment.Simulation.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Core/Seams src/Doment.Simulation tests/Doment.Core.Tests tests/Doment.Simulation.Tests
git commit -m "feat(core): declare IFrameCapture with simulated capture"
```

### Task 5: Media ring

**Files:**
- Create: `src/Doment.Worker/MediaRing.cs`
- Create: `tests/Doment.Worker.Tests/Doment.Worker.Tests.csproj`, `tests/Doment.Worker.Tests/MediaRingTests.cs`
- Modify: `doment.slnx`, `tests/build/repository-build.acceptance.sh`, `tests/build/repository-build-nativeaot.acceptance.sh`

**Interfaces:**
- Consumes: Contracts "`Doment.Protocol`" — `EndReason`
- Produces: Contracts "`Doment.Worker`" — `MediaRing`, `RingSlot`, `RingLease`, `RingTake`

**Items:** 3

**Depends on:** Task 1

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 3 = 8

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Worker.Tests/MediaRingTests.cs::FullRingDropsWithoutBlocking` (unit): with 8 slots acquired and published but none taken, a ninth `TryAcquire` returns false within 10 ms and `Drops` is 1 (A14); fails today because `MediaRing` does not exist.
- `tests/Doment.Worker.Tests/MediaRingTests.cs::LeasesComeInPublishOrder` (unit): frames 0 to 19 published by a producer thread are taken by a consumer thread in order 0 to 19, each with its bytes, length, `First` and `Last`; a slot whose lease is not released is not handed to the producer again (with 8 slots and one lease held, the producer gets at most 7 more); fails today for the same reason.
- `tests/Doment.Worker.Tests/MediaRingTests.cs::EndAfterLastSlot` (unit): after 3 publishes and `Complete(EndReason.DeviceLost)`, `Take` returns `Lease` three times, then `End`, and `Ended` is `DeviceLost`; `Take` with a cancelled token returns `Stopped`; with nothing published and a 50 ms timeout returns `Timeout` (A14); fails today for the same reason.
- `tests/Doment.Worker.Tests/MediaRingTests.cs::StressKeepsOrderAndCounts` (unit): a producer publishing 100,000 frames as fast as it can against a consumer that releases each lease after reading it ends with taken + `Drops` = 100,000, taken frame numbers strictly increasing, and no exception; fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Worker.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `MediaRing`: slot buffers allocated once; slot states free, writing, published, leased; one lock-free or single-lock state transition per call (no allocation); an `AutoResetEvent` or `ManualResetEventSlim` the consumer waits on with the timeout and the token; `Complete` records the reason and signals.
2. Create and register `Doment.Worker.Tests` (references `Doment.Worker`, `Doment.Simulation`).

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 600 dotnet test --project tests/Doment.Worker.Tests -c Release`
Expected: PASS, three runs in a row.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Worker tests/Doment.Worker.Tests doment.slnx tests/build
git commit -m "feat(worker): add in-process media ring"
```

### Task 6: Datagram sockets

**Files:**
- Create: `src/Doment.Core/Transport/IDatagramSocket.cs`, `src/Doment.Core/Transport/UdpDatagramSocket.cs`
- Create: `src/Doment.Simulation/SimulatedDatagramNetwork.cs`
- Create: `tests/Doment.Core.Tests/UdpDatagramSocketTests.cs`, `tests/Doment.Simulation.Tests/SimulatedDatagramNetworkTests.cs`

**Interfaces:**
- Consumes: none
- Produces: Contracts "`Doment.Core`" — `IDatagramSocket`, `UdpDatagramSocket`; "`Doment.Simulation`" — `SimulatedDatagramNetwork`, `DropRule`

**Items:** 1

**Depends on:** Task 3

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 3 = 8

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Core.Tests/UdpDatagramSocketTests.cs::LoopbackRoundTrip` (integration): a socket opened on `127.0.0.1:0` and an unbound one exchange a 1,200-byte datagram both ways; `TryReceive` fills `from` with the sender's address; with nothing sent it returns false after the timeout (measured 100 ms to 600 ms for a 100 ms timeout); after `Dispose` from another thread it returns false and does not throw; fails today because `UdpDatagramSocket` does not exist.
- `tests/Doment.Core.Tests/UdpDatagramSocketTests.cs::SteadyStateDoesNotAllocate` (integration): after 100 warm-up datagrams, 1,000 `Send` and 1,000 `TryReceive` calls with reused `SocketAddress` objects allocate 0 bytes on the calling thread; fails today for the same reason.
- `tests/Doment.Simulation.Tests/SimulatedDatagramNetworkTests.cs::DeliversAndDrops` (unit): two sockets opened at two addresses exchange datagrams in order with the right source; a `DropRule` returning true for ordinals 0 and 1 from A to B drops exactly the first two; the other direction is untouched; `TryReceive` times out with nothing queued; fails today because `SimulatedDatagramNetwork` does not exist.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Core.Tests -c Release` and `timeout 600 dotnet test --project tests/Doment.Simulation.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `IDatagramSocket` per Contracts.
2. `UdpDatagramSocket` over `System.Net.Sockets.Socket` (`AddressFamily.InterNetwork`, `SocketType.Dgram`): `Send` uses `SendTo(ReadOnlySpan<byte>, SocketFlags.None, SocketAddress)`; `TryReceive` uses `Poll` with the timeout and `ReceiveFrom(Span<byte>, SocketFlags.None, SocketAddress)`, returns false on timeout, on `ObjectDisposedException` and on `SocketError.ConnectionReset` (then keeps no state), per spec section 3.
3. `SimulatedDatagramNetwork`: per address a bounded queue under a lock with a wait handle; `Send` looks up the destination, applies the `DropRule` with the per-direction ordinal, copies the bytes into a pooled buffer.

- [ ] **Step 4: Run test to verify it passes**

Run: both commands of Step 2
Expected: PASS. If `SteadyStateDoesNotAllocate` fails, record the allocating call in the plan's Assumptions through an amendment before Tasks 8 and 9 build on it.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Core/Transport src/Doment.Simulation tests/Doment.Core.Tests tests/Doment.Simulation.Tests
git commit -m "feat(core): add datagram socket and simulated network"
```

### Task 7: Media worker and in-process link

**Files:**
- Create: `src/Doment.Worker/IMediaLink.cs`, `src/Doment.Worker/MediaWorker.cs`, `src/Doment.Worker/InProcessWorkerLink.cs`
- Create: `tests/Doment.Worker.Tests/MediaWorkerTests.cs`

**Interfaces:**
- Consumes: Contracts "`Doment.Core`" — seam types; "`Doment.Worker`" — `MediaRing`; "`Doment.Simulation`" — `SimulatedScreen`, `SimulatedCapture`, `ScreenFaults`, `ManualClock`
- Produces: Contracts "`Doment.Worker`" — `IMediaLink`, `MediaWorker`, `InProcessWorkerLink`; "`SteadyAllocatedBytes` properties" for the worker

**Items:** 3

**Depends on:** Task 4, Task 5

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 3 = 8

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Worker.Tests/MediaWorkerTests.cs::PublishesRequestedFrames` (unit, `ManualClock`, consumer releasing each lease): 30 frames of 64 x 64 at 60 fps arrive numbered 0 to 29, each `First` and `Last`, each matching `SyntheticPattern` for its number; the ring ends `Done`; fails today because `MediaWorker` does not exist.
- `tests/Doment.Worker.Tests/MediaWorkerTests.cs::RecreatesAfterDeviceLost` (unit): with `LoseDeviceOnceAt = 10` on a 30-frame stream, frame numbers increase across the recreation, every frame matches the pattern for its number, the stream ends `Done`, and `Recreations` is 1 (A13); fails today for the same reason.
- `tests/Doment.Worker.Tests/MediaWorkerTests.cs::EndReasons` (unit, theory): `LoseDeviceAlways` ends `DeviceLost`; `TimeoutOnly` ends `CaptureStalled` (on `SystemClock`, between 1 and 2 s after `Start`); `Stop()` mid-stream ends `Stopped`; `StartUnavailable` makes `Start` return `Unavailable` and publishes nothing; a capture factory returning an `IFrameCapture` stub that does not implement `IPixelReadback` makes `Start` return `Unsupported` (A26); fails today for the same reason.
- `tests/Doment.Worker.Tests/MediaWorkerTests.cs::LinkWrapsWorker` (unit): `InProcessWorkerLink.Start` returns the first `Start` status; `Take` and `Release` pass leases through; after a ring drop (consumer holding all leases) `RingDrops` is at least 1; `Recreations` and `EndReason` match the worker's; fails today because `InProcessWorkerLink` does not exist.
- `tests/Doment.Worker.Tests/MediaWorkerTests.cs::WorkerLoopDoesNotAllocate` (unit, `SystemClock`, 120 fps, 1,500 frames): `SteadyAllocatedBytes` is 0 (A17, worker thread); fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Worker.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `IMediaLink` per Contracts.
2. `MediaWorker` per spec section 7: one dedicated thread (`new Thread`, `IsBackground = true`); the frame number is the capture's `Sequence`; frames at or above the requested count are not published; the end rules and the three-in-a-row `DeviceLost` rule; every `WaitFrame` call has a 1-second timeout, and a `Timeout` status ends the stream `capture-stalled` (the capture's own clock measures it); samples `GC.GetAllocatedBytesForCurrentThread()` after its 100th and 1,100th published frame.
3. `InProcessWorkerLink`: builds the ring (8 slots of `w * h * 4`) and the worker at `Start`; checks `IPixelReadback` on the first capture before starting the thread.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 600 dotnet test --project tests/Doment.Worker.Tests -c Release`
Expected: PASS, three runs in a row.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Worker tests/Doment.Worker.Tests
git commit -m "feat(worker): add media worker and in-process link"
```

### Task 8: Host endpoint

**Files:**
- Create: `src/Doment.Host/HostEndpoint.cs`, `src/Doment.Host/HostSession.cs`
- Create: `tests/Doment.Host.Tests/Doment.Host.Tests.csproj`, `tests/Doment.Host.Tests/HostEndpointTests.cs`, `tests/Doment.Host.Tests/FakeMediaLink.cs`, `tests/Doment.Host.Tests/HostAssemblyTests.cs`
- Modify: `doment.slnx`, `tests/build/repository-build.acceptance.sh`, `tests/build/repository-build-nativeaot.acceptance.sh`

**Interfaces:**
- Consumes: Contracts "`Doment.Protocol`", "`Doment.Core`" (`IDatagramSocket`, `Fragmenter`, `IMonotonicClock`), "`Doment.Worker`" (`IMediaLink`), "`Doment.Simulation`" (`SimulatedDatagramNetwork`)
- Produces: Contracts "`Doment.Host`"

**Items:** 1, 3

**Depends on:** Task 6, Task 7

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 3 = 8

- [ ] **Step 1: Write the failing test**

All over `SimulatedDatagramNetwork` and `SystemClock`, with a scripted client built from `SkeletonWriter`, in one collection with `DisableParallelization = true`:

- `tests/Doment.Host.Tests/HostEndpointTests.cs::OpensStreamsAndCloses` (unit): a Hello for 30 frames 64 x 64 at 60 gets one Accept, the session's fragments (14 per frame, each at most 1,200 bytes), End with `framesSent` 30 and reason `Done`; a Bye closes it; the log holds `session <id> open peer <addr:port> 64x64 fps 60 frames 30` and `session <id> close peer <addr:port> frames 30 ringDrops 0 recreated 0 rejected 0 end bye worker done`; fails today because `HostEndpoint` does not exist.
- `tests/Doment.Host.Tests/HostEndpointTests.cs::HelloRules` (unit, theory): a repeated Hello of the active session gets another Accept and no second session; another id gets Busy 1 and `busy 1 peer <addr:port>`; a Hello out of bounds gets Busy 2 and opens nothing (A7); a link whose `Start` returns `Unavailable` gives Busy 3, `Unsupported` Busy 2 (A26); after a close, a Hello with the closed id from the same address is ignored, even while another session is active (A25); fails today for the same reason.
- `tests/Doment.Host.Tests/HostEndpointTests.cs::EndingRules` (unit, theory): with the first five Ends dropped the host still gets the Bye and closes `end bye` (A4); with no Bye at all it closes `end no-bye` between 2 and 3 s after the worker ended (A4); with the client silent mid-stream it stops the link and closes `end client-lost` between 3 and 4 s after the client's last datagram, then serves a new Hello (A25); a Keepalive every 500 ms keeps a 10-second stream open; the stop token mid-stream sends End reason `Stopped`, closes `end stopped`, and `Run` returns within 1 s; a fake link ending `DeviceLost`, and one ending `CaptureStalled`, mid-stream make the host send End with that reason and print `worker device-lost` or `worker capture-stalled` (A26); fails today for the same reason.
- `tests/Doment.Host.Tests/HostEndpointTests.cs::RejectionsAreCounted` (unit): a Bye of 9 bytes and a datagram with a bad magic mid-session are counted; the close line reports `rejected 2` followed by `rejected length 1` and `rejected magic 1`; a rejection while idle is reported with the next session's close line (A8); fails today for the same reason.
- `tests/Doment.Host.Tests/HostEndpointTests.cs::RecreatedCountOverInProcessLink` (integration): with `InProcessWorkerLink` over a `SimulatedScreen` with `LoseDeviceOnceAt = 10` (on `SystemClock`), a 30-frame session's close line shows `recreated 1` (A13); fails today for the same reason.
- `tests/Doment.Host.Tests/HostEndpointTests.cs::SenderDoesNotAllocate` (integration, `UdpDatagramSocket` on loopback, `InProcessWorkerLink`, 1,500 frames at 120 fps of 64 x 64, a scripted client sending Keepalives and the Bye): `SenderSteadyAllocatedBytes` is 0 (A17, sender thread); fails today for the same reason.
- `tests/Doment.Host.Tests/HostAssemblyTests.cs::HostReachesCaptureOnlyThroughTheLink` (unit): reading `Doment.Host.dll` with `System.Reflection.Metadata`, no type reference names `IFrameCapture`, `InProcessWorkerLink` or any type in namespace `Doment.Simulation` (A15); fails today because `Doment.Host.dll` has no code to check, and the test asserts at least one type reference to `IMediaLink`.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Host.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `HostEndpoint.Run`: a dedicated receive thread parsing each datagram and applying spec section 5's host rules in its order; rejections counted by identifier since the previous close line; the last closed session's id and address kept.
2. `HostSession`: owns the link, the dedicated sender thread (take a lease, `Fragmenter.Write` each fragment into one preallocated 1,200-byte buffer, `Send`, release), the End repeats (every 200 ms, 10 times, then `no-bye` 200 ms after the tenth), the `client-lost` limit until the worker ends, the stop path (one End `Stopped`, no wait), and the close line. Every interval on the injected clock. One preallocated `SocketAddress` per peer.
3. Create and register `Doment.Host.Tests` (references `Doment.Host`, `Doment.Simulation`).

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 600 dotnet test --project tests/Doment.Host.Tests -c Release`
Expected: PASS, three runs in a row.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Host tests/Doment.Host.Tests doment.slnx tests/build
git commit -m "feat(host): add skeleton host endpoint"
```

### Task 9: Client session

**Files:**
- Create: `src/Doment.Client/ClientSession.cs`, `src/Doment.Client/ClientResult.cs`
- Create: `tests/Doment.Client.Tests/Doment.Client.Tests.csproj`, `tests/Doment.Client.Tests/ClientSessionTests.cs`, `tests/Doment.Client.Tests/SessionPairTests.cs`, `tests/Doment.Client.Tests/SlowLink.cs`
- Modify: `doment.slnx`, `tests/build/repository-build.acceptance.sh`, `tests/build/repository-build-nativeaot.acceptance.sh`

**Interfaces:**
- Consumes: Contracts "`Doment.Protocol`", "`Doment.Core`" (`IDatagramSocket`, `Reassembler`, `IFrameSink`, `IMonotonicClock`), "`Doment.Simulation`" (`SimulatedDatagramNetwork`, `VerifyingSink`), "`Doment.Host`" and "`Doment.Worker`" (in `SessionPairTests` only)
- Produces: Contracts "`Doment.Client`"

**Items:** 1

**Depends on:** Task 2, Task 3, Task 8

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 3 = 8

- [ ] **Step 1: Write the failing test**

All over `SimulatedDatagramNetwork` and `SystemClock`, in one collection with `DisableParallelization = true`. `ClientSessionTests` script the host with `SkeletonWriter`; `SessionPairTests` run a real `HostEndpoint` with `InProcessWorkerLink` over `SimulatedScreen`.

- `tests/Doment.Client.Tests/ClientSessionTests.cs::BusyEndsSession` (unit): a Busy 1 answer to the first Hello returns `ExitCode` 5 with `accepted` false and no Keepalive or Bye sent; fails today because `ClientSession` does not exist. (The 25-Hello give-up is Task 12's `NoAnswer`.)
- `tests/Doment.Client.Tests/ClientSessionTests.cs::IgnoresAndRejects` (unit): a datagram of another session, one from another address, and a Bye sent to the client are ignored and not counted; an Accept whose fields differ from the Hello is counted as `accept-mismatch`; a fragment of the wrong frame size as `frame-size` (A8); fails today for the same reason.
- `tests/Doment.Client.Tests/ClientSessionTests.cs::KeepalivesAndBye` (unit): from the first Fragment (no Accept sent) the scripted host receives a Keepalive every 500 ms (±100 ms); on End the client sends Bye and answers a second End within 500 ms with another Bye; fails today for the same reason.
- `tests/Doment.Client.Tests/ClientSessionTests.cs::StallTimeoutAndInterrupt` (unit, theory): the host going silent after 10 frames gives `ExitCode` 3, `ended` false and one Bye, between 3 and 4 s after the last datagram (A11); a timeout of 1 s on a longer stream gives 3 and one Bye; the interrupt token cancelled before the Accept gives 3, `accepted` false and no Bye; fails today for the same reason.
- `tests/Doment.Client.Tests/ClientSessionTests.cs::JsonLine` (unit): `ToJson()` is one line with exactly the thirteen fields in the spec's order and types (`session` 8 hex digits, `peer` `"<addr>:<port>"`, `rejected` `{}` when empty or `{"frame-size":1}`), and `ringDrops` is 0 without End; a session with one corrupted fragment byte (the scripted host flips one byte) returns `corrupt` 1 and `ExitCode` 1 though End arrived (A24); fails today for the same reason.
- `tests/Doment.Client.Tests/SessionPairTests.cs::ScriptedDrops` (integration, theory): first two Hellos dropped — the session completes with `ended` true; first Bye dropped — the host closes `end bye`; every second Keepalive dropped over a 10-second stream — `ended` true and no `client-lost` (A4); ring drops reach the client: `tests/Doment.Client.Tests/SlowLink.cs`, an `IMediaLink` wrapping `InProcessWorkerLink` that sleeps 50 ms before each `Take`, on a 60-frame stream at 60 fps gives `ringDrops` ≥ 1 in the client's result (A14); a screen with `StartUnavailable` gives the client `ExitCode` 5; a screen with `LoseDeviceAlways` gives the client `ended` true and the host's log a `worker device-lost` line (A26); fails today for the same reason.
- `tests/Doment.Client.Tests/SessionPairTests.cs::ReceiveDoesNotAllocate` (integration, `UdpDatagramSocket` on loopback, 1,500 frames at 120 fps): `ReceiveSteadyAllocatedBytes` is 0 (A17, receive thread); fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Client.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `ClientSession.Run`: session id from `RandomNumberGenerator` (non-zero); the Hello loop; a dedicated receive thread feeding `SkeletonParser` and `Reassembler`; keepalives from the calling thread every 500 ms; the End, stall, timeout and interrupt rules and the exit-code order of spec section 5; every interval on the injected clock; one preallocated receive buffer and `SocketAddress`.
2. `ClientResult` and `ToJson()` per Contracts, written with `Utf8JsonWriter` into a `MemoryStream`.
3. Create and register `Doment.Client.Tests` (references `Doment.Client`, `Doment.Simulation`, `Doment.Host`, `Doment.Worker`).

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 600 dotnet test --project tests/Doment.Client.Tests -c Release`
Expected: PASS, three runs in a row.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Client tests/Doment.Client.Tests doment.slnx tests/build
git commit -m "feat(client): add skeleton client session"
```

### Task 10: Simulation build and end-to-end project

**Files:**
- Create: `tools/simulation.sh`
- Create: `tests/Doment.EndToEnd.Tests/Doment.EndToEnd.Tests.csproj`, `tests/Doment.EndToEnd.Tests/SimulationBuild.cs` (fixture), `tests/Doment.EndToEnd.Tests/SimulationBuildTests.cs`
- Modify: `doment.slnx`, `build/Doment.Platform.targets` (`Doment.EndToEnd.Tests` in the `linux` list), `tests/build/repository-build.acceptance.sh` (linux-project assertion `Doment.Agent Doment.Bench Doment.Bench.Tests Doment.EndToEnd.Tests`), `tests/build/repository-build-nativeaot.acceptance.sh` (linux count 3 to 4)

**Interfaces:**
- Consumes: none at the code level; the two executables as they build today
- Produces: Contracts "Commands" — `tools/simulation.sh build`; the `SimulationBuild` fixture (one build per test run, its directory first on `PATH`)

**Items:** 4

**Depends on:** Task 9

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 1 = 6

- [ ] **Step 1: Write the failing test**

- `tests/Doment.EndToEnd.Tests/SimulationBuildTests.cs::FixtureFindsBothExecutables` (e2e): `doment-agent --version` and `doment --version`, resolved through the fixture's `PATH` (no absolute path), each exit 0, and the fixture's directory equals `<root>/artifacts/simulation/bin`, `<root>` being the directory holding `doment.slnx` found by walking up from the test assembly; it catches a fixture that parses the script's output wrongly or does not prepend it to `PATH`, which Task 14's `t_A19` cannot see; fails today because `tools/simulation.sh` does not exist.
- `tests/Doment.EndToEnd.Tests/SimulationBuildTests.cs::BadUsage` (e2e): `bash tools/simulation.sh` and `bash tools/simulation.sh bogus` exit 2 with `usage: tools/simulation.sh build` on standard error; fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.EndToEnd.Tests -c Release`
Expected: FAIL.

- [ ] **Step 3: Implement**

1. `tools/simulation.sh` per Contracts, resolving the root from `$(dirname "$0")/..` like `tools/bench.sh`.
2. The test project (linux; references nothing until Task 11) with an assembly fixture `SimulationBuild` that runs the script once under a 900 s timeout and exposes the directory; every test in one collection with `DisableParallelization = true`.
3. Register the project (Contracts "Project registration"; it is linux, so it joins no portable list) and the `linux` list changes in Files.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.EndToEnd.Tests -c Release`, then the Integration check `timeout 7200 bash -c 'bash build/check.sh && bash build/ci.sh acceptance'`
Expected: PASS; the Integration check's `check: 4 steps run, 0 failed` and every `ci: suite <path> exit=0`.

- [ ] **Step 5: Commit**

```bash
git add tools/simulation.sh tests/Doment.EndToEnd.Tests doment.slnx build/Doment.Platform.targets tests/build
git commit -m "chore(tools): add simulation build and e2e tests"
```

### Task 11: Agent listen command

**Files:**
- Modify: `src/Doment.Agent/Program.cs`; `tests/Doment.EndToEnd.Tests/Doment.EndToEnd.Tests.csproj` (a `ProjectReference` to `src/Doment.Core/Doment.Core.csproj`, which brings `Doment.Protocol`); `tests/build/repository-build.acceptance.sh` (`Doment.EndToEnd.Tests`' `A3_ROWS` row becomes `tests/Doment.EndToEnd.Tests/Doment.EndToEnd.Tests.csproj|Doment.Core.csproj`) and `tests/build/repository-build-nativeaot.acceptance.sh` (its `want` entry becomes `Doment.Core`)
- Create: `src/Doment.Agent/ListenCommand.cs`
- Create: `tests/Doment.EndToEnd.Tests/AgentProcessTests.cs`, `tests/Doment.EndToEnd.Tests/Processes.cs` (start, signal with `kill -TERM`/`-INT`, read output and exit code, each under a timeout)

**Interfaces:**
- Consumes: Contracts "`Doment.Host`", "`Doment.Worker`", "`Doment.Simulation`", "`Doment.Core`" (`UdpDatagramSocket`, `SystemClock`); the `SimulationBuild` fixture
- Produces: Contracts "Commands" — `doment-agent listen`

**Items:** 1, 4

**Depends on:** Task 10

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 2 = 7

- [ ] **Step 1: Write the failing test**

Process tests on loopback, the client side scripted with `UdpDatagramSocket` and `SkeletonWriter`:

- `tests/Doment.EndToEnd.Tests/AgentProcessTests.cs::ListensOnChosenPort` (e2e): `doment-agent listen --port 0 --bind 127.0.0.1` prints `listening 127.0.0.1:<p>` with `p` above 0, and a scripted Hello to `p` gets an Accept; fails today because `listen` is a usage error.
- `tests/Doment.EndToEnd.Tests/AgentProcessTests.cs::StopsOnSignal` (e2e, theory SIGTERM and SIGINT): mid-session, the agent exits 0 within 1 s of the signal, its close line has `end stopped`, and the scripted client receives End with reason `Stopped` (A20); fails today for the same reason.
- `tests/Doment.EndToEnd.Tests/AgentProcessTests.cs::ServesSessionsInTurn` (e2e): after a scripted session of 30 frames ends with a Bye, a second one of 30 frames gets its Accept and End `Done` (A20); fails today for the same reason.
- `tests/Doment.EndToEnd.Tests/AgentProcessTests.cs::UsageAndBindErrors` (e2e, theory): `listen` with no `--port`, with `--port 70000`, and with `--bind 1.2.3` exit 2 with the simulation usage line on standard error; `listen --port <p>` on a port the test holds bound exits 1 with a line naming the socket error (A20); fails today because no `listen` exists.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.EndToEnd.Tests -c Release`
Expected: FAIL.

- [ ] **Step 3: Implement**

1. `Program.cs`: under `#if DOMENT_SIMULATION`, `listen` goes to `ListenCommand.Run`, `--help` prints the simulation usage line of Contracts; everything else stays `StandardOptions.Run`. Without the symbol the file is today's one line in effect.
2. `ListenCommand` (inside `#if DOMENT_SIMULATION`): parses `--port` and `--bind`; opens `UdpDatagramSocket.Open(bind)`, printing `listening <addr>:<port>`; registers SIGTERM and SIGINT through `PosixSignalRegistration` (cancel the default, cancel the token); runs `HostEndpoint` with a link factory that makes one `SimulatedScreen` on `SystemClock.Instance` per session and an `InProcessWorkerLink` over `SimulatedCapture` on it; exits 0 when `Run` returns.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.EndToEnd.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Agent tests/Doment.EndToEnd.Tests tests/build
git commit -m "feat(agent): add simulation listen command"
```

### Task 12: Client connect command

**Files:**
- Modify: `src/Doment.Cli/Program.cs`
- Create: `src/Doment.Cli/ConnectCommand.cs`
- Create: `tests/Doment.EndToEnd.Tests/ClientProcessTests.cs`

**Interfaces:**
- Consumes: Contracts "`Doment.Client`", "`Doment.Simulation`" (`VerifyingSink`), "`Doment.Core`" (`UdpDatagramSocket`, `SystemClock`); "Commands" — `doment-agent listen`; `Processes.cs` from Task 11
- Produces: Contracts "Commands" — `doment connect`

**Items:** 1, 4

**Depends on:** Task 11

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 2 = 7

- [ ] **Step 1: Write the failing test**

Process tests on loopback with the real agent from Task 11:

- `tests/Doment.EndToEnd.Tests/ClientProcessTests.cs::StreamsOverLoopback` (e2e): `doment connect 127.0.0.1:<p> --frames 120` exits 0 with one JSON line whose `ended` is true, `corrupt` 0 and `complete` equal to the agent's close-line `frames` (A24); fails today because `connect` is a usage error.
- `tests/Doment.EndToEnd.Tests/ClientProcessTests.cs::SecondClientGetsBusy` (e2e): while a 600-frame session streams, a second `doment connect` exits 5 naming reason 1 on standard error, the agent prints `busy 1`, and the first ends with `ended` true, `incomplete` 0 and `corrupt` 0 (A5); fails today for the same reason.
- `tests/Doment.EndToEnd.Tests/ClientProcessTests.cs::NoAnswer` (e2e): pointed at a UDP socket the test binds and never answers, the client sends exactly 25 Hellos to it and exits 4 with `accepted` false between 4.5 and 7 s (A6); fails today for the same reason.
- `tests/Doment.EndToEnd.Tests/ClientProcessTests.cs::UsageErrors` (e2e, theory): `--frames 0`, `--fps 9`, `--fps 121`, `--size 257x1` against the test's socket exit 2 with the usage line, print no JSON, and the socket receives nothing; `connect 127.0.0.1` (no port) exits 2 (A7); fails today for the same reason.
- `tests/Doment.EndToEnd.Tests/ClientProcessTests.cs::InterruptSendsBye` (e2e): SIGINT mid-stream makes the client send one Bye (the agent's close line says `end bye`) and exit 3 with `ended` false (A11); fails today for the same reason.
- `tests/Doment.EndToEnd.Tests/ClientProcessTests.cs::KilledClientIsLost` (e2e): SIGKILL to the client mid-stream makes the agent print a close line with `end client-lost` between 2 and 4 s after the kill, and a new `doment connect` then completes (A25); fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.EndToEnd.Tests -c Release`
Expected: FAIL.

- [ ] **Step 3: Implement**

1. `Program.cs`: under `#if DOMENT_SIMULATION`, `connect` goes to `ConnectCommand.Run`, `--help` prints the simulation usage line; else unchanged.
2. `ConnectCommand` (inside `#if DOMENT_SIMULATION`): parses and bounds-checks before opening any socket (exit 2 with the usage line); default timeout `frames / fps + 10` s; opens `UdpDatagramSocket.Open(null)`; `Console.CancelKeyPress` cancels the interrupt token (`e.Cancel = true`); runs `ClientSession` with a `VerifyingSink`; writes `ToJson()` and a newline to standard output, the Busy reason to standard error, and returns `ExitCode`.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.EndToEnd.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Cli tests/Doment.EndToEnd.Tests
git commit -m "feat(cli): add simulation connect command"
```

### Task 13: Bench scenarios

**Files:**
- Modify: `tests/Doment.EndToEnd.Tests/Doment.EndToEnd.Tests.csproj` (reference `tools/Doment.Bench`; link `../Doment.Bench.Tests/BenchRun.cs` (defines `BenchRun` and `S`) and `../Doment.Bench.Tests/BenchProcess.cs` (defines `BenchProcess`, `BenchResult`, `RunningBench`); both are in namespace `Doment.Bench.Tests` and use no `Doment.Bench` internal type, so `tools/Doment.Bench/Doment.Bench.csproj` stays unchanged)
- Create: `tests/Doment.EndToEnd.Tests/BenchScenarioTests.cs`
- Modify: `tests/build/repository-build.acceptance.sh` and `tests/build/repository-build-nativeaot.acceptance.sh` (`Doment.EndToEnd.Tests`' `A3_ROWS` row becomes `...|Doment.Bench.csproj Doment.Core.csproj` and its `want` entry `Doment.Bench Doment.Core`)

**Interfaces:**
- Consumes: Contracts "Commands"; `BenchRun.Execute(JsonObject scenario, IEnumerable<string> provoked, ...)` (`tests/Doment.Bench.Tests/BenchRun.cs`); the `SimulationBuild` fixture
- Produces: none

**Items:** 1

**Depends on:** Task 12

**Evaluation:** files 1 - spec 2 - coupling 1 - risk 1 = 5

- [ ] **Step 1: Write the failing test**

Scenarios built in code per spec section 8, seed 1, the agent `["doment-agent","listen","--port","9300"]` not waited, the client `["sh","-c","<wait for a listening line in ../agent.log, polling every 50 ms, exit 9 after 10 s>; exec doment connect <addr>:9300 --frames 300"]` waited, with the `SimulationBuild` directory first on the bench's `PATH`:

- `tests/Doment.EndToEnd.Tests/BenchScenarioTests.cs::CleanPath` (e2e): the client exits 0 with `accepted` and `ended` true, `complete` equal to the agent's close-line `frames <n>` and at least 270, `incomplete`, `late`, `corrupt` and `outOfOrder` 0; `BenchRun` with no provoked fate passes its teardown and fate checks; the bench exits 0; both nodes report `rcvbufErrors` and `tunTxDropped` 0 (A1); the agent's log holds `listening 0.0.0.0:9300`, one open line naming `10.0.0.2`, `64x64`, `fps 60`, `frames 300`, and a close line with `frames <n>` equal to `complete`, `end bye`, `worker done` (A2); fails today because no test runs the commands through the bench.
- `tests/Doment.EndToEnd.Tests/BenchScenarioTests.cs::ImpairedPath` (e2e): with the impaired scenario and provoked `loss`, the client exits 0 with `ended` true and `corrupt` 0; `complete` + `incomplete` is at most the agent's `frames <n>`; `complete` is between 90 and 210; the trace counts at least one `loss` on the agent's `up` queue; the agent's open and close lines name `203.0.113.1` (A3); fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.EndToEnd.Tests -c Release`
Expected: FAIL to build (no bench reference yet), then FAIL on the assertions once it builds.

- [ ] **Step 3: Implement**

1. The project changes in Files; build until the linked files compile.
2. `BenchScenarioTests` per Step 1; parse the client's JSON from `nodes/client.log` (its standard output) and the agent's lines from `nodes/agent.log`.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.EndToEnd.Tests -c Release`, three runs in a row, then the Integration check `timeout 7200 bash -c 'bash build/check.sh && bash build/ci.sh acceptance'`
Expected: PASS three times; `check: 4 steps run, 0 failed` and every `ci: suite <path> exit=0`.

- [ ] **Step 5: Commit**

```bash
git add tests/Doment.EndToEnd.Tests tests/build
git commit -m "test(e2e): run the skeleton through the bench"
```

### Task 14: Release check and build suite

**Files:**
- Create: `tests/build/walking-skeleton.acceptance.sh`
- Modify: `build/ci.sh` (the `acceptance` suite list, lines 118-119); the suites that pin that list: `tests/build/ci-pushed-branches.acceptance.sh` (the suite list at line 79 and the expected `ci: suite` lines at line 124), `tests/build/ci-pushed-branches.qa.acceptance.sh` (the stand-in at line 465, the order at line 477, the loop at line 739), `tests/build/gates-declared.qa.acceptance.sh` (the order at line 276, the list at line 280, the stand-ins from line 288)

**Interfaces:**
- Consumes: Contracts "Commands"
- Produces: none

**Items:** 4

**Depends on:** Task 12

**Evaluation:** files 1 - spec 2 - coupling 1 - risk 1 = 5

- [ ] **Step 1: Write the failing test**

- `tests/build/walking-skeleton.acceptance.sh::t_A16` (integration): a Release build (`timeout 900 dotnet build <proj> -c Release -o <tmp>`, no `DomentSimulation`) of `doment-agent` answers `listen --port 9300`, and of `doment` answers `connect 127.0.0.1:9300 --frames 1`, each with exactly `usage: <name> [--version | --help]` on standard error and exit 2 within 1 s; fails today because the suite does not exist.
- `tests/build/walking-skeleton.acceptance.sh::t_A19` (integration): `bash tools/simulation.sh build` run from `$OUTSIDE` (a temporary directory outside the checkout) exits 0 with exactly one standard output line, `$REPO_ROOT/artifacts/simulation/bin`, which holds `doment-agent` and `doment`; their `--help` lines are the simulation usage lines of Contracts; fails today for the same reason.
- Extend each pin listed in Files: the expected order becomes `repository-build.acceptance.sh,repository-build-nativeaot.acceptance.sh,ci-pushed-branches.acceptance.sh,gates-declared.acceptance.sh,walking-skeleton.acceptance.sh`, each stand-in list gains `tests/build/walking-skeleton.acceptance.sh`, and `ci-pushed-branches.acceptance.sh` expects a fifth line `ci: suite tests/build/walking-skeleton.acceptance.sh exit=0`; each extended assertion fails today because `ci.sh` runs four suites.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 1800 bash tests/build/walking-skeleton.acceptance.sh`
Expected: FAIL (no such file).

- [ ] **Step 3: Implement**

1. The suite in the style of `tests/build/gates-declared.acceptance.sh`: the same `unset` line (naming `DOMENT_GATE_PIN_ON_MASTER`), case functions named by acceptance number, a regex filter argument, `ci: suite`-compatible exit.
2. `build/ci.sh acceptance` runs it after the four existing suites, whatever their result; the pinning suites gain it.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 1800 bash tests/build/walking-skeleton.acceptance.sh`, `timeout 600 bash tests/build/ci-pushed-branches.acceptance.sh`, `timeout 1800 bash tests/build/ci-pushed-branches.qa.acceptance.sh`, `timeout 1800 bash tests/build/gates-declared.qa.acceptance.sh`
Expected: PASS for all four.

- [ ] **Step 5: Commit**

```bash
git add tests/build build/ci.sh
git commit -m "test(build): add walking skeleton acceptance suite"
```

### Task 15: Architecture record and test time

**Files:**
- Modify: `docs/architecture.md` (every change of spec section 8's list), `docs/dforge/gates.md` (gate 5's recorded duration only if the measured run changed it)

**Interfaces:**
- Consumes: everything above, as built
- Produces: none

**Items:** 1, 2, 3, 4

**Depends on:** Task 13, Task 14

**Evaluation:** files 1 - spec 1 - coupling 0 - risk 0 = 2

- [ ] **Step 1: No new test, because the record is prose no script reads, except the Module map and the gates file, which `tests/build/repository-build.acceptance.sh` (module map case) and `tests/build/gates-declared.acceptance.sh` already check**

- [ ] **Step 2: Measure**

Run on an idle host: `time timeout 1200 bash build/check.sh test`, then `time timeout 900 dotnet test --project tests/Doment.EndToEnd.Tests -c Release` (check.sh prints no per-module duration), and note both real times. Expected: under 420 s and under 90 s (A18). If either is over, record the figures and stop the task for a ruling.

- [ ] **Step 3: Implement**

1. `docs/architecture.md`: each bullet of spec section 8's "`docs/architecture.md` changes in the same change" list, the Walking skeleton section including the two measured figures with the date.
2. `docs/dforge/gates.md` only when the Integration check's gate 5 duration moved by more than 10%.

- [ ] **Step 4: Verify**

Run: the Integration check `timeout 7200 bash -c 'bash build/check.sh && bash build/ci.sh acceptance'`
Expected: `check: 4 steps run, 0 failed` (A21: `aot` publishes the same three executables with no warning) and every `ci: suite <path> exit=0`.

- [ ] **Step 5: Commit**

```bash
git add docs/architecture.md docs/dforge/gates.md
git commit -m "docs(architecture): record the walking skeleton"
```
