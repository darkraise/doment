# Measurement harness Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: dforge:executing-plans. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** In simulation builds, every frame of the walking skeleton's stream carries capture, encode, send, receive, decode and present instants; `doment connect --report` writes a machine-readable report of p50 and p99 per stage and end to end, with the host-client clock offset tracked and frame delivery (on time, late, dropped, duplicated) classified against a simulated display; `tools/harness.sh` runs it through the test bench.

**Architecture:** Spec decision 5, approach A. The three new seams (`IVideoEncoder`, `IVideoDecoder`, `IFramePresenter`) are declared in `Doment.Core.Seams` with simulated implementations in `Doment.Simulation`; the media worker encodes into ring slots stamped with capture and encoded ticks; the host sends one Timing datagram per frame and answers clock probes; the frame timeline, the offset estimator, percentiles and the report writer live in `Doment.Core.Timing`; `ClientSession` joins it all and decodes and presents on its own threads; the executables only wire options.

**Tech Stack:** C# on .NET 10 (SDK 10.0.404), `System.Buffers.Binary.BinaryPrimitives`, `System.Text.Json.Utf8JsonWriter`, `System.Threading.Lock`, `Int128`, xUnit v3 on Microsoft Testing Platform, bash, the network test bench (`tools/Doment.Bench`), Linux time namespaces (`unshare --time --monotonic`).

**Spec:** docs/dforge/specs/2026-11-28-measurement-harness-design.md

**Execution:** inline — `claude --model opus --effort high` — the highest task total is 8 (Tasks 14 and 15, risk 3), and the floor row for 6 to 8 is opus/high

**Parallelism:** sequential — inline execution

**Task check:** none — full suite every 3 tasks

**Integration check:** `bash build/check.sh && bash build/ci.sh acceptance`

**CI:** `.github/workflows/ci.yml` — platforms: self-hosted doment-linux — local: `bash build/ci.sh check`; `bash build/ci.sh acceptance` — uncovered: none

**Worktree setup:** `bash tools/framework.sh sync && dotnet tool restore`

**Plan review:** 2026-11-28 — dforge:judge-opus — executability 13 / coherence 16 / coverage 17 / assumptions 15 (round 2)

## Global Constraints

- Every project targets `net10.0`, inherits `build/Doment.Conventions.props` (warnings as errors, `latest-recommended` analysis, code style in the build), and passes the CSharpier 1.2.6 format check every build runs (`dotnet csharpier format <files>` before committing).
- No project is added and no project gains a `ProjectReference` (spec section 3). No new package; no new row in `docs/third-party-exceptions.md`.
- `Doment.Protocol` is safe code: no `unsafe`, no native calls, no `Unsafe` or `MemoryMarshal`; fields are read and written with `BinaryPrimitives` over spans; the parser never throws on input.
- Portable projects call no operating-system-specific API (DOMENT033, CA1416).
- Frame path: dedicated threads owned by the caller, no `async`, no thread-pool work, no allocation at steady state (seam rule 3; A13).
- Every new option, command and scenario exists only in simulation builds (`#if DOMENT_SIMULATION`); a release build's usage lines and exit 2 stay unchanged (walking skeleton A16).
- Seam calls return status values and never throw for a status (seam rule 4). Every non-`Ok` status has the outcome spec section 4 "Failure outcomes" gives, and every lost frame lands in exactly one drop class of spec section 8.
- Instants are nanoseconds: `Nanoseconds.FromTicks(ticks, frequency)` (Contracts); host instants on the wire are host-clock nanoseconds; the client moves them onto its clock only through the offset estimate in force when the frame completed (spec sections 5, 7).
- `ManualClock` is used only where one thread waits on it; tests of host or client behaviour use `SystemClock` (walking skeleton spec section 3, "Clocks").
- Every test, build and network command run during execution has an explicit timeout. Each test project that holds a timed test keeps all its tests in its one xUnit collection with `DisableParallelization = true`, as the walking skeleton set up.
- The walking skeleton's tests change only as spec section 6 "Walking skeleton adaptations" lists (A12): each task that makes one of those changes names it in its Files.
- Every text file LF; bash scripts start `#!/usr/bin/env bash` and `set -uo pipefail`, as `tools/bench.sh` does.

## Contracts

**Seams** (namespace `Doment.Core.Seams`, public): the code block of spec section 4 verbatim — `CapturedFrame(long Sequence, long Timestamp, int Width, int Height, IFrameSurface Surface)`, `VideoFormat`, `CodecStatus`, `IVideoEncoder`, `IVideoDecoder`, `IFramePresenter`, `PresentStatus`, `EncoderCapabilities`, `DecoderCapabilities`, `PresenterCapabilities`, `DecodedFrame`, `RefreshEvent(long Index, long Ticks, uint FrameNumber, bool IsNew)`. Thread rules and failure outcomes as spec section 4.

**`Doment.Core.Timing`** (public):

- `static class Nanoseconds { static long FromTicks(long ticks, long frequency); }` — `ticks * 1_000_000_000 / frequency` computed in `Int128`, exact whenever the quotient fits in `long`; outside that range it throws `OverflowException` (a monotonic clock read in nanoseconds fits for about 292 years, so the hot path never reaches it).
- `readonly record struct OffsetEstimate(long OffsetNs, long BoundNs, long RoundTripNs)` — offset is host clock minus client clock.
- `sealed class ClockOffsetEstimator(int capacity)`: `void Add(long t1, long t2, long t3, long t4)` (nanoseconds; t1 and t4 client, t2 and t3 host); `bool TryEstimate(long nowClientNs, out OffsetEstimate estimate)` — the lowest-round-trip sample with `t1 >= nowClientNs - 2_000_000_000`; with none in that window, the last estimate returned stays; false only before any sample. Written and read by one thread.
- `readonly record struct StageStats(int Count, long? P50Ns, long? P99Ns, long? MinNs, long? MaxNs)` and `static class Percentiles { static long NearestRank(ReadOnlySpan<long> sorted, double p); static StageStats Of(Span<long> values); }` — `NearestRank` is the value at index `ceil(p * n) - 1`; `Of` sorts in place; with no values every nullable is null.
- `sealed class FrameTimeline(uint frames, int deadlineMs)` (one record per frame number, preallocated; written by the client's receive and present threads, each method by one thread):
  - receive thread: `void HostInstants(uint frame, long captureNs, long encodedNs, long sentNs)` (first call per frame kept); `void Completed(uint frame, long receivedNs, OffsetEstimate? estimate)`; `void Decoded(uint frame, long decodedNs)`; `void DecodeFailed(uint frame)`;
  - present thread: `void Refreshed(long refreshNs, uint frame, bool isNew)`, one call per `RefreshEvent`, in order, with `refreshNs` the event's `Ticks` in client nanoseconds;
  - after both threads stopped: `TimelineSummary Summarize(EndCounts? end, uint requested)`.
  - A frame `Completed` with a null estimate takes, at `Summarize`, the first non-null estimate any frame received (spec section 7: frames completed before the first estimate use the first one); only when no frame has one is it `untimed`.
  - Refreshes are not stored: when a refresh shows a new frame, the timeline records that refresh's instant and the previous refresh's instant for the frame, and running counts of refreshes and repeats at that point; nothing grows with the session's length.
- `readonly record struct EndCounts(uint FramesSent, uint RingDrops, uint EncodeFailures, EndReason Reason)`.
- `sealed record TimelineSummary` with the six `StageStats` (`Encode`, `Send`, `Receive`, `Decode`, `Present`, `EndToEnd`), the delivery counts of spec section 9 (`Captured`, `Skipped`, `Dropped`, `RingDrops`, `EncodeFailed`, `LostInNetwork` as `long?`; `Shown`, `OnTime`, `Late`, `Untimed`, `DecodeFailed`, `Replaced`, `Refreshes`, `Duplicated` as `long`), `long TimingsReceived`, `OffsetEstimate? FinalEstimate`, `long? MaxBoundNs`, and `IReadOnlyList<FrameRecord> Frames`.
- `readonly record struct FrameRecord(uint Frame, long? CaptureNs, long? EncodedNs, long? SentNs, long? ReceivedNs, long? DecodedNs, long? PresentedNs, long? OffsetNs, string Class)` — instants in client nanoseconds; `Class` one of `onTime`, `late`, `untimed`, `ringDrops`, `encodeFailed`, `lostInNetwork`, `decodeFailed`, `replaced`.
- Classification (spec section 8): replaced = decoded with `Decoded` and never shown; lostInNetwork = `FramesSent` minus frames `Completed`; on time = shown at a refresh no later than the first refresh event at or after capture plus deadline, which holds exactly when the refresh before the showing one (none for the first) has an instant before capture plus deadline; duplicated and refreshes over the range from the refresh that showed the first shown frame through the one that showed the last, from the running counts recorded at those two refreshes.
- `sealed record HarnessReportModel` holding every field of spec section 9 (session fields, `clock`, `stages` from `TimelineSummary`, `delivery`, optional `frames`) and `static class HarnessReport { static void Write(Stream destination, HarnessReportModel model, bool frames); }` — one JSON object through `Utf8JsonWriter` (no reflection, not indented), field names exactly as spec section 9, `schema` first with `"doment-harness-report/1"`.

**`Doment.Protocol`** (namespace `Doment.Protocol.Skeleton`): `MessageType` gains `Timing = 8, Probe = 9, ProbeReply = 10`; `SkeletonMessage` gains `CaptureNs`, `EncodedNs`, `SentNs`, `T1`, `T2`, `T3` (`ulong`), `ProbeSequence` (`uint`) and `EncodeFailures` (`uint`, from End); writers `WriteTiming(Span<byte>, uint session, uint frameNumber, ulong captureNs, ulong encodedNs, ulong sentNs)` (36), `WriteProbe(Span<byte>, uint session, uint sequence, ulong t1)` (20), `WriteProbeReply(Span<byte>, uint session, uint sequence, ulong t1, ulong t2, ulong t3)` (36), `WriteEnd(Span<byte>, uint session, uint framesSent, uint ringDrops, uint encodeFailures, EndReason reason)` (21, reason at byte 20). Layouts as spec section 6; a length other than the total is `length`.

**`Doment.Simulation`** (public):

- `sealed class CodecFaults` with init properties `CodecStatus? StartStatus`, `CodecStatus? RestartStatus`, `long? LoseDeviceOnceAt`, `bool LoseDeviceAlways`, `long? InvalidDataFrom`, `long? InvalidDataTo` (inclusive frame numbers), and the "lost once" state, so it outlives a recreated instance; for the presenter, `LoseDeviceOnceAt` is a refresh index and the `InvalidData` range is unused.
- `sealed class SimulatedVideoFamily` with `long Released` (decoded frames released, by the decoder or the presenter).
- `sealed class SimulatedEncoder(IMonotonicClock clock, TimeSpan processing, CodecFaults? faults = null, bool recreated = false) : IVideoEncoder` — capabilities 256 x 256 at 120; accepts only `SimulatedCapture` surfaces; writes `SyntheticPattern.Fill` for the sequence; `recreated` selects `RestartStatus` over `StartStatus`.
- `sealed class SimulatedDecoder(IMonotonicClock clock, TimeSpan processing, SimulatedVideoFamily family, CodecFaults? faults = null, bool recreated = false) : IVideoDecoder` — capabilities 256 x 256; a bitstream of a length other than `w * h * 4` is `InvalidData`.
- `sealed class SimulatedPresenter(IMonotonicClock clock, SimulatedVideoFamily family, uint anchor, CodecFaults? faults = null, bool recreated = false) : IFramePresenter` — capabilities 10 to 360 Hz; the grid, the anchor restart, `Submit` stamps and the lock of spec section 4.

**`Doment.Worker`**: `enum MediaStartStatus { Ok, Unavailable, Unsupported }`; `IMediaLink.Start(CaptureFormat format, uint frames)` returns it; `IMediaLink` gains `long EncodeFailures { get; }`; `MediaRing.Publish(in RingSlot slot, uint frameNumber, int length, bool first, bool last, long captureTicks, long encodedTicks)`, `void Abandon(in RingSlot slot)`; `RingLease` gains `long CaptureTicks`, `long EncodedTicks`; `MediaWorker(Func<IFrameCapture> captures, Func<IVideoEncoder> encoders, IMonotonicClock clock, MediaRing ring, CaptureFormat format, uint frames)` with `MediaStartStatus Start()` and `long EncodeFailures`; `InProcessWorkerLink(Func<IFrameCapture> captures, Func<IVideoEncoder> encoders, IMonotonicClock clock)`. Start mapping per spec section 4.

**`Doment.Host`:** close line `session <id hex> close peer <addr:port> frames <sent> ringDrops <n> encodeFailed <n> recreated <n> rejected <n> end <...> worker <reason>`; End carries `EncodeFailures`; one Timing per sent frame after its last fragment; ProbeReply per spec section 6; a Probe counts as liveness. `HostEndpoint` gains `long? ReceiveSteadyAllocatedBytes` (A13).

**`Doment.Client`:** `ClientSession(IDatagramSocket socket, IPEndPoint host, StreamParameters requested, IFrameSink sink, Func<IVideoDecoder> decoders, Func<IFramePresenter> presenters, PresentOptions present, IMonotonicClock clock, TimeSpan timeout)`, `sealed record PresentOptions(int RefreshHz, int DeadlineMs)`; `ClientResult` gains `HarnessReportModel Report` and `string? Failure` (`decoder <status>` or `presenter <status>`, the exit-6 message); exit order 2, 6, 4, 5, 3, 1, 0; `ClientSession` gains `FrameTimeline Timeline` (read after `Run` returns; from Task 14), `long? MainSteadyAllocatedBytes` and `long? PresentSteadyAllocatedBytes` (A13).

**`SteadyAllocatedBytes` properties:** as the walking skeleton defined them — the owning thread reads its own `GC.GetAllocatedBytesForCurrentThread()` at its 100th and 1,100th unit and stores the difference, null until then. Units: frames for the worker, sender and receive threads; refreshes for the present thread. The host's receive thread and the client's main thread handle too few datagrams of their own (a Probe every 200 ms), so each reads its counter at its first loop iteration after the session's 100th and 1,100th frame, as counted by a `Volatile` frame counter the sender (host) or the receive thread (client) publishes.

**Commands** (simulation builds; spec sections 6 and 9): the two usage lines of spec section 6 verbatim; `listen --encode-ms <0-100>`; `connect` options `--duration <1-3600>`, `--refresh <10-360>`, `--deadline-ms <1-1000>`, `--decode-ms <0-8>`, `--report <path>`, `--report-frames`; `connect` passes `fps / 2` (integer division) as the presenter's anchor; the report written to `<path>.tmp` and renamed; exit 6 prints `Failure` on standard error.

**Bench:** node field `clockOffsetSeconds` (integer 0 to 1,000,000); non-zero runs the node under `unshare --net --time --monotonic <n>`; error message `must be an integer from 0 to 1000000` at JSON path `$.nodes[<i>].clockOffsetSeconds`; prerequisite name `time namespaces (unshare --time --monotonic)`, exit 4; `Prerequisites.Check(bool timeNamespaces)` returns null or the message, and with `timeNamespaces` true the launch line's inner check also runs `unshare --time --monotonic 1 true`.

**Runner:** `bash tools/harness.sh run <scenario> --out <dir>`; usage line `usage: tools/harness.sh run <scenario> --out <dir>` on standard error with exit 2; scenarios `tools/harness/clean.json` and `tools/harness/offset.json`; clients write `report.json` in their node directory.

## Assumptions (evidence)

- A node's monotonic clock under `unshare --time --monotonic <n>`, nested in the bench's launch namespaces, reads `n` seconds ahead, as root and as `nobody`, and .NET's `Stopwatch` sees it: spec section 2's probes, this host, 2026-11-28.
- The bench's round trip and one-way delays on a clean network, which bound A3's `maxBoundNs` (2 ms, owner-confirmed provisional): unverified — Task 1 verifies it with the bench's `probe send` and `echo`, both nodes sharing one monotonic clock, so each one-way delay is read directly.
- The spread of steady-state arrivals around the anchor frame and the `replaced` count before and after the anchor (A18): the spec's riskiest assumption asks the first task to measure them, but only the built pipeline can, so: unverified — Task 18 verifies it, with ten runs of `tools/harness/clean.json` recorded.
- `Utf8JsonWriter` with default options writes no spaces, so the report holds the literal `"schema":"doment-harness-report/1"` that `tools/harness.sh` checks: documentation, https://learn.microsoft.com/dotnet/api/system.text.json.jsonwriteroptions.indented (default false); Task 11's test pins it.
- `System.Threading.Lock` `Enter` and `Exit` do not allocate: documentation, https://learn.microsoft.com/dotnet/api/system.threading.lock ; A13's present-thread and receive-thread measurements (Task 17) check it.
- The full suite (`bash build/check.sh && bash build/ci.sh acceptance`) took 5,081 s at 6af19d1 (`.dforge/suites.tsv`), so the Task check is rule 4.
- A21 (CI `check` on both `doment-linux` machines and the `acceptance` job) needs a push, which an auto run never performs; no task covers it, and finishing lists it among the spec's `demo` statements for the owner after the merge. Register row 1 keeps A21 in its Acceptance cell, so finishing marks the row `verify`.
- Task 7 has `HostSession` pass the link's `EncodeFailures` into End, which is 0 until Task 9 counts encode failures; the interface exists from Task 6, so no intermediate constant is written.

- Executability scored 13 (borderline) in review round 2, the last round the cap allows; its three Important findings (Task 14's two estimate and Timing contracts, Task 9's End assertion) and the Minor ones were fixed after it, so the plan executes with those fixes unreviewed by a further round.

## Task index

1. Bench clock offset and lateness measurement
2. Seam declarations and the capture timestamp
3. Simulated encoder and decoder
4. Simulated presenter
5. Timing, Probe and ProbeReply on the wire
6. Media start status and encode failures on the link
7. End carries encode failures
8. Ring stamps and abandon
9. Encoder in the media worker
10. Host Timing and probe replies
11. Clock offset estimator
12. Frame timeline, delivery and percentiles
13. Harness report writer
14. Client probes and Timing
15. Client decode and present path
16. Connect and listen options and the report file
17. Steady-state allocation with timing
18. Harness scenarios and end-to-end runs
19. Harness runner and build suite
20. Architecture record and test time

---

### Task 1: Bench clock offset and lateness measurement

**Files:**
- Modify: `tools/Doment.Bench/Scenario.cs` (`NodeSpec` gains `int ClockOffsetSeconds`), `tools/Doment.Bench/ScenarioLoader.cs` (the node reader), `tools/Doment.Bench/Nodes.cs` (the `unshare --net` launch argv), `tools/Doment.Bench/Prerequisites.cs`
- Test: `tests/Doment.Bench.Tests/ScenarioTests.cs`, `tests/Doment.Bench.Tests/NodeTests.cs`, `tests/Doment.Bench.Tests/LaunchTests.cs`

**Interfaces:**
- Consumes: none
- Produces: Contracts "Bench"

**Depends on:** none

**Evaluation:** files 2 - spec 2 - coupling 1 - risk 1 = 6

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Bench.Tests/ScenarioTests.cs::ClockOffsetSecondsBounds` (unit, theory): a node with `clockOffsetSeconds` `-1`, `1.5`, `"5"` and `1000001` each loads as a `ScenarioError` with path `$.nodes[0].clockOffsetSeconds` and message `must be an integer from 0 to 1000000`; `0`, `5` and an absent field load with `ClockOffsetSeconds` 0, 5 and 0; fails today because the field is unknown.
- `tests/Doment.Bench.Tests/NodeTests.cs::ClockOffsetShiftsMonotonic` (integration, a bench run like the existing `NodeTests` runs): a node `["cat","/proc/self/timens_offsets"]` with `clockOffsetSeconds` 5 logs a line matching `^monotonic\s+5\s+0$`; a second node without the field logs `monotonic` with offset 0; fails today because the launch ignores the field.
- `tests/Doment.Bench.Tests/LaunchTests.cs::TimeNamespacePrerequisite` (integration): `Prerequisites.Check(timeNamespaces: true)` returns null on this host; with `PATH` led by a stub `unshare` that exits 1 when one of its arguments is exactly `--time` and otherwise `exec`s the real one, `Check(true)` returns a message containing `time namespaces (unshare --time --monotonic)` and `Check(false)` returns null; a bench run of a scenario with an offset node under that stub exits 4 naming it on standard error; fails today because `Check` takes no argument.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Bench.Tests -c Release -- --filter-method "*ClockOffset*"`
Expected: FAIL to build (`ClockOffsetSeconds` undefined).

- [ ] **Step 3: Implement**

1. `NodeSpec` gains `int ClockOffsetSeconds` (default 0); `ScenarioLoader` reads `clockOffsetSeconds` as a JSON integer only (a number with a fraction or a string is an error), bounds 0 to 1,000,000, error text and path per Contracts "Bench".
2. In `Nodes.cs`, the node argv `["unshare", "--net", "--", "sh", "-c", ...]` becomes `["unshare", "--net", "--time", "--monotonic", "<n>", "--", ...]` when `ClockOffsetSeconds` is not 0; nothing else changes.
3. `Prerequisites.Check(bool timeNamespaces)` per Contracts "Bench": the caller passes true when any node has a non-zero offset; the launch line then carries `inner --check --time-namespaces`, whose inner bench also runs `unshare --time --monotonic 1 true` and on failure prints the named message on standard error, so `Check` returns a message containing it, which the bench prints with exit 4 as it does for its other prerequisites.
4. Measure the clean network, for Task 18's bounds, with throwaway scenario files in the scratchpad (seed 1, one network `10.0.0.0/24`, `timeoutSeconds` 120, each run under `timeout 180 bash tools/bench.sh run <file> --out <dir>`):
   - round trip: node `a` (`10.0.0.1`) runs `probe echo --port 9400`; node `b` (`10.0.0.2`, waited) runs `probe send --to 10.0.0.1:9400 --count 300 --size 64 --interval-us 200000 --listen-ms 2000 --out rtt.tsv` (the Probe exchange's rate, 60 s); the round trip is each reply's receive time minus its `sent` line's time;
   - one-way, under load: node `a` runs `probe recv --port 9400 --out up.tsv` and `probe send --to 10.0.0.2:9401 --count 300 --size 64 --interval-us 200000 --out down-sent.tsv`; node `b` runs `probe recv --port 9401 --out down.tsv` and `probe send --to 10.0.0.1:9400 --count 300 --size 64 --interval-us 200000 --out up-sent.tsv`; node `c` (`10.0.0.3`, the waited node) sends the clean scenario's rate towards `b` for the whole run (`probe send --to 10.0.0.2:9402 --count 50400 --size 1200 --interval-us 1190`, 60 s); each `recv` line's `recvUs` minus its `SendUs` is that direction's one-way delay (the nodes share one clock). Two commands on one node run as one `sh -c '... & ...; wait'`.
   Record the round trip's and each direction's minimum, median, p99 and maximum, the first five probes' largest half round trip, the commands and the date in this plan's `## Measurements` section (Task 1 rows). If that largest half round trip exceeds 2 ms, record it and raise a ruling on A3's bound before Task 18.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Bench.Tests -c Release`
Expected: PASS, the whole project.

- [ ] **Step 5: Commit**

```bash
git add tools/Doment.Bench tests/Doment.Bench.Tests docs/dforge/plans/2026-11-28-measurement-harness.md
git commit -m "feat(bench): add per-node clock offset"
```

### Task 2: Seam declarations and the capture timestamp

**Files:**
- Create: `src/Doment.Core/Seams/IVideoEncoder.cs`, `src/Doment.Core/Seams/IVideoDecoder.cs`, `src/Doment.Core/Seams/IFramePresenter.cs`, `src/Doment.Core/Seams/VideoTypes.cs`
- Modify: `src/Doment.Core/Seams/IFrameCapture.cs` (`CapturedFrame`), `src/Doment.Simulation/SimulatedCapture.cs` (`WaitFrame` sets `Timestamp`)
- Test: `tests/Doment.Simulation.Tests/SimulatedCaptureTests.cs`

**Interfaces:**
- Consumes: none
- Produces: Contracts "Seams"

**Items:** 3

**Depends on:** none

**Evaluation:** files 1 - spec 1 - coupling 3 - risk 2 = 7

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Simulation.Tests/SimulatedCaptureTests.cs::TimestampIsDueTick` (unit, `ManualClock`, 60 fps): each returned frame's `Timestamp` equals `screen.Due(frame.Sequence)`, for consecutive frames and for the frame returned after the clock is advanced past three due ticks (a skip); fails today because `CapturedFrame` has no `Timestamp`.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Simulation.Tests -c Release -- --filter-method "*TimestampIsDueTick*"`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. Declare the seam types of Contracts "Seams" verbatim from spec section 4, one interface per file and the value types and enums in `VideoTypes.cs`; each `Stop` and `Release` keeps the `CA1716` suppression pattern `IFrameCapture.cs` uses where the analyzer asks for it.
2. `CapturedFrame` gains `long Timestamp` as its second positional member; `SimulatedCapture.WaitFrame` passes `screen.Due(sequence)`; no other construction exists (checked by Fable, round 2).

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Simulation.Tests -c Release && timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Core/Seams src/Doment.Simulation/SimulatedCapture.cs tests/Doment.Simulation.Tests
git commit -m "feat(core): declare encode, decode and present seams"
```

### Task 3: Simulated encoder and decoder

**Files:**
- Create: `src/Doment.Simulation/SimulatedEncoder.cs`, `src/Doment.Simulation/SimulatedDecoder.cs`, `src/Doment.Simulation/CodecFaults.cs`, `src/Doment.Simulation/SimulatedVideoFamily.cs`
- Create: `tests/Doment.Core.Tests/VideoEncoderContract.cs`, `tests/Doment.Core.Tests/VideoDecoderContract.cs`
- Create: `tests/Doment.Simulation.Tests/SimulatedEncoderTests.cs`, `tests/Doment.Simulation.Tests/SimulatedDecoderTests.cs`
- Modify: `tests/Doment.Simulation.Tests/Doment.Simulation.Tests.csproj` (linked `<Compile Include="../Doment.Core.Tests/VideoEncoderContract.cs" />` and `VideoDecoderContract.cs`, as `FrameCaptureContract.cs` is linked)

**Interfaces:**
- Consumes: Contracts "Seams"
- Produces: Contracts "`Doment.Simulation`" — `CodecFaults`, `SimulatedVideoFamily`, `SimulatedEncoder`, `SimulatedDecoder`

**Items:** 3

**Depends on:** Task 2

**Evaluation:** files 1 - spec 2 - coupling 1 - risk 1 = 5

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Core.Tests/VideoEncoderContract.cs` (abstract, factory `Func<IVideoEncoder>` plus a frame source) and `VideoDecoderContract.cs` (abstract, factory `Func<IVideoDecoder>`), the cases of spec section 4 "Contract suites", each a test method: `Start` beyond `Capabilities` returns `Unsupported`; `Encode` into a destination one byte too small returns `Unsupported`; no call throws for any status; `Dispose` works after each status; `Encode` (and `Decode` with `Release`) allocate 0 bytes over 1,000 calls after 100 warm-up calls, read on the test thread. They run through the derived classes below.
- `tests/Doment.Simulation.Tests/SimulatedEncoderTests.cs::SimulatedEncoderContract` (derives the encoder contract): passes; and its own cases: on a `ManualClock` `Encode` returns exactly `processing` after the call began and writes bytes equal to `SyntheticPattern.Fill` for the frame's sequence; a `CapturedFrame` with another `IFrameSurface` returns `Unsupported`; `CodecFaults` `LoseDeviceOnceAt` 10 returns `DeviceLost` once at sequence 10 and not again from a new instance sharing the faults; `LoseDeviceAlways` returns `DeviceLost` on every call; `InvalidDataFrom` 5 `InvalidDataTo` 7 returns `InvalidData` for 5, 6, 7 only; `StartStatus` `Unavailable` and, with `recreated: true`, `RestartStatus` `Unavailable` are returned by `Start`; fails today because the types do not exist.
- `tests/Doment.Simulation.Tests/SimulatedDecoderTests.cs::SimulatedDecoderContract` (derives the decoder contract): passes; and: `Decode` returns exactly `processing` after the call began, a `DecodedFrame` with the given frame number and size; a bitstream of the wrong length returns `InvalidData`; the same fault cases as the encoder; each `Release` raises `SimulatedVideoFamily.Released` by 1; fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Simulation.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `CodecFaults` and `SimulatedVideoFamily` per Contracts; the "lost once" flag lives on `CodecFaults`.
2. `SimulatedEncoder` and `SimulatedDecoder` per Contracts and spec section 4: processing time waits on the injected clock with `WaitUntil(start + processing)`; statuses, never exceptions; no allocation on the hot calls (the decoded surface is one instance per decoder).

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Simulation.Tests -c Release && timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Simulation tests/Doment.Core.Tests tests/Doment.Simulation.Tests
git commit -m "feat(simulation): add simulated encoder and decoder"
```

### Task 4: Simulated presenter

**Files:**
- Create: `src/Doment.Simulation/SimulatedPresenter.cs`
- Create: `tests/Doment.Core.Tests/FramePresenterContract.cs`, `tests/Doment.Simulation.Tests/SimulatedPresenterTests.cs`
- Modify: `tests/Doment.Simulation.Tests/Doment.Simulation.Tests.csproj` (a linked `<Compile Include="../Doment.Core.Tests/FramePresenterContract.cs" />`)

**Interfaces:**
- Consumes: Contracts "Seams"; "`Doment.Simulation`" — `SimulatedDecoder`, `SimulatedVideoFamily`, `CodecFaults`
- Produces: Contracts "`Doment.Simulation`" — `SimulatedPresenter`

**Items:** 3

**Depends on:** Task 3

**Evaluation:** files 1 - spec 2 - coupling 1 - risk 3 = 7
**Lenses:** lang-csharp

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Core.Tests/FramePresenterContract.cs` (abstract, family factory returning a decoder, a presenter and a released-count reader): `Start` with a refresh rate outside `Capabilities` returns `Unsupported`; one event per refresh in index order; the newest submitted frame is shown; a refresh with no new frame has `IsNew` false; a frame submitted at or below the shown one is not shown and is released; `Submit` on one thread and `WaitRefresh` on another for 1,000 refreshes (refresh 360, `SystemClock`) keep events in order and the released count equals the submitted count after `Dispose`; `Submit` and `WaitRefresh` allocate 0 bytes after warm-up.
- `tests/Doment.Simulation.Tests/SimulatedPresenterTests.cs::SimulatedPresenterContract` (derives it, anchor 0): passes; fails today because `SimulatedPresenter` does not exist.
- `tests/Doment.Simulation.Tests/SimulatedPresenterTests.cs::GridAnchoredOnFirstSubmit` (unit, `ManualClock`, 60 Hz, anchor 0): `WaitRefresh` before any `Submit` returns `Timeout`; after a `Submit` at `t`, refresh `i` has `Ticks` `t + (i + 0.5) * Frequency / 60`; a frame submitted after a refresh's instant is not shown at that refresh; fails today for the same reason.
- `tests/Doment.Simulation.Tests/SimulatedPresenterTests.cs::GridRestartsAtAnchor` (unit, `ManualClock`, 60 Hz, anchor 30): frames 0 to 29 submitted on the first grid, frame 30 submitted at `S`: the refreshes at or before `S` keep their indices, none of the first grid after `S` is returned, the next refresh has index `k + 1` and `Ticks` `S + 0.5 * T`, then `S + (j + 0.5) * T`; and a run whose first submitted frame is 30 behaves exactly as anchor 0; fails today for the same reason.
- `tests/Doment.Simulation.Tests/SimulatedPresenterTests.cs::Faults` (unit): `LoseDeviceOnceAt` 5 makes refresh 5's `WaitRefresh` return `DeviceLost` once; `LoseDeviceAlways` on every call; `StartStatus` and `RestartStatus` as for the codecs; fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Simulation.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `SimulatedPresenter` per Contracts and spec section 4 "Presenter", "The simulated refresh grid", "The anchor" and "Threads": one `System.Threading.Lock` guards the submitted frames and their stamps; `Submit` stamps under it; `WaitRefresh` waits on the clock for the next refresh instant, then resolves the refresh under the same lock from the frames stamped at or before that instant; replaced frames are released to the family; nothing allocates per call.
2. The restart is computed on the timeline exactly as spec section 4 defines it, with `k` the last first-grid index at or before `S`.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Simulation.Tests -c Release && timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: PASS, three runs in a row for the two-thread case.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Simulation tests/Doment.Core.Tests tests/Doment.Simulation.Tests
git commit -m "feat(simulation): add simulated presenter"
```

### Task 5: Timing, Probe and ProbeReply on the wire

**Files:**
- Modify: `src/Doment.Protocol/Skeleton/Messages.cs`, `src/Doment.Protocol/Skeleton/SkeletonParser.cs`, `src/Doment.Protocol/Skeleton/SkeletonWriter.cs`
- Test: `tests/Doment.Protocol.Tests/ParserTests.cs`, `tests/Doment.Protocol.Tests/WriterTests.cs`, `tests/Doment.Protocol.Tests/walking-skeleton.acceptance.cs` (type-8 cases to 11; random-bytes types 0 to 11 steered, 1 to 10 accepted), `tests/Doment.Host.Tests/walking-skeleton.acceptance.cs` and `tests/Doment.Client.Tests/walking-skeleton.acceptance.cs` (`type` cases from 9 to 11)

**Interfaces:**
- Consumes: none
- Produces: Contracts "`Doment.Protocol`" — `Timing`, `Probe`, `ProbeReply` and their writers and fields

**Items:** 1

**Depends on:** none

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 1 = 6

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Protocol.Tests/WriterTests.cs::TimingProbeReplyRoundTrip` (unit, theory over the three types): each writer returns its total (36, 20, 36); the parser returns `None`, the type, the session and every field written (including `ulong` values above 2^63); fails today because the writers do not exist.
- `tests/Doment.Protocol.Tests/ParserTests.cs::NewTypesWrongLength` (unit, theory): each of the three, one byte shorter and one byte longer, returns `Length`; type 11 returns `Type`; fails today because types 8 to 10 are unknown (`Type`).
- `tests/Doment.Protocol.Tests/walking-skeleton.acceptance.cs` random-bytes case (A10): 100,000 seeded datagrams, lengths 0 to 1,300, types steered over 0 to 11, each returns a message with a type from 1 to 10 or a rejection, never throws; fails today because its steering stops at 8 and a parsed type 8 is not possible yet.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Protocol.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `MessageType` gains the three types; `SkeletonMessage` the fields of Contracts; the parser reads them with `BinaryPrimitives` and checks each total; the writers per Contracts.
2. Apply the walking skeleton adaptations this task owns (Files): unknown-type cases use 11, the random-bytes case's ranges; nothing else in those files changes.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Protocol.Tests -c Release && timeout 900 dotnet test --project tests/Doment.Host.Tests -c Release && timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Protocol tests/Doment.Protocol.Tests tests/Doment.Host.Tests tests/Doment.Client.Tests
git commit -m "feat(protocol): add timing and probe messages"
```

### Task 6: Media start status and encode failures on the link

**Files:**
- Modify: `src/Doment.Worker/IMediaLink.cs`, `src/Doment.Worker/InProcessWorkerLink.cs` (maps the capture's start status; `EncodeFailures` reads the worker's, 0 today), `src/Doment.Host/HostEndpoint.cs` (the Busy mapping in the Hello handler)
- Modify (signature updates, no assertion changed): `tests/Doment.Host.Tests/FakeMediaLink.cs` (its constructor takes a `MediaStartStatus`), its callers in `tests/Doment.Host.Tests/HostEndpointTests.cs` (the `Track(fakes, CaptureStatus...)` calls), `tests/Doment.Client.Tests/SlowLink.cs`, `SlowLink` and `FakeLink` in `tests/Doment.Client.Tests/walking-skeleton.acceptance.cs` and their callers there, the `link.Start` expectations in `tests/Doment.Worker.Tests`

**Interfaces:**
- Consumes: none
- Produces: Contracts "`Doment.Worker`" — `MediaStartStatus`, `IMediaLink.Start`, `IMediaLink.EncodeFailures`

**Items:** 1

**Depends on:** none

**Evaluation:** files 1 - spec 1 - coupling 3 - risk 2 = 7

- [ ] **Step 1: No new test, because the start statuses keep their meaning and existing tests catch a wrong mapping: `tests/Doment.Host.Tests/HostEndpointTests.cs::HelloRules` (cases `UnavailableGetsBusy3` and `UnsupportedGetsBusy2`), and the A26 cases in `tests/Doment.Client.Tests/walking-skeleton.acceptance.cs`**

- [ ] **Step 2: Run the existing tests before the change**

Run: `timeout 900 dotnet test --project tests/Doment.Host.Tests -c Release && timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release`
Expected: PASS (baseline).

- [ ] **Step 3: Implement**

1. `MediaStartStatus` and the two `IMediaLink` members per Contracts; `InProcessWorkerLink.Start` maps the capture's `CaptureStatus` (`Unavailable`, `DeviceLost` to `Unavailable`; `Unsupported` to `Unsupported`) until Task 9 adds the encoder.
2. `HostEndpoint` answers `Unsupported` with Busy 2 and `Unavailable` with Busy 3, as today.
3. The listed fakes return `MediaStartStatus` and expose `EncodeFailures` (0 unless a test sets it).

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Host.Tests -c Release && timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release && timeout 900 dotnet test --project tests/Doment.Worker.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Worker src/Doment.Host tests/Doment.Host.Tests tests/Doment.Client.Tests tests/Doment.Worker.Tests
git commit -m "refactor(worker): return a media start status"
```

### Task 7: End carries encode failures

**Files:**
- Modify: `src/Doment.Protocol/Skeleton/Messages.cs`, `SkeletonParser.cs`, `SkeletonWriter.cs` (End, 21 bytes), `src/Doment.Host/HostSession.cs` (End and the close line), `src/Doment.Client/ClientSession.cs` (the `End` call reads the new field)
- Modify (adaptations, spec section 6): `tests/Doment.Protocol.Tests/WriterTests.cs`, `tests/Doment.Protocol.Tests/walking-skeleton.acceptance.cs` (`end-reason`, `length:end of 20` and `of 22`), `tests/Doment.Host.Tests/walking-skeleton.acceptance.cs` (`end-reason`), `tests/Doment.Client.Tests/walking-skeleton.acceptance.cs` (`EndOf`, `end-reason`, A26's reason read), `tests/Doment.EndToEnd.Tests/walking-skeleton.acceptance.cs` (A20's End wait and reason read), `tests/Doment.Host.Tests/HostEndpointTests.cs` (the pinned close line), every `WriteEnd` caller in `tests/Doment.Protocol.Tests/ParserTests.cs` and `tests/Doment.Client.Tests/ClientSessionTests.cs`

**Interfaces:**
- Consumes: Contracts "`Doment.Worker`" — `IMediaLink.EncodeFailures`
- Produces: Contracts "`Doment.Protocol`" — `WriteEnd`, `EncodeFailures`; Contracts "`Doment.Host`" — the close line

**Items:** 1

**Depends on:** Task 6

**Evaluation:** files 1 - spec 1 - coupling 3 - risk 2 = 7

- [ ] **Step 1: Extend the test `tests/Doment.Protocol.Tests/WriterTests.cs::EndRoundTrip`**

- `tests/Doment.Protocol.Tests/WriterTests.cs::EndRoundTrip` (unit): `WriteEnd` returns 21, the reason is at byte 20, and the parser returns `FramesSent`, `RingDrops`, `EncodeFailures` and `End` as written; fails today because End is 17 bytes with no encode-failure field.
- `tests/Doment.Host.Tests/HostEndpointTests.cs` close-line case (unit): with a fake link whose `EncodeFailures` is 3, the close line is `session 0a0b0c0d close peer 10.0.0.2:40000 frames 30 ringDrops 0 encodeFailed 3 recreated 0 rejected 0 end bye worker done`, and the client side of the pair reads `EncodeFailures` 3 from End; fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Protocol.Tests -c Release`
Expected: FAIL to build (`WriteEnd` arity).

- [ ] **Step 3: Implement**

1. End's layout per Contracts; `HostSession` writes `_link.EncodeFailures` into End and `encodeFailed <n>` into the close line between `ringDrops` and `recreated`.
2. Apply the adaptations in Files exactly as spec section 6 lists them; no other assertion changes.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Protocol.Tests -c Release && timeout 900 dotnet test --project tests/Doment.Host.Tests -c Release && timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release && timeout 1200 dotnet test --project tests/Doment.EndToEnd.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Protocol src/Doment.Host src/Doment.Client tests
git commit -m "feat(protocol): carry encode failures in End"
```

### Task 8: Ring stamps and abandon

**Files:**
- Modify: `src/Doment.Worker/MediaRing.cs` (`Publish`, `RingLease`, `Abandon`), `src/Doment.Worker/MediaWorker.cs` (its `Publish` call passes `frame.Timestamp` and the clock reading after `ReadPixels`; Task 9 replaces the read-back)
- Modify (signature updates): every `MediaRing.Publish` call in `tests/Doment.Worker.Tests` (including `walking-skeleton.acceptance.cs`), `tests/Doment.Host.Tests/FakeMediaLink.cs`, and the fake links of `tests/Doment.Client.Tests`
- Test: `tests/Doment.Worker.Tests/MediaRingTests.cs`

**Interfaces:**
- Consumes: Contracts "Seams" — `CapturedFrame.Timestamp`
- Produces: Contracts "`Doment.Worker`" — `Publish`, `Abandon`, `RingLease.CaptureTicks`, `RingLease.EncodedTicks`

**Items:** 1

**Depends on:** Task 2

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 2 = 7

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Worker.Tests/MediaRingTests.cs::LeaseCarriesTicks` (unit): a slot published with capture ticks 100 and encoded ticks 250 is taken with `CaptureTicks` 100 and `EncodedTicks` 250; fails today because `Publish` takes no ticks.
- `tests/Doment.Worker.Tests/MediaRingTests.cs::AbandonReturnsSlot` (unit): acquire all 8 slots, abandon one: the next `TryAcquire` succeeds, no drop is counted, the consumer never sees the abandoned slot, and 100 acquire-abandon cycles leave 8 slots acquirable; fails today because `Abandon` does not exist.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Worker.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `MediaRing` stores the two tick values per slot beside the frame number; `Abandon` moves a slot in the `Writing` state back to the free list under the ring's lock, allocating nothing.
2. `MediaWorker`'s publish passes `frame.Timestamp` and `clock.Now`; the worker takes `SystemClock.Instance` until Task 9 injects the clock.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Worker.Tests -c Release && timeout 900 dotnet test --project tests/Doment.Host.Tests -c Release && timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Worker tests/Doment.Worker.Tests tests/Doment.Host.Tests tests/Doment.Client.Tests
git commit -m "feat(worker): stamp ring slots and allow abandon"
```

### Task 9: Encoder in the media worker

**Files:**
- Modify: `src/Doment.Worker/MediaWorker.cs`, `src/Doment.Worker/InProcessWorkerLink.cs`
- Modify (construction sites): `src/Doment.Agent/ListenCommand.cs` (an encoder factory of `SimulatedEncoder` with processing 0 until Task 16), every `InProcessWorkerLink` and `MediaWorker` construction in `tests/Doment.Worker.Tests`, `tests/Doment.Host.Tests` and `tests/Doment.Client.Tests`, and every `worker.Start()` assertion against `CaptureStatus` (`tests/Doment.Worker.Tests/MediaWorkerTests.cs`, `tests/Doment.Worker.Tests/walking-skeleton.acceptance.cs`, `tests/Doment.Client.Tests/walking-skeleton.acceptance.cs`), which expects the matching `MediaStartStatus`
- Modify (adaptation): `tests/Doment.Worker.Tests/MediaWorkerTests.cs` (`EndReasons("NoPixelReadback")` replaced), the A26 Busy-2 case without `IPixelReadback` in `tests/Doment.Client.Tests/walking-skeleton.acceptance.cs`
- Test: `tests/Doment.Worker.Tests/MediaWorkerTests.cs`, `tests/Doment.Host.Tests/HostAssemblyTests.cs`, `tests/Doment.Host.Tests/HostEndpointTests.cs`

**Interfaces:**
- Consumes: Contracts "Seams"; "`Doment.Simulation`" — `SimulatedEncoder`, `CodecFaults`; "`Doment.Worker`" — `Publish`, `Abandon`, `MediaStartStatus`
- Produces: Contracts "`Doment.Worker`" — `MediaWorker`, `InProcessWorkerLink` constructors, `EncodeFailures`

**Items:** 1, 3

**Depends on:** Task 3, Task 6, Task 8

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 2 = 7

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Worker.Tests/MediaWorkerTests.cs::EncodesIntoSlots` (unit, `ManualClock`, encoder processing 3 ms): 30 frames arrive each matching `SyntheticPattern` for its number, with `CaptureTicks` equal to the screen's due tick and `EncodedTicks` equal to `CaptureTicks` plus at least 3 ms of ticks (A9); fails today because `MediaWorker` takes no encoder.
- `tests/Doment.Worker.Tests/MediaWorkerTests.cs::EncoderFailureOutcomes` (unit, theory, A8): `StartStatus` `Unsupported` makes `InProcessWorkerLink.Start` return `Unsupported`, `Unavailable` and `DeviceLost` return `Unavailable`; `LoseDeviceOnceAt` 10 recreates the encoder, `Recreations` is 1 and the stream ends `Done`; `LoseDeviceAlways` ends `DeviceLost` after three encodes; `RestartStatus` `Unavailable` after a loss ends `DeviceLost`; `InvalidDataFrom` 0 `InvalidDataTo` 99 on a 200-frame stream gives `EncodeFailures` 100 and leaves all 8 slots acquirable after the stream; fails today for the same reason.
- `tests/Doment.Host.Tests/HostAssemblyTests.cs` (A19, A8): `Doment.Host`'s metadata references no `IVideoEncoder` (added to the existing `IFrameCapture`, `InProcessWorkerLink` and `Doment.Simulation` check), and `Doment.Worker`'s metadata references no `IPixelReadback`; fails today because the worker references `IPixelReadback`.
- `tests/Doment.Client.Tests/walking-skeleton.acceptance.cs` A26's Busy-2 case: an encoder whose `Start` returns `Unsupported` gives Busy 2 and the client exits 5; fails today because the case uses a capture without `IPixelReadback`.
- `tests/Doment.Host.Tests/HostEndpointTests.cs::EncoderFaultsReachClient` (integration, `HostHarness` over `InProcessWorkerLink` with a `SimulatedScreen` and `SimulatedEncoder`, the `ScriptedClient` parsing what it receives, A8): an encoder lost once at frame 10 gives a close line with `recreated 1` and every reassembled frame matches `SyntheticPattern`; an encoder returning `InvalidData` for frames 0 to 99 of 200 gives a close line with `encodeFailed 100` and an End whose `EncodeFailures` is 100; fails today because the worker has no encoder.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Worker.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `MediaWorker` per spec section 4 "Failure outcomes" (worker bullet): start the capture, then the encoder; for each frame acquire a slot, `Encode` into it, on `Ok` publish with `frame.Timestamp` and the clock reading after `Encode`, else `Abandon` and count `EncodeFailures`; on `DeviceLost` recreate from the factory, its own three-in-a-row count reset only by an `Ok` encode; a recreated encoder whose `Start` is not `Ok` ends `device-lost`; recreations add to `Recreations`; `IPixelReadback` is no longer used.
2. `InProcessWorkerLink` takes the encoder factory and the clock, maps both start statuses per spec section 4, and exposes the worker's `EncodeFailures`.
3. Update the construction sites in Files; `ListenCommand` builds `SimulatedEncoder(SystemClock.Instance, TimeSpan.Zero)` per session.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Worker.Tests -c Release && timeout 900 dotnet test --project tests/Doment.Host.Tests -c Release && timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Worker src/Doment.Agent tests/Doment.Worker.Tests tests/Doment.Host.Tests tests/Doment.Client.Tests
git commit -m "feat(worker): encode frames through IVideoEncoder"
```

### Task 10: Host Timing and probe replies

**Files:**
- Create: `src/Doment.Core/Timing/Nanoseconds.cs`, `tests/Doment.Core.Tests/NanosecondsTests.cs`
- Modify: `src/Doment.Host/HostSession.cs` (`Stream`: Timing after the last fragment), `src/Doment.Host/HostEndpoint.cs` (the receive loop: Probe)
- Test: `tests/Doment.Host.Tests/HostEndpointTests.cs`

**Interfaces:**
- Consumes: Contracts "`Doment.Protocol`" — `WriteTiming`, `Probe`, `WriteProbeReply`; "`Doment.Worker`" — `RingLease` ticks
- Produces: Contracts "`Doment.Core.Timing`" — `Nanoseconds`; Contracts "`Doment.Host`" — Timing and ProbeReply behaviour

**Items:** 1

**Depends on:** Task 5, Task 8

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 2 = 7

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Core.Tests/NanosecondsTests.cs::FromTicks` (unit, theory): frequency 1,000,000,000 returns the ticks; frequency 10,000,000 and ticks 12,345 return 1,234,500; ticks `long.MaxValue / 1_000_000_000 * 3` at frequency 3 return `long.MaxValue / 1_000_000_000 * 1_000_000_000` exactly (the product overflows `long` but not `Int128`); ticks `long.MaxValue / 2` at frequency 3 throw `OverflowException`; fails today because `Nanoseconds` does not exist.
- `tests/Doment.Host.Tests/HostEndpointTests.cs::TimingPerFrame` (unit, `SimulatedDatagramNetwork`, fake link publishing 30 frames with known ticks): the scripted client receives exactly one Timing per frame, after that frame's last fragment, with `CaptureNs` and `EncodedNs` equal to the lease's ticks in nanoseconds and `SentNs` at least `EncodedNs` (A9); fails today because the host sends no Timing.
- `tests/Doment.Host.Tests/HostEndpointTests.cs::ProbeReplies` (unit, A11): each Probe of the active session from its address gets one ProbeReply echoing its sequence and t1, with `T2 <= T3`; a Probe with another session id, and one from another address, get none; a client that sends only Probes every 200 ms for 5 seconds is not closed `client-lost`; fails today because Probe is ignored.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Host.Tests -c Release`
Expected: FAIL.

- [ ] **Step 3: Implement**

1. `Nanoseconds.FromTicks` per Contracts.
2. `HostSession.Stream` sends one Timing right after each frame's last fragment, from the sender's preallocated buffer, with the lease's ticks and the clock reading after the last `Send`, all through `Nanoseconds.FromTicks`.
3. `HostEndpoint`'s receive loop takes t2 as its clock reading right after the socket returned the Probe, writes the ProbeReply with t3 read just before the send, and counts the Probe as liveness for the active session, like a Keepalive.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Host.Tests -c Release && timeout 900 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Core/Timing src/Doment.Host tests/Doment.Core.Tests tests/Doment.Host.Tests
git commit -m "feat(host): send frame timing and answer probes"
```

### Task 11: Clock offset estimator

**Files:**
- Create: `src/Doment.Core/Timing/ClockOffsetEstimator.cs`, `tests/Doment.Core.Tests/ClockOffsetEstimatorTests.cs`

**Interfaces:**
- Consumes: none
- Produces: Contracts "`Doment.Core.Timing`" — `OffsetEstimate`, `ClockOffsetEstimator`

**Items:** 1

**Depends on:** none

**Evaluation:** files 1 - spec 2 - coupling 0 - risk 1 = 4

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Core.Tests/ClockOffsetEstimatorTests.cs::Estimates` (unit, theory over scripted samples with true offset 7 s, A4): symmetric delays of 1 ms each way give `OffsetNs` exactly 7,000,000,000 and `BoundNs` 1,000,000; up 3 ms and down 1 ms give an error of exactly +1,000,000 ns, within `BoundNs` 2,000,000; among three samples in the window the one with the lowest round trip wins; a sample whose t1 is more than 2 s before `now` leaves the window; with the window empty after earlier samples the last estimate and its bound stay; before any sample `TryEstimate` returns false; fails today because the estimator does not exist.
- `tests/Doment.Core.Tests/ClockOffsetEstimatorTests.cs::TracksDrift` (unit, A4): samples every 200 ms for 600 s with the true offset drifting 50 parts per million and delays of 0.5 ms each way: at every evaluation the error is at most `BoundNs + 200,000`; fails today for the same reason.
- `tests/Doment.Core.Tests/ClockOffsetEstimatorTests.cs::NoAllocation` (unit): `Add` and `TryEstimate` allocate 0 bytes over 10,000 calls after warm-up; fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Core.Tests -c Release -- --filter-class "*ClockOffsetEstimatorTests*"`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. The sample and bound formulas of spec section 7; samples in a fixed-size circular array of `capacity`; `TryEstimate` scans the window and keeps the last estimate when it is empty.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 600 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Core/Timing tests/Doment.Core.Tests
git commit -m "feat(core): add clock offset estimator"
```

### Task 12: Frame timeline, delivery and percentiles

**Files:**
- Create: `src/Doment.Core/Timing/FrameTimeline.cs`, `src/Doment.Core/Timing/Percentiles.cs`, `src/Doment.Core/Timing/TimelineSummary.cs` (`TimelineSummary`, `FrameRecord`, `StageStats`, `EndCounts`)
- Create: `tests/Doment.Core.Tests/FrameTimelineTests.cs`, `tests/Doment.Core.Tests/PercentilesTests.cs`

**Interfaces:**
- Consumes: Contracts "`Doment.Core.Timing`" — `OffsetEstimate`; "`Doment.Protocol`" — `EndReason`
- Produces: Contracts "`Doment.Core.Timing`" — `FrameTimeline`, `Percentiles`, `StageStats`, `EndCounts`, `TimelineSummary`, `FrameRecord`

**Items:** 1, 2

**Depends on:** Task 11

**Evaluation:** files 1 - spec 2 - coupling 1 - risk 1 = 5

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Core.Tests/PercentilesTests.cs::NearestRank` (unit, theory, A6): one value 5 gives p50 and p99 5; values 1 to 100 give p50 50 and p99 99; values 1 to 1,000 give p50 500 and p99 990; `[-3, 0, 2]` gives min -3, p50 0; no values give count 0 and nulls; fails today because `Percentiles` does not exist.
- `tests/Doment.Core.Tests/FrameTimelineTests.cs::Delivery` (unit, theory over scripted runs, deadline 33 ms, refresh 60 Hz, A5): a frame shown at the first refresh at or after capture plus 33 ms is `onTime`, one shown at the next refresh `late`; a frame with no `HostInstants` is `untimed`; a run with every `Completed` estimate null makes every shown frame `untimed` and every stage count 0; a run whose first three frames complete with a null estimate and the rest with an estimate gives those three the first estimate, so they are timed and counted in the stages; a decoded frame superseded before a refresh, and one decoded with a number at or below the shown frame, are `replaced`; `DecodeFailed` frames are `decodeFailed`; with `EndCounts(sent 10, ringDrops 2, encodeFailures 1)` and 8 completed, `lostInNetwork` is 2 and `captured` 13; `onTime + late + untimed = shown` and `ringDrops + encodeFailed + lostInNetwork + decodeFailed + replaced = dropped = captured - shown`; duplicated counts repeats only between the first and the last shown frame, and `refreshes` the events of that range; with no End the End-derived counts are null; `skipped` is requested minus captured only for reason `Done`, else null; fails today because `FrameTimeline` does not exist.
- `tests/Doment.Core.Tests/FrameTimelineTests.cs::Stages` (unit, A5): for scripted instants each frame's five stages sum exactly to its `endToEnd`; `receive` uses the host instant moved by the frame's estimate; a `HostInstants` call before `Completed`, and a second `HostInstants` for the same frame, give the same summary as one call after; `TimingsReceived` counts distinct frames; `MaxBoundNs` is the largest bound applied to a timed frame and `FinalEstimate` the one at the last `Completed`; fails today for the same reason.
- `tests/Doment.Core.Tests/FrameTimelineTests.cs::RecordWritesDoNotAllocate` (unit): every method but `Summarize` allocates 0 bytes over 1,000 frames after warm-up; fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Core.Tests -c Release -- --filter-class "*FrameTimelineTests*"`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `Percentiles` per Contracts.
2. `FrameTimeline`: preallocated arrays per frame number for the six instants, the applied estimate, flags (timed, completed, decoded, decode failed, shown) the showing refresh's instant, the previous refresh's instant, and the running refresh and repeat counts at the showing refresh; classification and stages per Contracts and spec sections 5 and 8, computed in `Summarize`, which may allocate.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 600 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Core/Timing tests/Doment.Core.Tests
git commit -m "feat(core): add frame timeline and delivery classes"
```

### Task 13: Harness report writer

**Files:**
- Create: `src/Doment.Core/Timing/HarnessReport.cs` (`HarnessReportModel`, `HarnessReport`), `tests/Doment.Core.Tests/HarnessReportTests.cs`

**Interfaces:**
- Consumes: Contracts "`Doment.Core.Timing`" — `TimelineSummary`, `FrameRecord`, `StageStats`
- Produces: Contracts "`Doment.Core.Timing`" — `HarnessReportModel`, `HarnessReport`

**Items:** 1

**Depends on:** Task 12

**Evaluation:** files 1 - spec 2 - coupling 1 - risk 1 = 5

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Core.Tests/HarnessReportTests.cs::Schema` (unit, A2): a model written without frames parses with `JsonDocument` to exactly the fields of spec section 9 with their JSON types (numbers, booleans, strings, nulls where the model holds null, `rejected` an object), `schema` first; the text contains `"schema":"doment-harness-report/1"`; no `frames` property; fails today because `HarnessReport` does not exist.
- `tests/Doment.Core.Tests/HarnessReportTests.cs::Frames` (unit, A24): with frames, `frames` is an array in frame-number order whose records carry `frame`, the six `...Ns` fields, `offsetNs` and `class` as the model's `FrameRecord`s; fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Core.Tests -c Release -- --filter-class "*HarnessReportTests*"`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `HarnessReportModel` with one property per spec section 9 field; `HarnessReport.Write` with `Utf8JsonWriter` over the stream, default options, names exactly as the spec, no reflection.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 600 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Core/Timing tests/Doment.Core.Tests
git commit -m "feat(core): add harness report writer"
```

### Task 14: Client probes and Timing

**Files:**
- Modify: `src/Doment.Client/ClientSession.cs` (main loop: Probe every 200 ms; receive loop: one clock reading per datagram, ProbeReply into the estimator, Timing into the timeline, `Completed` with the estimate)
- Test: `tests/Doment.Client.Tests/ClientSessionTests.cs`

**Interfaces:**
- Consumes: Contracts "`Doment.Protocol`" — Probe, ProbeReply, Timing; "`Doment.Core.Timing`" — `ClockOffsetEstimator`, `FrameTimeline`, `Nanoseconds`
- Produces: Contracts "`Doment.Client`" — probe and Timing behaviour, `ClientSession.Timeline`

**Items:** 1

**Depends on:** Task 5, Task 10, Task 11, Task 12

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 3 = 8
**Lenses:** lang-csharp

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Client.Tests/ClientSessionTests.cs::SendsProbes` (unit, `SimulatedDatagramNetwork`, scripted host, A11): from the Accept the client sends a Probe every 200 ms, between 4 and 6 in the first second, each with a new sequence and a t1 within 1 ms of the send; fails today because the client sends no Probe.
- `tests/Doment.Client.Tests/ClientSessionTests.cs::ProbeRepliesFeedEstimate` (unit, A11): a scripted host answers each Probe at once with t2 = t3 = t1 + 5 s, then sends 30 frames with Timing; after `Run`, `Timeline.Summarize(null, 30).FinalEstimate` has `OffsetNs` within 1 ns of `5,000,000,000 - RoundTripNs / 2` and `BoundNs` within 1 ns of `RoundTripNs / 2` (spec section 7's formulas over a near-zero round trip), so `|OffsetNs - 5 s| <= BoundNs`; a reply with an unpublished sequence and a repeated reply change no sample (the same run with them added gives the same `FinalEstimate`); fails today for the same reason.
- `tests/Doment.Client.Tests/ClientSessionTests.cs::TimingJoinsFrames` (unit): the scripted host answers Probes with t2 = t3 = t1 and sends frame 0's Timing before its fragments, frame 1's after, and frame 2's twice, the second copy with different values: after `Run`, each frame's `FrameRecord` `CaptureNs`, `EncodedNs` and `SentNs` lie within that frame's applied bound of the first Timing's values (moved by its `OffsetNs`), the second copy's values appear nowhere, and `TimingsReceived` is 3; a Timing for frame number at or above the accepted count is rejected and counted as `frame-number`; Timing and ProbeReply reset the 3-second stall rule, and a Timing before the Accept does not start the session; fails today because Timing is ignored.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Client.Tests -c Release`
Expected: FAIL.

- [ ] **Step 3: Implement**

1. The main thread publishes the next sequence (`Volatile`), reads t1, and sends a Probe every 200 ms from the Accept or first Fragment until the session ends (spec section 6).
2. The receive thread reads the clock once per datagram right after `TryReceive` returns; a ProbeReply with a published, unseen sequence goes to the estimator (`Add` with that reading as t4); a Timing goes to `FrameTimeline.HostInstants`; a completed frame calls `Completed` with `TryEstimate` at that reading.
3. The estimator and the timeline are created by the session: estimator capacity 64; `FrameTimeline(requested.Frames, 33)`, the deadline replaced by `PresentOptions.DeadlineMs` in Task 15; the timeline is exposed as `Timeline`; nothing on the receive path allocates.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release`
Expected: PASS, three runs in a row.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Client tests/Doment.Client.Tests
git commit -m "feat(client): track clock offset and frame timing"
```

### Task 15: Client decode and present path

**Files:**
- Modify: `src/Doment.Client/ClientSession.cs` (constructor, decode and submit on the receive thread, the present thread, recreation and limits, exit 6, the report model), `src/Doment.Client/ClientResult.cs` (`Report`, `Failure`, exit order)
- Create: `src/Doment.Client/PresentOptions.cs`
- Modify (construction sites): `src/Doment.Cli/ConnectCommand.cs` (simulated decoder and presenter, refresh = fps, deadline 33, anchor `fps / 2`, until Task 16 adds options), every `ClientSession` construction in `tests/Doment.Client.Tests`
- Test: `tests/Doment.Client.Tests/ClientSessionTests.cs`, `tests/Doment.Client.Tests/SessionPairTests.cs`

**Interfaces:**
- Consumes: Contracts "Seams"; "`Doment.Simulation`" — `SimulatedDecoder`, `SimulatedPresenter`, `SimulatedVideoFamily`, `CodecFaults`; "`Doment.Core.Timing`" — `FrameTimeline`, `HarnessReportModel`
- Produces: Contracts "`Doment.Client`" — the constructor, `PresentOptions`, `ClientResult.Report`, `ClientResult.Failure`, exit 6

**Items:** 1, 2

**Depends on:** Task 4, Task 13, Task 14

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 3 = 8
**Lenses:** lang-csharp, silent-failures

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Client.Tests/SessionPairTests.cs::DeliveryAccounted` (integration, host and client over `SimulatedDatagramNetwork`, `SystemClock`, 120 frames at 60 fps): the client exits 0; its report's `shown + dropped` equals `captured`, the five drop classes sum to `dropped`, `refreshes` is at least `shown`, and every stage's count equals `onTime + late`; fails today because the client has no decode or present path.
- `tests/Doment.Client.Tests/SessionPairTests.cs::FailureOutcomes` (integration, theory, A23): decoder `InvalidDataFrom` 7 `InvalidDataTo` 7 leaves frame 7 in `decodeFailed`, exit 0; decoder `LoseDeviceOnceAt` 10: recreated, frame 10 in `decodeFailed`, exit 0; decoder `LoseDeviceAlways`: decoding stops after three, End still arrives, sums hold, exit 6 with `Failure` `decoder DeviceLost`; decoder `RestartStatus` `Unavailable` after a loss: exit 6; presenter `LoseDeviceOnceAt` 20: recreated, its held frames in `replaced`, exit 0; presenter `LoseDeviceAlways`: presenting stops after three, sums hold, exit 6; presenter `RestartStatus` `Unavailable` after a loss: exit 6; fails today for the same reason.
- `tests/Doment.Client.Tests/ClientSessionTests.cs::StartFailureExits6` (unit, A23, A2): a decoder or presenter whose `Start` returns `Unavailable` makes `Run` return exit 6 with `Failure` naming it, no datagram sent (counted on the scripted host's socket), and a `Report` with `exitCode` 6 and `accepted` false; fails today because the client starts no decoder.
- `tests/Doment.Client.Tests/ClientSessionTests.cs::ReportOnEveryExit` (unit, theory, A2): scripted sessions ending with exits 0, 1, 3, 4 and 5 each return a `Report` with `exitCode` equal to the exit; on exit 3 without End every End-derived count and `workerEnd` are null; fails today because `ClientResult` has no report.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. Constructor and `PresentOptions` per Contracts; the session's `FrameTimeline` is built with `present.DeadlineMs` (Task 14 built it with 33). The client draws its id, then starts its decoder and presenter at the requested format before the first Hello; a non-`Ok` start returns exit 6 at once (spec section 4).
2. The receive thread: a frame the sink accepts is decoded; `Ok` calls `Decoded` and `Submit` (under the present lock); non-`Ok` calls `DecodeFailed`, and the sink's corrupt frames call `DecodeFailed` too; `DeviceLost` recreates the decoder with the three-in-a-row limit reset by an `Ok` decode; after the limit, frames count as `DecodeFailed`.
3. One dedicated present thread loops on `WaitRefresh`, calling `Refreshed` with the event's ticks in nanoseconds; on `DeviceLost` it recreates the presenter under the lock `Submit` takes, with the same anchor; after three in a row or a failed restart it stops presenting and later decoded frames are released unsubmitted; it ends as spec section 8 "The end of presentation" says.
4. `ClientResult` gains `Report` (built from the session fields and `FrameTimeline.Summarize`) and `Failure`; the exit order per Contracts; exit 6 after End when a seam was lost for good.
5. `ConnectCommand` builds the simulated decoder and presenter per Files.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release`
Expected: PASS, three runs in a row.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Client src/Doment.Cli tests/Doment.Client.Tests
git commit -m "feat(client): decode and present frames on a refresh grid"
```

### Task 16: Connect and listen options and the report file

**Files:**
- Modify: `src/Doment.Cli/ConnectCommand.cs` (options, usage line, `.tmp` and rename, `--report-frames`, exit-6 message), `src/Doment.Agent/ListenCommand.cs` (`--encode-ms`, usage line)
- Modify (adaptations): `tests/Doment.EndToEnd.Tests/ClientProcessTests.cs` (the `Usage` constant), the two usage lines pinned in `tests/build/walking-skeleton.acceptance.sh`
- Test: `tests/Doment.EndToEnd.Tests/ClientProcessTests.cs`, `tests/Doment.EndToEnd.Tests/AgentProcessTests.cs`

**Interfaces:**
- Consumes: Contracts "`Doment.Client`"; "`Doment.Core.Timing`" — `HarnessReport`; "`Doment.Simulation`" — codec processing times
- Produces: Contracts "Commands"

**Items:** 1

**Depends on:** Task 15

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 1 = 6

- [ ] **Step 1: Write the failing test**

- `tests/Doment.EndToEnd.Tests/ClientProcessTests.cs::OptionBounds` (e2e, theory, A14): `--duration` with `--frames`, `--refresh 9`, `--refresh 361`, `--deadline-ms 0`, `--deadline-ms 1001`, `--decode-ms 9`, `--report-frames` without `--report`, `--duration 1000 --fps 120`, and `--report <missing dir>/r.json` each exit 2 with the usage line (the last naming the error) and the test's socket receives no datagram; fails today because the options are unknown.
- `tests/Doment.EndToEnd.Tests/ClientProcessTests.cs::DurationAndDefaults` (e2e, A14): `--duration 5 --fps 60` sends a Hello whose frames field is 300; `--fps 10` with no `--refresh` against a loopback agent exits 0 and its report has `refreshHz` 10; fails today for the same reason.
- `tests/Doment.EndToEnd.Tests/ClientProcessTests.cs::ReportFile` (e2e, A2, A12): a loopback session with `--report r.json` leaves `r.json` complete and no `r.json.tmp`; the standard output line still has exactly its thirteen fields; without `--report` no file is written in the working directory; SIGKILL mid-session leaves no `r.json`; SIGINT mid-session exits 3 and leaves a complete `r.json` with `exitCode` 3; fails today for the same reason. (Exit 6 is reached in-process by Task 15's `StartFailureExits6`; `ConnectCommand` prints the standard output line from one path for every exit but 2, which the cases above exercise.)
- `tests/Doment.EndToEnd.Tests/AgentProcessTests.cs::EncodeMsBounds` (e2e, A14): `listen --encode-ms 101` exits 2 with the new usage line; fails today because the option is unknown.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 1200 dotnet test --project tests/Doment.EndToEnd.Tests -c Release`
Expected: FAIL.

- [ ] **Step 3: Implement**

1. `ConnectCommand` and `ListenCommand` per Contracts "Commands" and spec section 9: bounds checked before any datagram; `--duration` sets the frame count; the presenter's anchor `fps / 2`; the report created as `<path>.tmp` before the first Hello, written through `HarnessReport.Write` on every exit but 2, renamed to `<path>`; a write or rename failure prints the error and keeps the exit code; exit 6 prints `Failure` on standard error.
2. The usage lines exactly as spec section 6; update the pinned copies listed in Files.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 1200 dotnet test --project tests/Doment.EndToEnd.Tests -c Release && timeout 600 bash tests/build/walking-skeleton.acceptance.sh`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Cli src/Doment.Agent tests/Doment.EndToEnd.Tests tests/build/walking-skeleton.acceptance.sh
git commit -m "feat(cli): add harness options and the report file"
```

### Task 17: Steady-state allocation with timing

**Files:**
- Modify: `src/Doment.Host/HostEndpoint.cs` (`ReceiveSteadyAllocatedBytes`), `src/Doment.Client/ClientSession.cs` (`MainSteadyAllocatedBytes`, `PresentSteadyAllocatedBytes`)
- Test: `tests/Doment.EndToEnd.Tests/walking-skeleton.acceptance.cs` (its A17 allocation case, superseded by this spec's A13 per spec section 6)

**Interfaces:**
- Consumes: Contracts "`SteadyAllocatedBytes` properties"
- Produces: Contracts "`Doment.Host`" and "`Doment.Client`" — the new allocation properties

**Items:** 1

**Depends on:** Task 9, Task 10, Task 15

**Evaluation:** files 1 - spec 2 - coupling 1 - risk 2 = 6

- [ ] **Step 1: Extend the test `tests/Doment.EndToEnd.Tests/walking-skeleton.acceptance.cs` A17 allocation case**

- The case (integration, loopback `UdpDatagramSocket`, `SystemClock`, 1,500 frames at 120 fps, refresh 120, Probes running) asserts 0 for the worker's, the sender's and the receive thread's `SteadyAllocatedBytes`, and also for `HostEndpoint.ReceiveSteadyAllocatedBytes` and `ClientSession.MainSteadyAllocatedBytes` (each read at its own loop iteration after the 100th and 1,100th frame, Contracts) and `ClientSession.PresentSteadyAllocatedBytes` (over refreshes 100 to 1,100) (A13); fails today because those three properties do not exist.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 1200 dotnet test --project tests/Doment.EndToEnd.Tests -c Release -- --filter-method "*A17*"`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. The three properties per Contracts "`SteadyAllocatedBytes` properties", each read by its own thread at the points Contracts gives, with the frame counters published through `Volatile`; any allocation they expose on those paths is removed, not excused.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 1200 dotnet test --project tests/Doment.EndToEnd.Tests -c Release -- --filter-method "*A17*"`
Expected: PASS, three runs in a row.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Host src/Doment.Client tests/Doment.EndToEnd.Tests
git commit -m "test(e2e): measure steady-state allocation with timing"
```

### Task 18: Harness scenarios and end-to-end runs

**Files:**
- Create: `tools/harness/clean.json`, `tools/harness/offset.json`
- Create: `tests/Doment.EndToEnd.Tests/HarnessScenarioTests.cs`
- Modify (adaptation): `tests/Doment.EndToEnd.Tests/walking-skeleton.acceptance.cs` (the clean and impaired bench runs pass `--report` and gain A17's assertions)

**Interfaces:**
- Consumes: Contracts "Bench", "Commands", "`Doment.Core.Timing`" (report fields)
- Produces: Contracts "Runner" — the two scenario files

**Items:** 1, 2

**Depends on:** Task 1, Task 16, Task 17

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 1 = 6

- [ ] **Step 1: Write the failing test**

- `tests/Doment.EndToEnd.Tests/HarnessScenarioTests.cs::Attribution` (e2e, scenario built in code like `BenchScenarioTests`, A1): one clean network; agent `listen --port 9300 --encode-ms 4`; client `connect 10.0.0.1:9300 --frames 600 --fps 60 --decode-ms 2 --report report.json` after the agent's `listening` line; `delayMs` 10 on the agent's `up` and `down`: the client exits 0 and the report's p50 is 4 to 6 ms for `encode`, 9.5 to 12 ms for `receive`, 2 to 4 ms for `decode`, 0 to 16.7 ms for `present`, 16 to 40 ms for `endToEnd`, each stage's count equals `onTime + late`; fails today because no such run exists.
- `tests/Doment.EndToEnd.Tests/HarnessScenarioTests.cs::Offset` (e2e, loads `tools/harness/offset.json`, A3): `offsetNs` lies within `boundNs` of -1,000,000,000,000, `maxBoundNs` is at most 2,000,000, and `receive` p50 is between -0.5 and 2 ms; fails today because the file does not exist.
- `tests/Doment.EndToEnd.Tests/HarnessScenarioTests.cs::Delivery` (e2e, loads `tools/harness/clean.json`, A18): `onTime` at least 99% of `shown`; at most 1% of the `frames` records numbered 30 or above carry `replaced`; `ringDrops + encodeFailed + lostInNetwork + decodeFailed` at most 1% of `captured`; and (A24) the records count exactly to `onTime`, `late`, `untimed`, `decodeFailed` and `replaced`, at most `lostInNetwork` records carry that class, none carries `ringDrops` or `encodeFailed`, and the `presentedNs - captureNs` values of the `onTime` and `late` records reproduce `stages.endToEnd`'s count, min, max, p50 and p99; fails today for the same reason.
- `tests/Doment.EndToEnd.Tests/walking-skeleton.acceptance.cs` clean and impaired runs (A17): clean: `captured` equals the agent's `frames <n>` plus `ringDrops` plus `encodeFailed` from its close line, the five drop classes sum to `dropped`, `lostInNetwork` 0, `decodeFailed` 0; impaired: `lostInNetwork` above 0, `offsetNs` within `boundNs` of 0, the same sums; fails today because the runs write no report.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 1200 dotnet test --project tests/Doment.EndToEnd.Tests -c Release -- --filter-class "*HarnessScenarioTests*"`
Expected: FAIL.

- [ ] **Step 3: Implement**

1. `tools/harness/clean.json` and `offset.json` per spec section 9, seed 1, the walking skeleton's clean network (agent `10.0.0.1`, client `10.0.0.2`); the client's command is the walking skeleton's `sh -c` wait for `../agent.log`'s `listening` line, then `exec doment connect 10.0.0.1:9300 --duration <s> --fps 60 --report report.json --report-frames`; `offset.json` adds `"clockOffsetSeconds": 1000` to the client and `--duration 5`.
2. The tests run through `BenchRun` and its teardown checks, in the one xUnit collection.
3. Measure, for the riskiest assumption: run `Delivery` ten times and record, in the plan's `## Measurements` section, the `replaced` count before and after frame 30 and the spread of `receivedNs - captureNs` from frame 30 on, for each run; if any run breaks A18's bar, record it and raise a ruling before Task 20.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 1800 dotnet test --project tests/Doment.EndToEnd.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add tools/harness tests/Doment.EndToEnd.Tests docs/dforge/plans/2026-11-28-measurement-harness.md
git commit -m "test(e2e): add harness scenarios and bench runs"
```

### Task 19: Harness runner and build suite

**Files:**
- Create: `tools/harness.sh`, `tests/build/measurement-harness.acceptance.sh`
- Modify: `build/ci.sh` (the `acceptance` suite list), `tests/build/ci-pushed-branches.acceptance.sh`, `tests/build/ci-pushed-branches.qa.acceptance.sh`, `tests/build/gates-declared.qa.acceptance.sh` (their pinned suite lists)

**Interfaces:**
- Consumes: Contracts "Runner", "Bench"
- Produces: Contracts "Runner" — `tools/harness.sh`

**Items:** 1

**Depends on:** Task 18

**Evaluation:** files 2 - spec 2 - coupling 1 - risk 1 = 6

- [ ] **Step 1: Write the failing test**

- `tests/build/measurement-harness.acceptance.sh` A16 case (e2e): from `/tmp`, `bash <root>/tools/harness.sh run clean --out <tmp dir>` exits 0 and prints exactly one standard output line, the absolute path of a file that holds `"schema":"doment-harness-report/1"` and `"ended":true`; fails today because `tools/harness.sh` does not exist.
- the same suite, A16 negative cases: a scenario path whose client command is `["true"]` makes it exit 1; `run nosuch --out <dir>` and `run clean` with no `--out` exit 2 with the usage line of Contracts "Runner"; fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 1200 bash tests/build/measurement-harness.acceptance.sh`
Expected: FAIL.

- [ ] **Step 3: Implement**

1. `tools/harness.sh` per spec section 9: resolves the scenario name to `tools/harness/<name>.json` or a path; runs `bash tools/simulation.sh build` (its stdout line is the binary directory), prepends it to `PATH`, runs `bash tools/bench.sh run <scenario> --out <dir>` with a timeout, and checks the report's schema with `grep -q`; every command has a `timeout`.
2. The suite in `build/ci.sh acceptance`, and in the three suites that pin that list.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 1200 bash tests/build/measurement-harness.acceptance.sh && timeout 3600 bash build/ci.sh acceptance`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add tools/harness.sh tests/build build/ci.sh
git commit -m "feat(tools): add the measurement harness runner"
```

### Task 20: Architecture record and test time

**Files:**
- Modify: `docs/architecture.md`

**Interfaces:**
- Consumes: none
- Produces: none

**Items:** 1, 3

**Depends on:** Task 19

**Evaluation:** files 0 - spec 2 - coupling 0 - risk 0 = 2

- [ ] **Step 1: No new test, because the record is prose no script reads; A22 is a demo, and A20 is a measurement**

- [ ] **Step 2: Measure the test time (A20)**

Run on an idle host: `time timeout 1200 bash build/check.sh test`, then `time timeout 900 dotnet test --project tests/Doment.EndToEnd.Tests -c Release`, and record both real times in the plan's `## Measurements` section. Expected: under 420 s and under 120 s. If either is over, record the figures and raise a ruling.

- [ ] **Step 3: Implement**

1. Every `docs/architecture.md` change spec section 10 lists: the seam table rows and the provisional call shape; seam rules 1 and 2; the Module map's build-only-tools rule; Worker link "Built so far"; the new "Measurement harness" section; the "Walking skeleton" section (ten types, End 21 bytes, exit 6, `encodeFailed`, the test-time bullet with A20's figures); the "Network test bench" section (`clockOffsetSeconds`, the time-namespace prerequisite); the CI section's `acceptance` bullet; "Rules handed to later epics".

- [ ] **Step 4: Run the gates (A19)**

Run: `timeout 7200 bash -c 'bash build/check.sh && bash build/ci.sh acceptance'`
Expected: PASS; `aot` publishes the same three executables with no warning.

- [ ] **Step 5: Commit**

```bash
git add docs/architecture.md docs/dforge/plans/2026-11-28-measurement-harness.md
git commit -m "docs(architecture): record the measurement harness"
```

## Measurements

| Task | What | Result | Command and date |
|---|---|---|---|
| 1 | Round trip, clean network, Probe rate (300 probes, 64 bytes, every 200 ms) | n 300: min 126 µs, median 217 µs, p99 628 µs, max 16,222 µs (probe 0) | `probe echo --port 9400` on `a` 10.0.0.1; `probe send --to 10.0.0.1:9400 --count 300 --size 64 --interval-us 200000 --listen-ms 2000 --out rtt.tsv` on `b` 10.0.0.2 (waited); seed 1, `timeoutSeconds` 120, `timeout 180 bash tools/bench.sh run`; 2026-11-28 |
| 1 | First five probes' largest half round trip | 8,111 µs (probe 0), above A3's 2 ms bound: a ruling on the bound is raised before Task 18 | as the round-trip row; 2026-11-28 |
| 1 | One-way up (`b` to `a`), under the clean scenario's load | n 263: min 49 µs, median 87 µs, p99 558 µs, max 14,849 µs (probe 0) | `a`: `probe recv --port 9400 --out up.tsv & probe send --to 10.0.0.2:9401 --count 300 --size 64 --interval-us 200000 --start-after-ms 1000 --out down-sent.tsv; wait`; `b`: `probe recv --port 9401 --out down.tsv & probe send --to 10.0.0.1:9400 --count 300 --size 64 --interval-us 200000 --start-after-ms 1000 --out up-sent.tsv; wait`; `c` 10.0.0.3 (waited): `probe send --to 10.0.0.2:9402 --count 50400 --size 1200 --interval-us 1190 --start-after-ms 1000 --out load-sent.tsv` (60 s); the run ends with `c`, so probes 263 to 299 were not received; 2026-11-28 |
| 1 | One-way down (`a` to `b`), under the same load | n 263: min 36 µs, median 74 µs, p99 393 µs, max 13,445 µs (probe 0) | as the one-way up row; 2026-11-28 |
| 18 | `tools/harness/clean.json`, ten runs: `replaced` before frame 30, `replaced` from frame 30 (of 570 records), and the spread (min to max) of `receivedNs - captureNs` from frame 30 on | every run: captured 600, shown 600, onTime 600, late 0, lost 0, `replaced` 0 before and 0 from frame 30; spread in µs (min / p50 / p99 / max): run 1 112 / 178 / 335 / 1,047; run 2 97 / 203 / 338 / 1,255; run 3 111 / 172 / 756 / 1,677; run 4 86 / 170 / 351 / 953; run 5 111 / 174 / 432 / 1,921; run 6 118 / 174 / 604 / 1,028; run 7 78 / 165 / 340 / 3,496; run 8 95 / 160 / 275 / 1,210; run 9 101 / 188 / 371 / 1,052; run 10 95 / 171 / 345 / 1,679; no run breaks A18's bar | `timeout 180 bash tools/bench.sh run tools/harness/clean.json --out <dir>` with `artifacts/simulation/bin` first on `PATH`, ten times, reading `nodes/client/report.json`; 2026-11-29 |
| 18 | `tools/harness/offset.json`, five runs: `maxBoundNs` and `boundNs` (`offsetNs` error against -1,000,000,000,000 ns) | run 1 maxBoundNs 194,089, boundNs 50,174 (error 9,829); run 2 904,801, 50,510 (7,429); run 3 185,459, 57,363 (-5,024); run 4 654,906, 50,690 (2,560); run 5 210,115, 53,375 (6,157); `receive` p50 108 to 125 µs; every `maxBoundNs` within A3's 2,000,000, so no ruling | `timeout 180 bash tools/bench.sh run tools/harness/offset.json --out <dir>`, five times, as the clean rows; 2026-11-29 |
| 20 | `bash build/check.sh test` (A20), at 3f24a0e | run 1: 584 s real, exit 1 (two EndToEnd bench tests failed the `Links()` teardown check while another session's Docker containers added and removed veth links; load average 4.1); run 2: 561 s real, exit 0, 581 passed (load average 1.6 at the start, 2.3 at the end). A20 not met: over 420 s and 120 s. The host was not idle (other sessions' benchmarks, tests and containers ran throughout), so the idle-host figure is unknown. Walking skeleton baseline: 337 s and 55 s. `step_test`'s 600 s limit leaves 16 to 39 s of headroom. | `time timeout 1200 bash build/check.sh test`, twice; 2026-11-29 |
| 20 | `Doment.EndToEnd.Tests` alone (A20), at 3f24a0e | 144 s real (test-platform duration 137 s), 63 passed; A20 not met (limit 120 s) | `time timeout 900 dotnet test --project tests/Doment.EndToEnd.Tests -c Release`; 2026-11-29 |
| 20 | `bash build/check.sh test` (A20), at ed1caf5 with `--max-parallel-test-modules 3` | run 1: 296 s real, exit 0, 735 passed (load average 10.5 at the start); run 2: 277 s real, exit 0, 735 passed (load average 3.5). A20's 420 s met. | `timeout 1500 bash build/check.sh test`, twice; 2026-11-29; `docs/dforge/test-simplifier/2026-11-29.md` |
| 20 | `Doment.EndToEnd.Tests` alone (A20), at ed1caf5 | 207 s real (test-platform duration 3 m 21 s), 89 passed, load average 3.1 to 3.7; A20's 240 s (amendment A12) met | `timeout 900 dotnet test --project tests/Doment.EndToEnd.Tests -c Release`; 2026-11-29 |
| 20 | Each test project alone, wall time including its build, at 3f24a0e | Bench 187 s (148 tests), Client 156 s (72), EndToEnd 139 s (63), Host 65 s (52), Worker 17 s (34), Simulation 14 s (72), Core 10 s (66), Protocol 4 s (74) | `timeout 900 dotnet test --project tests/<project> -c Release`, one at a time; 2026-11-29 |
