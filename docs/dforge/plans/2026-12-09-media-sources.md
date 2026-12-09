# Synthetic and recorded media sources Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: dforge:executing-plans. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** The test stream gains content-shaped frame sizes (a seeded synthetic model and recorded-trace replay of 1440p 120 Hz desktop and game content), a verifying sink that checks every decoded frame's bytes, reference order and capture timing, the ffmpeg tools that make traces, and the M2 exit-criterion runs at 0%, 1% and 5% loss.

**Architecture:** `Doment.Core.TestStream` (release code) gains `IFrameSizes` with three implementations (`ConstantSizes`, `ContentModel`, `TraceReplay`), a trace reader, a 24-byte frame header carrying the capture instant, and `VerifyingSink` behind a changed `IFrameSink`. `ReferenceEncoder` keeps its request handling and takes its sizes from an `IFrameSizes`. Build-only bash tools under `tools/media-traces/` call ffmpeg to record and convert traces; the link-model runs in `TransportScenario` gate the transport bound, and six harness scenarios on the bench record the exit criterion.

**Tech Stack:** C# on .NET 10, xUnit v3 on Microsoft Testing Platform, bash, ffmpeg and ffprobe with libx264 (build-and-test-only tool B4), the network test bench and `tools/harness.sh`.

**Spec:** docs/dforge/specs/2026-12-09-media-sources-design.md

**Execution:** inline — `claude --model opus --effort high` — the highest task total is 6 (Tasks 2, 4, 5, 6, 7, 11 and 15), and the floor row for 6 to 8 is opus/high

**Parallelism:** sequential — inline execution

**Task check:** none — full suite every 3 tasks

**Integration check:** `bash build/check.sh && bash build/ci.sh acceptance`

**CI:** `.github/workflows/ci.yml` — platforms: self-hosted doment-linux — local: `bash build/ci.sh check`; `bash build/ci.sh acceptance` — uncovered: none

**Worktree setup:** `bash tools/framework.sh sync && dotnet tool restore`

**Plan review:** 2026-12-09 — dforge:judge-opus — executability 11 / coherence 12 / coverage 17 / assumptions 12 (round 2)

## Global Constraints

- Spec sections 1 to 10 are the source of every constant, field width, format, option, message and rejection reason; a plan sentence that differs from the spec loses to it.
- Every project targets `net10.0`, inherits `build/Doment.Conventions.props` (warnings as errors, analysis and code style in the build) and passes the CSharpier format check (`dotnet csharpier format <files>` before committing). No new package and no new project. The one new row in `docs/third-party-exceptions.md` is B4 (ffmpeg, build-and-test-only, Task 11); no shipped binary invokes ffmpeg.
- No `ProjectReference` is added. All new runtime code is release code in `Doment.Core.TestStream` (namespace of `Doment.Core`). `Doment.Agent` and `Doment.Cli` keep `Doment.Simulation` only in simulation builds.
- The encoder with each `IFrameSizes`, `TraceReplay`, `ContentModel` and `VerifyingSink` allocate nothing per frame after construction (spec A16); a trace is read once at start.
- `Doment.Protocol` stays safe code (DOMENT034); the only change there is `MediaLimits.MaxSide`.
- A rewritten statement of a closed epic's acceptance file keeps its identifier (spec section 3, as media transport section 2); the task that rewrites one names the file and statement in its commit body.
- New behaviour is tested in-process: `tests/Doment.Core.Tests` for the reader, sources, sizes, sink and `TransportScenario` runs; `tests/Doment.Client.Tests` and `tests/Doment.Host.Tests` for the client and host wiring. `listen` has no in-process test project, so its options are checked as processes in `tests/build/media-sources.acceptance.sh`. Release-build and tool checks go in `tests/build/media-sources.acceptance.sh`. No test class is added to `tests/Doment.EndToEnd.Tests`.
- Acceptance statement tests live in `<project>/media-sources.acceptance.cs` with methods named `a<n>_<what>` as the earlier epics' acceptance files do.
- Timed tests join the project's non-parallel collection (`tests/Doment.Core.Tests/Parallelization.cs` `TimedGroup` and the existing collections of the other projects).
- Every test, build, ffmpeg and bench command run during execution has an explicit timeout (`timeout <s> ...`); run `dotnet build-server shutdown` after local builds; never kill processes by a pattern your own shell's command line contains.
- The Order rule of the sink is never loosened, the client's decode order is not changed, media transport's constants do not move, and traces, models and seeds are not changed to make a test pass; such a miss stops the run for the owner (spec Riskiest assumption, review F15).
- Commits: `<type>(<scope>): <subject>`, subject at most 50 characters, imperative, no attribution lines. Never commit `.dforge/`.

## Contracts

**Frame format** (`Doment.Core.TestStream.ReferenceFrames`): header 24 bytes, big-endian: magic `D` `R` (0-1), frame u32 (2-5), reference u32 (6-9), kind u8 (10), total size u32 (11-14), format version u8 = 1 (15), capture instant i64 ns (16-23); content SplitMix64 seeded by frame, reference, kind and capture instant. `ReferenceFrames.HeaderBytes = 24`. `ReferenceFrames.Write(uint frame, uint reference, FrameKind kind, long captureNs, Span<byte> destination)`. `ReferenceFrames.TryReadHeader(ReadOnlySpan<byte> bytes, out FrameHeader header) -> bool` with `readonly record struct FrameHeader(uint Frame, uint Reference, FrameKind Kind, uint TotalSize, byte Version, long CaptureNs)`; `ReferenceFrames.ContentMatches(in FrameHeader header, ReadOnlySpan<byte> bytes) -> bool`. Two helpers stay for test fixtures and the worker and simulation tests: `Write(uint frame, uint reference, FrameKind kind, Span<byte> destination)` writes capture instant 0, and `Verify(uint frame, ReadOnlySpan<byte> bytes)` is `TryReadHeader` (frame equal) plus `ContentMatches`. The encoder writes `captureNs = Nanoseconds.FromTicks(frame.Timestamp, clock.Frequency)`.

**Sink** (`Doment.Core.Transport.IFrameSink`): `void Start(int framesPerSecond)`; `FrameVerdict Frame(uint frameNumber, ReadOnlySpan<byte> bytes)`. `enum FrameVerdict { Ok, Corrupt, OrderBroken, TimingBroken }`. `Doment.Core.TestStream.VerifyingSink(SinkChecks checks)`, `enum SinkChecks { All, Integrity }`; properties `long Verified, Corrupt, OrderBroken, TimingBroken`, `SinkRefusal? FirstRefusal`, and `bool TryCaptureNs(uint frame, out long captureNs)` for the frames it verified in the newest 64. `readonly record struct SinkRefusal(uint Frame, string Rule, long Expected, long Actual)`. A refused frame changes no ordering or timing state (the last verified frame stays the one before it). Rules: `magic`, `frame`, `version`, `kind`, `size`, `content` (integrity), `first-key`, `number`, `key-reference`, `delta-reference`, `recovery-reference` (order), `capture-order`, `capture-grid` (timing). `ReferenceSink` is deleted (Task 5). Every existing test fixture that built `ReferenceSink` builds `new VerifyingSink(SinkChecks.Integrity)`, which checks exactly what `ReferenceSink` checked and needs no `Start` call; `ConnectCommand` and `TransportScenario` build `SinkChecks.All`.

**Client reporting:** JSON summary and harness report gain `"sink": {"verified", "corrupt", "orderBroken", "timingBroken", "captureMismatch"}` and `"firstRefusal": {"frame", "rule", "expected", "actual"}` or `null`; the top-level `corrupt` stays and equals `sink.corrupt`. The report's `stages` gain `encodedToReceived` (`count`, `p50Ns`, `p99Ns`) over every frame the sink verified whose Timing arrived, shown or `replaced`. Per-frame class in `--report-frames` for a refused frame: `corrupt`, `orderBroken` or `timingBroken`. Standard error, once: `sink refused frame <n> <rule> expected <x> actual <y>`. `connect` exits 1 when any of `corrupt`, `orderBroken`, `timingBroken`, `captureMismatch` is above 0.

**Sizes** (`Doment.Core.TestStream`): `interface IFrameSizes { int Next(FrameKind kind, int budgetBytes); }`; `ConstantSizes` (delta and recovery = budget, key = 4 × budget). `ReferenceEncoder(IMonotonicClock clock, TimeSpan processing, IFrameSizes sizes)`; the two-argument constructor stays and uses `ConstantSizes`. The encoder clamps every size to `[ReferenceFrames.HeaderBytes, destination.Length]`: the host leases a ring slot sized for a key frame at the granted maximum (`src/Doment.Host/HostSession.cs:139`, media transport section 4), so the destination is the spec's ring-slot bound and no new property is needed; today's `destination.Length < bytes → Unsupported` becomes the clamp.

**Traces:** `Trace` (`string Content, int Width, int Height, int FramesPerSecond, int BitrateKbps, string Encoder, int[] Sizes, bool[] Key, string[]? Segments`; `int BudgetBytes => BitrateKbps * 125 / FramesPerSecond`). `TraceReader.Read(string path) -> TraceResult`, `TraceReader.Parse(ReadOnlySpan<byte> bytes) -> TraceResult`; `readonly record struct TraceResult(Trace? Trace, TraceRejection? Rejection)`; `readonly record struct TraceRejection(string Reason, int? Line)` with `string Message(string path)` giving `trace <path> line <n>: <reason>` or `trace <path>: <reason>`. Reasons and lines: spec section 8's table. `TraceReplay(Trace trace) : IFrameSizes`.

**Synthetic:** `ContentModelData(string Name, ContentState[] States, double KeyRelative)`; `ContentState(string Label, double[] Quantiles /* 11: p0, p10..p90, p99, p100 of size ÷ budget */, double MeanDwell, double[] Transitions /* to each state, by index */)`. `ContentModel(ContentModelData data, ulong seed) : IFrameSizes` with `string CurrentState`; it starts in `States[0]`, which the fitter makes the state of the trace's first frame. `ContentModels.Desktop`, `ContentModels.Game` (`ContentModelData`). States: desktop `still`, `typing`, `scroll`, `drag`, `video`; game `motion`, `cut`.

**Trace files and tools:** `tools/media-traces/trace.sh <encoded file> --content <label> --encoder <label> --fps <n> --bitrate <kbps> --out <trace> [--segments <file>]`; `tools/media-traces/record.sh <desktop|game> --out <trace>`; `tools/media-traces/record-nvenc.sh <desktop|game> --bitrate <kbps> --out <file.mkv>`; `tools/media-traces/README.md`; committed `tools/media-traces/desktop-1440p120.trace` (desktop, 30,000 kbit/s) and `tools/media-traces/game-1440p120.trace` (game, 50,000 kbit/s).

**listen:** `--content reference|desktop|game` (default `reference`), `--trace <path>` (exclusive with `--content`), `--seed <n>` (u64, default 1). Start line: `content reference`, `content <desktop|game> seed <n>` or `content trace <content label> frames <n>`. Usage errors exit 2; a trace rejection prints its `Message(path)` and exits 2.

**TransportScenario** (`tests/Doment.Core.Tests/TransportScenario.cs`): `ScenarioSettings` gains `Func<IFrameSizes>? Sizes` (null = `ConstantSizes`) and `int Width`, `int Height` (default 64); results gain `IReadOnlyList<DecodedRecord> DecodeOrder` (`readonly record struct DecodedRecord(uint Frame, FrameKind Kind, uint Reference)`, in the order frames are handed to decode), `IReadOnlyList<long> EncodedToDecodable` (ns, every presented frame), `long Corrupt`, `long OrderBroken`, `long TimingBroken` (the sink's counters) and `long CaptureMismatch` (frames whose `VerifyingSink.TryCaptureNs` differs from the capture instant the scenario's host stamped for that frame, in ns). The existing `Unverified` counts every non-`Ok` verdict and is the scenario's `decodeFailed`; its `lostInNetwork` and `referenceLost` are the existing client counters. The scenario calls `_sink.Start(fps)` before its first frame.

**Harness scenarios:** `tools/harness/desktop-1440p120-loss{0,1,5}.json` and `tools/harness/game-1440p120-loss{0,1,5}.json` (spec section 9); desktop files set `"timeoutSeconds": 120`.

**Owner action:** before the first push that carries Task 11's `build/ci.sh verify` change, the owner adds ffmpeg (with libx264) to ghr's managed packages on the runner host. This plan never pushes: its finish is a local merge into `master` (spec `Finish: merge`). Task 11 adds the action to the media-sources register as an open row, and Task 17 puts it in the run's final report, so the owner sees it before pushing `master`.

## Assumptions (evidence)

- Round 2's six Important and five Minor findings (`.dforge/sdd/2026-12-09-media-sources/plan-review-round-2-report.md`) are fixed in the plan; the review is at its cap of 2, so no third round runs. Borderline scores (11, 12, 12): accepted with those fixes.

- The client hands frames to decode in an order the sink's reference rule accepts — unverified — Task 1 verifies it.
- A 1-frame x264 buffer caps every frame at one budget and a 4-frame buffer lets a key frame reach 2.73 × (2026-12-09, `ffmpeg -f lavfi -i mandelbrot=size=2560x1440:rate=120,noise=alls=20:allf=t -t 2 -c:v libx264 -preset veryfast -tune zerolatency -bf 0 -b:v 50000k -maxrate 50000k -bufsize <n>`).
- The bench carries 50,000 kbit/s at 120 fps: send p99 4.29 ms, receive p99 3.13 ms at 5% loss with 1 ms delay (2026-12-09, `tools/harness.sh run` on a copy of `clean.json`, spec Riskiest assumption).
- ffmpeg, ffprobe and libx264 are on this host (2026-12-09, `which ffmpeg ffprobe`, `ffmpeg -encoders` lists `libx264`); on the CI runner they are not — Task 11 checks and fails by name.
- `TestScreen.Due(k)` rounds up `k × Frequency ÷ fps` from the start tick (`src/Doment.Core/TestStream/TestScreen.cs:30-31`), so capture instants sit within one tick of the grid.
- `fc-match -f '%{file}' monospace` prints `/usr/share/fonts/truetype/wqy/wqy-zenhei.ttc` on this host (2026-12-09); Task 12's text segments use that font.
- Whether ffprobe reports pts and dts for a raw H.264 stream — unverified — Task 11 checks it and keeps A2's raw-stream clip only if it does.
- Every acceptance script carries an `unset` line naming `DOMENT_CHECK_TIMING_TESTS` (`tests/build/ci-pushed-branches.acceptance.sh:595-607`).
- The bench's default scenario timeout is 60 s (`tools/Doment.Bench/Scenario.cs:73`).

## Task index

1. Decode order against the sink's reference rule
2. Frame format with the capture instant
3. Verifying sink
4. IFrameSink returns a verdict
5. Commands and tests build the verifying sink
6. Client sink reporting and the encodedToReceived stage
7. Stream bounds up to 7,680
8. Frame sizes behind IFrameSizes
9. Trace reader
10. Trace replay
11. trace.sh, ffmpeg on CI and the acceptance script
12. Recorded desktop and game traces
13. Synthetic content model
14. listen content, trace and seed options
15. Link-model runs of every source
16. Exit-criterion bench scenarios
17. Architecture record and the exit-criterion record

---

### Task 1: Decode order against the sink's reference rule

**Files:**
- Modify: `tests/Doment.Core.Tests/TransportScenario.cs`
- Create: `tests/Doment.Core.Tests/media-sources.acceptance.cs`

**Interfaces:**
- Produces: `TransportScenario` result `DecodeOrder` (Contracts, TransportScenario).

**Items:** 2
**Depends on:** none
**Evaluation:** files 1 - spec 2 - coupling 0 - risk 1 = 4

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Core.Tests/media-sources.acceptance.cs::decode_order_follows_references_under_loss` (integration): for each of media transport's A7 (1% random loss), A8 (5%), A9 (Gilbert-Elliott 0.002 / 0.25 / all lost in bad) and A31 (the recovery frame dropped) runs, at their settings in `tests/Doment.Core.Tests/media-transport.acceptance.cs`, asserts over `DecodeOrder`: the first record is `Key`; frame numbers strictly rise; a key frame's reference is its own number; a delta's reference equals the previous record's frame; a recovery frame's reference is a frame among the previous 64 records and below its own number. Fails today because `DecodeOrder` does not exist.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test tests/Doment.Core.Tests --filter "FullyQualifiedName~decode_order_follows_references_under_loss"`
Expected: FAIL to build (`DecodeOrder` missing).

- [ ] **Step 3: Implement**

1. In `TransportScenario`, record a `DecodedRecord(frame, kind, reference)` each time the client side hands a frame to the sink, in that order, read from the frame's 16-byte header (today's format); expose the list as `DecodeOrder` on the result.
2. If the test fails on a rule (not on the build), stop: add a row to `docs/dforge/registers/2026-12-06-media-transport.md` naming the run, the frame and the rule broken (`bash /root/.claude-alt2/plugins/cache/darkraise/dforge/5.8.1/scripts/register add`), record a pending decision for the owner (`bash /root/.claude-alt2/plugins/cache/darkraise/dforge/5.8.1/scripts/auto-run decision add`), and do not change the client or loosen the rule (Global Constraints).

- [ ] **Step 4: Run test to verify it passes**

Run: the Step 2 command. Expected: PASS.

- [ ] **Step 5: Commit**

`git commit -m "test(media): check decode order under loss"` with the two files.

### Task 2: Frame format with the capture instant

**Files:**
- Modify: `src/Doment.Core/TestStream/ReferenceEncoder.cs` (`ReferenceFrames`, `Encode`)
- Modify: `src/Doment.Core/TestStream/TestDecoder.cs`
- Test: `tests/Doment.Core.Tests/ReferenceEncoderTests.cs`

**Interfaces:**
- Produces: Frame format (Contracts).

**Items:** 2
**Depends on:** Task 1
**Evaluation:** files 1 - spec 2 - coupling 2 - risk 1 = 6

- [ ] **Step 1: Extend the test `tests/Doment.Core.Tests/ReferenceEncoderTests.cs`**

- `ReferenceEncoderTests::header_carries_capture_instant` (unit): encoding a `CapturedFrame` with `Sequence` 5 and `Timestamp` 1,000,000 ticks on a `ManualClock` of frequency 10^9 writes byte 15 = 1 and bytes 16-23 = 1,000,000 big-endian, and `TryReadHeader` returns that `CaptureNs`; fails today because the header is 16 bytes with byte 15 = 0.
- `ReferenceEncoderTests::content_depends_on_capture_instant` (unit): two frames equal but for capture instant (1,000 and 1,001 ns) differ in their first content byte, and `ContentMatches` rejects one frame's content under the other's header; fails today because the seed ignores the capture instant.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test tests/Doment.Core.Tests --filter "FullyQualifiedName~ReferenceEncoderTests"`
Expected: FAIL to build (`TryReadHeader` missing).

- [ ] **Step 3: Implement**

1. `ReferenceFrames`: `HeaderBytes` 24; `Write(frame, reference, kind, captureNs, destination)`, `TryReadHeader` and `ContentMatches` as Contracts. The four-argument `Write(frame, reference, kind, destination)` stays and writes capture instant 0, and `Verify(uint, ReadOnlySpan<byte>)` stays as `TryReadHeader` plus `ContentMatches` (Contracts), so the hand-writing test fixtures and the worker and simulation tests compile and pass unchanged.
2. `ReferenceEncoder.Encode` writes `Nanoseconds.FromTicks(frame.Timestamp, clock.Frequency)`; the smallest frame is 24 bytes.
3. `TestDecoder` checks frames with `TryReadHeader` and `ContentMatches`.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 1800 bash build/check.sh test`. Expected: PASS.

- [ ] **Step 5: Commit**

`git commit -m "feat(teststream): add capture instant to frames"`.

### Task 3: Verifying sink

**Files:**
- Create: `src/Doment.Core/TestStream/VerifyingSink.cs`
- Test: `tests/Doment.Core.Tests/VerifyingSinkTests.cs`

**Interfaces:**
- Consumes: Frame format (Task 2).
- Produces: `VerifyingSink`, `SinkChecks`, `SinkRefusal`, `FrameVerdict` (Contracts, Sink); it implements nothing yet: Task 4 makes it an `IFrameSink`.

**Items:** 2
**Depends on:** Task 2
**Evaluation:** files 1 - spec 2 - coupling 1 - risk 0 = 4

- [ ] **Step 1: Write the failing test**

Table test `tests/Doment.Core.Tests/VerifyingSinkTests.cs::refuses_and_counts` (unit), `Start(120)` then a valid key frame 0 captured at 0 ns and valid deltas, then one row per case; each asserts the verdict, the counter that rose, and `FirstRefusal.Rule`:
- one changed content byte → `Corrupt`, `content`; byte 15 = 2 → `Corrupt`, `version`; frame field different from the transport number → `Corrupt`, `frame`;
- first frame a delta → `OrderBroken`, `first-key`; frame number equal to the last verified → `number`; delta referencing a frame other than the last verified → `delta-reference`; recovery referencing a never-verified frame → `recovery-reference`; key whose reference is not itself → `key-reference`;
- bytes 0-1 `X` `R` → `Corrupt`, `magic`; kind byte 3 → `Corrupt`, `kind`; total-size field one more than the length → `Corrupt`, `size`;
- a recovery frame referencing a frame verified 65 frames earlier (outside the 64-frame window) → `OrderBroken`, `recovery-reference`, and one referencing a frame verified 64 frames earlier → `Ok`;
- a delta refused for `content`, then a valid delta with the same number and the same reference → `Ok` (a refusal changes no ordering or timing state);
- capture 8,333,335 ns for frame 1 (grid 8,333,333 ± 1,000) → `Ok`; 8,334,400 → `TimingBroken`, `capture-grid`; frame 2 captured before frame 1 → `capture-order`;
- after two refusals, `FirstRefusal` is still the first one (frame, rule, expected and actual values).
Fails today because `VerifyingSink` does not exist.
- `VerifyingSinkTests::integrity_mode_skips_order_and_timing` (unit): with `SinkChecks.Integrity`, self-referencing key frames with arbitrary capture instants and a delta referencing nothing verified all return `Ok`, and a changed byte still returns `Corrupt`.
- `VerifyingSinkTests::allocates_nothing_per_frame` (unit, A16): over 1,200 valid frames, allocated bytes do not rise after frame 120.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test tests/Doment.Core.Tests --filter "FullyQualifiedName~VerifyingSinkTests"`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `FrameVerdict` (in `src/Doment.Core/Transport/IFrameSink.cs`'s namespace, declared in `VerifyingSink.cs` until Task 4 moves it), `SinkChecks`, `SinkRefusal` and `VerifyingSink` with `Start(int framesPerSecond)` and `FrameVerdict Frame(uint, ReadOnlySpan<byte>)` per Contracts. It runs spec section 7's three steps in order; the first failing step names the verdict and the rule; it keeps a 64-entry ring of verified frame numbers and capture instants plus the first frame and its capture, and allocates nothing per frame.

- [ ] **Step 4: Run test to verify it passes**

Run: the Step 2 command. Expected: PASS.

- [ ] **Step 5: Commit**

`git commit -m "feat(teststream): add the verifying sink"`.

### Task 4: IFrameSink returns a verdict

**Files:**
- Modify: `src/Doment.Core/Transport/IFrameSink.cs`
- Modify: `src/Doment.Core/TestStream/ReferenceEncoder.cs` (`ReferenceSink`), `src/Doment.Core/TestStream/VerifyingSink.cs`
- Modify: `src/Doment.Client/MediaPath.cs` (`Decode`)
- Modify: `tests/Doment.Core.Tests/TransportScenario.cs` (`bool verified = _sink.Frame(...)`), `tests/Doment.Host.Tests/MediaEndpointTests.cs` (`Unverified += _sink.Frame(...) ? 0 : 1`)
- Modify: the test sinks `CountingSink` (`tests/Doment.Client.Tests/MediaClientTests.cs`, `tests/Doment.Client.Tests/TransportRaceTests.cs`), `FlippingSink` (`tests/Doment.Client.Tests/walking-skeleton.acceptance.cs`), `RefusingSink` and `AcceptingSink` (`tests/Doment.Client.Tests/measurement-harness.acceptance.cs`)
- Modify: `tests/Doment.Core.Tests/ReferenceEncoderTests.cs` (its `sink.Frame(...)` assertions)
- Test: `tests/Doment.Client.Tests/MediaClientTests.cs`

**Interfaces:**
- Consumes: `VerifyingSink` (Task 3).
- Produces: Sink (Contracts): the `IFrameSink` shape every later task uses.

**Items:** 2
**Depends on:** Task 3
**Evaluation:** files 1 - spec 1 - coupling 3 - risk 1 = 6

- [ ] **Step 1: Extend the test `tests/Doment.Client.Tests/MediaClientTests.cs`**

- `MediaClientTests::refused_verdict_never_reaches_decoder` (integration over `MediaPath` with a stub `IFrameSink` returning `OrderBroken` for frame 3): frame 3 counts `decodeFailed` in the timeline, the decoder's decoded count does not include frame 3, and frames 2 and 4 decode; fails today because `IFrameSink.Frame` returns `bool`.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test tests/Doment.Client.Tests --filter "FullyQualifiedName~refused_verdict_never_reaches_decoder"`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

The interface is fixed by the spec, so its code is given:

```csharp
namespace Doment.Core.Transport;

public enum FrameVerdict { Ok, Corrupt, OrderBroken, TimingBroken }

public interface IFrameSink
{
    void Start(int framesPerSecond);

    FrameVerdict Frame(uint frameNumber, ReadOnlySpan<byte> bytes);
}
```

1. `FrameVerdict` moves here from `VerifyingSink.cs`; `VerifyingSink` declares `: IFrameSink`.
2. `ReferenceSink` implements it for the one task it still lives: `Start` does nothing, `Frame` returns `Ok` when `ReferenceFrames.Verify` passes and `Corrupt` otherwise.
3. `MediaPath.Decode` reads the verdict: `if (_sink.Frame(frameNumber, bytes) != FrameVerdict.Ok)` takes today's refusal branch unchanged. `TransportScenario` and `MediaEndpointTests` compare the verdict with `FrameVerdict.Ok` where they read a bool today.
4. Each test sink gains an empty `Start` and returns `Ok` where it returned `true` and `Corrupt` where it returned `false`; `RefusingSink` keeps refusing its frame, now as `Corrupt`.
5. In `ReferenceEncoderTests.cs`, each `Assert.True(sink.Frame(...))` becomes `Assert.Equal(FrameVerdict.Ok, sink.Frame(...))` and each `Assert.False(sink.Frame(...))` becomes `Assert.Equal(FrameVerdict.Corrupt, sink.Frame(...))`, messages kept.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 1800 bash build/check.sh test`. Expected: PASS.

- [ ] **Step 5: Commit**

`git commit -m "refactor(transport): return a verdict from the sink"`.

### Task 5: Commands and tests build the verifying sink

**Files:**
- Modify: `src/Doment.Client/MediaClient.cs` (StreamAccept calls `Start`), `src/Doment.Cli/ConnectCommand.cs`
- Modify: `tests/Doment.Core.Tests/TransportScenario.cs`
- Modify (each `new ReferenceSink()` becomes `new VerifyingSink(SinkChecks.Integrity)`, and each declaration typed `ReferenceSink` becomes typed `VerifyingSink` with that initialiser): `tests/Doment.Client.Tests/RunSummaryTests.cs`, `device-identity-sessions.acceptance.cs` (3 sites), `MediaClientTests.cs` (2, plus the `_inner` field of `CountingSink`), `SecureSessionTests.cs` (2), `WireFormatTests.cs`, `SessionPairTests.cs` (3), `ClientSessionTests.cs`, `KeyLeakTests.cs`, `measurement-harness.acceptance.cs` (2, plus the `_inner` field of `RefusingSink`), `walking-skeleton.acceptance.cs` (3, plus the `_inner` field of `FlippingSink`), `TransportRaceTests.cs` (the `_inner` field of `CountingSink`), all under `tests/Doment.Client.Tests/`; `tests/Doment.Core.Tests/ReferenceEncoderTests.cs` (the `var sink = new ReferenceSink();` site, the `new ReferenceSink()` in the encode helper, and that helper's `ReferenceSink? sink` parameter, which becomes `VerifyingSink? sink`); `tests/Doment.Host.Tests/MediaEndpointTests.cs` (the `_sink` field of `Viewer`). Every one of these sites uses `SinkChecks.Integrity`; after the change `rg ReferenceSink src tests` prints nothing.
- Modify: `tests/Doment.Client.Tests/SecureRawHost.cs` (`FramePackets` and `Frame` take a frame's kind, transport reference, in-band reference and capture instant)
- Modify: `src/Doment.Core/TestStream/ReferenceEncoder.cs` (delete `ReferenceSink`)
- Test: `tests/Doment.Client.Tests/media-sources.acceptance.cs`

**Interfaces:**
- Consumes: Sink (Task 4), Frame format (Task 2).

**Items:** 2
**Depends on:** Task 4
**Evaluation:** files 1 - spec 2 - coupling 2 - risk 1 = 6

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Client.Tests/media-sources.acceptance.cs::a10_connect_refuses_out_of_order_frame` (integration, a `SecureRawHost` that sends a valid key frame 0 then a delta 1 whose transport reference is 0, so the client's recovery tracker hands it to decode, and whose in-band header reference alone is 7: `FramePackets(1, reference: 0, headerReference: 7, captureNs: <its grid instant>)`): the client's sink counts `orderBroken` 1 with `firstRefusal` rule `delta-reference`, and the client exits 1; fails today because `connect` builds `ReferenceSink`, which checks bytes only.
- `media-sources.acceptance.cs::a10_connect_refuses_off_grid_frame` (integration, same host, delta 1 captured 2 ms off its 120 fps grid slot): `timingBroken` 1, exit 1.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test tests/Doment.Client.Tests --filter "FullyQualifiedName~a10_connect"`
Expected: FAIL (exit 0, counters absent).

- [ ] **Step 3: Implement**

1. `ConnectCommand` and `TransportScenario` build `new VerifyingSink(SinkChecks.All)`; `MediaClient` calls `_sink.Start(granted.FramesPerSecond)` when it handles StreamAccept. `MediaClient` exits 1 on a refused frame as it does for `corrupt` today (its counters and output are Task 6's).
2. `SecureRawHost.FramePackets(uint number, int? corruptByte = null, FrameKind? kind = null, uint? reference = null, uint? headerReference = null, long captureNs = 0)` and `Frame` with the same optional parameters: `kind` and `reference` default to today's (frame 0 a key frame referencing 0, every other a delta referencing the frame before), `reference` goes to `Packetiser.Load` (the transport reference the client's recovery tracker reads), `headerReference` defaults to `reference` and goes into the in-band header with `captureNs` through Frame format's `Write`. With no optional argument the packets are byte-for-byte today's.
3. Every fixture listed under Files builds `new VerifyingSink(SinkChecks.Integrity)`, which checks exactly what `ReferenceSink` did, so no closed-epic statement changes its meaning and none is rewritten. The new order and timing behaviour is tested by Task 3, this task's two tests and Task 15.
4. Delete `ReferenceSink`. `TransportScenario` builds `SinkChecks.All`, calls `_sink.Start(fps)` before its first frame, keeps `Unverified` as the count of non-`Ok` verdicts, and `DecodeOrder` reads the 24-byte header.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 1800 bash build/check.sh test`. Expected: PASS, including Task 1's test.

- [ ] **Step 5: Commit**

`git commit -m "feat(client): verify every frame with the sink"`.

### Task 6: Client sink reporting and the encodedToReceived stage

**Files:**
- Modify: `src/Doment.Core/Timing/FrameTimeline.cs`, `src/Doment.Core/Timing/TimelineSummary.cs`
- Modify: `src/Doment.Core/Timing/HarnessReport.cs`, `src/Doment.Client/ClientResult.cs`
- Modify: `src/Doment.Client/MediaClient.cs`
- Test: `tests/Doment.Core.Tests/FrameTimelineTests.cs`, `tests/Doment.Client.Tests/media-sources.acceptance.cs`

**Interfaces:**
- Consumes: Sink (Task 4); `SecureRawHost.FramePackets` with kind, references and capture instant (Task 5).
- Produces: Client reporting (Contracts).

**Items:** 2
**Depends on:** Task 5
**Evaluation:** files 1 - spec 2 - coupling 2 - risk 1 = 6

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Core.Tests/FrameTimelineTests.cs::encoded_to_received_counts_verified_frames` (unit): three frames with Timing (encoded 1, 2, 3 ms; received 5, 6, 30 ms), one shown, one `replaced`, one refused; asserts `encodedToReceived.count` 2 and its p50 4 ms; fails today because the stage does not exist.
- `FrameTimelineTests::capture_mismatch_counts_differences` (unit): a verified frame whose in-band capture is 1,000 ns and whose Timing says 2,000 ns counts `captureMismatch` 1; an equal pair counts 0; fails today because the timeline has no in-band capture.
- `tests/Doment.Client.Tests/media-sources.acceptance.cs::a11_capture_mismatch_fails_connect` (integration, a `SecureRawHost` that sends a Timing whose capture differs from the frame's): `captureMismatch` 1 and exit 1; fails today.
- `media-sources.acceptance.cs::a17_report_carries_sink_and_stage` (integration, a `SecureRawHost` that sends frames 0 to 19 on the 120 fps grid, each with its Timing and the same capture instant in-band: frame 0 a key frame, frames 6 and 10 recovery frames referencing 4 and 8, every other frame a delta over the frame before, each reference the same in the transport metadata and the in-band header; frames 5 and 9 carry one changed content byte. A refused frame is reported to the transport as undecodable, and no frame references 5 or 9, so every other frame reaches the sink): the JSON summary has `sink.verified` 18, `sink.corrupt` 2, `orderBroken`, `timingBroken`, `captureMismatch` and `referenceLost` 0, top-level `corrupt` 2, `firstRefusal` `{frame 5, rule content}`; the report's per-frame class of frames 5 and 9 is `corrupt`; standard error holds exactly one `sink refused frame 5 content expected` line and no line for frame 9; for each shown frame of the `--report-frames` report, its received instant less its encoded instant equals its `send` plus `receive` stage values, and `encodedToReceived.count` is the number of verified frames with a Timing. Fails today.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test tests/Doment.Core.Tests --filter "FullyQualifiedName~FrameTimelineTests"` and `timeout 900 dotnet test tests/Doment.Client.Tests --filter "FullyQualifiedName~a11_capture_mismatch_fails_connect|FullyQualifiedName~a17_report_carries_sink_and_stage"`
Expected: FAIL.

- [ ] **Step 3: Implement**

1. `FrameTimeline` records each frame's verdict and in-band capture instant (`Verified(uint frame, long captureNs)`, `Refused(uint frame, FrameVerdict verdict)`); `encodedToReceived` covers verified frames with a Timing, shown or replaced; `captureMismatch` is computed at summary time.
2. `HarnessReport` and `ClientResult` write the Contracts fields; `MediaClient` reads the counters and `FirstRefusal` from the sink, prints the refusal line once, and exits 1 under Contracts' rule.

- [ ] **Step 4: Run test to verify it passes**

Run: the Step 2 commands. Expected: PASS.

- [ ] **Step 5: Commit**

`git commit -m "feat(client): report sink counters and stage"`.

### Task 7: Stream bounds up to 7,680

**Files:**
- Modify: `src/Doment.Protocol/Media/MediaMessages.cs` (`MaxSide`), `src/Doment.Core/TestStream/TestCapture.cs`, `TestDecoder.cs`, `ReferenceEncoder.cs` (capabilities)
- Modify: the closed-epic tests that expect 257 refused: `tests/Doment.Host.Tests/walking-skeleton.acceptance.cs`, `tests/Doment.Protocol.Tests/walking-skeleton.acceptance.cs`, `tests/Doment.Protocol.Tests/StreamParametersTests.cs`, `tests/Doment.Host.Tests/HostEndpointTests.cs`, `tests/Doment.Core.Tests/ReferenceEncoderTests.cs`, `tests/Doment.EndToEnd.Tests/ClientProcessTests.cs` (`--size 257x1`), `tests/Doment.EndToEnd.Tests/walking-skeleton.acceptance.cs` (`--size 257x1`)
- Test: `tests/Doment.Host.Tests/media-sources.acceptance.cs`, `tests/Doment.Client.Tests/media-sources.acceptance.cs`

**Interfaces:**
- Produces: `MediaLimits.MaxSide` = 7,680.

**Items:** 1
**Depends on:** none
**Evaluation:** files 2 - spec 2 - coupling 1 - risk 1 = 6

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Host.Tests/media-sources.acceptance.cs::a15_side_bounds` (integration): a 2560 × 1440 StreamRequest is granted (StreamAccept with those fields); width 7,681 and height 7,681 each get StreamBusy reason 2. Fails today because 2,560 > 256.
- `tests/Doment.Client.Tests/media-sources.acceptance.cs::a15_connect_side_bounds` (unit, `ConnectOptions.TryParse`): `--size 2560x1440` and `--size 7680x7680` parse; `--size 7681x1440` and `--size 1440x7681` return false (the usage error, exit 2). Fails today because 2,560 > 256.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test tests/Doment.Host.Tests --filter "FullyQualifiedName~a15_side_bounds"` and `timeout 900 dotnet test tests/Doment.Client.Tests --filter "FullyQualifiedName~a15_connect_side_bounds"`
Expected: FAIL (StreamBusy and refusal for 2,560).

- [ ] **Step 3: Implement**

1. `MaxSide` 7,680; test-stream capture, decoder and encoder capabilities 7,680 × 7,680; frame rate stays 10 to 120.
2. Rewrite the closed-epic statements that expect 257 refused to expect 7,681 refused (`257x1` becomes `7681x1`), keeping their identifiers; the EndToEnd edits change data rows only and add no test class.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 1800 bash build/check.sh test`. Expected: PASS.

- [ ] **Step 5: Commit**

`git commit -m "feat(media): allow sides up to 7680"`; the body names each rewritten statement.

### Task 8: Frame sizes behind IFrameSizes

**Files:**
- Create: `src/Doment.Core/TestStream/IFrameSizes.cs` (`IFrameSizes`, `ConstantSizes`)
- Modify: `src/Doment.Core/TestStream/ReferenceEncoder.cs`
- Test: `tests/Doment.Core.Tests/ReferenceEncoderTests.cs`

**Interfaces:**
- Consumes: Frame format (Task 2).
- Produces: Sizes (Contracts).

**Items:** 1
**Depends on:** Task 2
**Evaluation:** files 1 - spec 2 - coupling 2 - risk 0 = 5

- [ ] **Step 1: Extend the test `tests/Doment.Core.Tests/ReferenceEncoderTests.cs`**

- `ReferenceEncoderTests::sizes_come_from_frame_sizes_and_are_clamped` (unit): with an `IFrameSizes` stub returning 10, then 10,000,000, at 20,000 kbit/s and 120 fps into a 83,332-byte destination, the frames are 24 bytes and 83,332 bytes, both `CodecStatus.Ok`; the stub saw `(Key, 20833)` first and `(Delta, 20833)` next. Fails today because the encoder computes sizes itself and returns `Unsupported` when the destination is short.
- `ReferenceEncoderTests::allocates_nothing_per_frame` (unit, A16, the encoder with `ConstantSizes`): `GC.GetAllocatedBytesForCurrentThread` does not rise over frames 121 to 1,200. It guards the change rather than failing first; Tasks 10 and 13 measure the encoder with the other two sources.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test tests/Doment.Core.Tests --filter "FullyQualifiedName~ReferenceEncoderTests"`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `IFrameSizes`, `ConstantSizes` as Contracts. `ReferenceEncoder` takes `IFrameSizes` (two-argument constructor uses `ConstantSizes`), computes the budget `target kbps × 125 / fps`, asks `Next(kind, budget)` once per encoded frame, and clamps to `[24, destination.Length]` (Contracts), so the production path clamps to the ring slot the host sized from the grant.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 1800 bash build/check.sh test`. Expected: PASS (today's sizes unchanged under `ConstantSizes`).

- [ ] **Step 5: Commit**

`git commit -m "feat(teststream): take frame sizes from IFrameSizes"`.

### Task 9: Trace reader

**Files:**
- Create: `src/Doment.Core/TestStream/Trace.cs` (`Trace`, `TraceReader`, `TraceResult`, `TraceRejection`)
- Test: `tests/Doment.Core.Tests/TraceReaderTests.cs`

**Interfaces:**
- Produces: Traces (Contracts).

**Items:** 1
**Depends on:** none
**Evaluation:** files 1 - spec 2 - coupling 0 - risk 1 = 4

- [ ] **Step 1: Write the failing test**

Table test `tests/Doment.Core.Tests/TraceReaderTests.cs::a1_rejections` (unit, `TraceReader.Parse`), one row per spec section 8 rule with the expected `(Reason, Line)`: bad magic word → `header`, 1; version 2 → `header`, 1; width 7,681 → `header-bounds`, 1; fps 121 → `header-bounds`, 1; kind `x` on line 3 → `frame`, 3; size `12a` → `frame`, its line; on line 2 size `0` → `frame-bytes`, 2; on line 3 size `8388609` → `frame-bytes`, 3; on line 4 size `99999999999999999999` (above the limit and above `long`) → `frame-bytes`, 4; height 0 → `header-bounds`, 1; bitrate 499 and 100,001 → `header-bounds`, 1; segment label `Still` (upper case) on line 2 → `frame`, 2; `TraceReader.Read` of a temporary file of 32 MiB plus 1 byte → `unreadable`, none; a last line without its LF → `encoding`, that line; labels on line 2 but not line 4 → `segments`, 4; 432,001 frame lines → `frame-count`, 432,002; header only → `frame-count`, none; only `d` lines → `no-key`, none; a CR on line 2 → `encoding`, 2; invalid UTF-8 on line 3 → `encoding`, 3; and `TraceReader.Read` of a missing path → `unreadable`, none. Each asserts `Message("p")` (`trace p line <n>: <reason>` or `trace p: <reason>`) and that nothing throws. Fails today because the reader does not exist.
- `TraceReaderTests::reads_well_formed_trace` (unit): a header `doment-trace 1 game 2560x1440 120 50000 x264` and lines `k 30000 motion`, `d 20000 motion`, `d 41000 cut` give those fields, `Sizes` [30000, 20000, 41000], `Key` [true, false, false], `Segments`, `BudgetBytes` 52,083.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test tests/Doment.Core.Tests --filter "FullyQualifiedName~TraceReaderTests"`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `TraceReader.Parse` checks lines in file order, `encoding` before the line's own rule, file-level rules after the last line (spec section 8); `Read` rejects missing, unreadable or above 32 MiB as `unreadable` and parses the bytes. Never throws.

- [ ] **Step 4: Run test to verify it passes**

Run: the Step 2 command. Expected: PASS.

- [ ] **Step 5: Commit**

`git commit -m "feat(teststream): read size traces"`.

### Task 10: Trace replay

**Files:**
- Create: `src/Doment.Core/TestStream/TraceReplay.cs`
- Test: `tests/Doment.Core.Tests/TraceReplayTests.cs`

**Interfaces:**
- Consumes: Sizes (Task 8), Traces (Task 9).
- Produces: `TraceReplay` (Contracts).

**Items:** 1
**Depends on:** Task 8, Task 9
**Evaluation:** files 1 - spec 2 - coupling 1 - risk 0 = 4

- [ ] **Step 1: Write the failing test**

- `TraceReplayTests::a4_scales_by_budget` (unit): a trace at 30,000 kbit/s, 120 fps (budget 31,250) with sizes `k 60000`, `d 100`, `d 31250`, `d 90000`: replayed through `ReferenceEncoder` at its own bitrate the frames are 60,000 (the first, a key frame), 100, 31,250, 90,000; at 15,000 kbit/s they are 30,000, 50, 15,625, 45,000; at 3,000 kbit/s, 120 fps (budget 3,125) into a 12,500-byte destination (the ring bound, four budgets), the 90,000 frame scales to 9,000 and the 100-byte frame to 24 (10 rounded, raised to the header); a trace frame of 200,000 at its own bitrate into a 125,000-byte destination (the ring bound at 30,000 kbit/s) is clamped to 125,000. The same trace at 60 fps and 15,000 kbit/s (budget 31,250) gives the recorded sizes. Fails today because `TraceReplay` does not exist.
- `TraceReplayTests::a5_answers_requests` (unit): a key request at position 3 gives a key frame sized as the trace's key frames in turn (scaled, at least the budget) and advances the position by one; a recovery request gives the next trace frame's size; a recorded `k` reached without a request is sent as a delta of its size; after the last frame the next is frame 1's size.
- `TraceReplayTests::allocates_nothing_per_frame` (unit, A16): `ReferenceEncoder` driven by `TraceReplay` over a 5,400-frame run of a 3,600-frame trace (so the wrap is measured) allocates nothing after frame 120.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test tests/Doment.Core.Tests --filter "FullyQualifiedName~TraceReplayTests"`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `TraceReplay.Next(kind, budget)`: scale = budget ÷ `trace.BudgetBytes`; sizes rounded half away from zero; key sizes cycle through the trace's `k` sizes, at least the budget; position advances one per call and wraps (spec section 6). The encoder clamps.

- [ ] **Step 4: Run test to verify it passes**

Run: the Step 2 command. Expected: PASS.

- [ ] **Step 5: Commit**

`git commit -m "feat(teststream): replay size traces"`.

### Task 11: trace.sh, ffmpeg on CI and the acceptance script

**Files:**
- Create: `tools/media-traces/trace.sh`
- Create: `tests/build/media-sources.acceptance.sh`
- Modify: `build/ci.sh` (`verify` tool list, `REPO_SUITES`), `tests/build/ci-pushed-branches.acceptance.sh` (`CI_TOOLS`, package map), `tests/build/network-test-bench.acceptance.sh` (`CI_TOOLS`), `tests/build/ci-pushed-branches.qa.acceptance.sh` (tool loop), `docs/third-party-exceptions.md` (B4), `docs/dforge/gates.md` (script count)

**Interfaces:**
- Produces: `trace.sh` (Contracts); the acceptance script, extended by Tasks 12, 14 and 16.

**Items:** 1
**Depends on:** Task 9
**Evaluation:** files 2 - spec 2 - coupling 1 - risk 1 = 6

- [ ] **Step 1: Write the failing test**

- `tests/build/media-sources.acceptance.sh` case `a2_trace_matches_ffprobe` (integration): ffmpeg encodes 2 s of `testsrc2=size=320x180:rate=120` with libx264 (`-bf 0`) into a raw H.264 stream and into Matroska muxed as `record-nvenc.sh` will mux; `trace.sh --content t --encoder x264 --fps 120 --bitrate 2000` writes a trace whose header reads `doment-trace 1 t 320x180 120 2000 x264` and whose frame lines equal `ffprobe -select_streams v:0 -show_packets` (size, key flag) line for line; a clip encoded with `-bf 2` exits 1 naming the first reordered packet; a `--segments` file with one line too few exits 1. Fails today because `trace.sh` does not exist.
- case `missing_ffmpeg_named` (integration): with `PATH` stripped of ffmpeg, the script fails first with `ffmpeg missing on the runner`.
- `tests/build/ci-pushed-branches.acceptance.sh`'s tool-list check (extend its existing case): `verify` names `ffmpeg` and `ffprobe` with package `ffmpeg`.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 bash tests/build/media-sources.acceptance.sh`
Expected: FAIL (`trace.sh` missing).

- [ ] **Step 3: Implement**

1. `trace.sh` per spec section 4 and Contracts: width and height from ffprobe's stream entry, fps from `--fps` (10 to 120), exit 1 on a packet without pts or dts and on pts order differing from dts order. Check whether ffprobe gives pts and dts for the raw H.264 clip; if not, drop the raw-stream clip from A2 and say so in the commit body (spec F12).
2. The acceptance script starts with the ffmpeg, ffprobe and `libx264` checks, reads `DOMENT_CHECK_TIMING_TESTS` into its own variable before its `unset` line, and has one function per statement as the other acceptance scripts do.
3. `build/ci.sh`: `ffmpeg:ffmpeg ffprobe:ffmpeg` in `verify`; `media-sources.acceptance.sh` after `media-transport.acceptance.sh` in `REPO_SUITES`; the mirrors listed under Files; `docs/dforge/gates.md`'s count; B4 in `docs/third-party-exceptions.md` (ffmpeg and ffprobe, used for recording and converting size traces, LGPL-2.1-or-later and GPL-2.0-or-later with libx264, approved 2026-12-09).
4. Add the owner action as a row: `bash /root/.claude-alt2/plugins/cache/darkraise/dforge/5.8.1/scripts/register add docs/dforge/registers/2026-12-09-media-sources.md "Owner action: add ffmpeg with libx264 to ghr's managed packages on the runner host before pushing the build/ci.sh verify change"`.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 bash tests/build/media-sources.acceptance.sh` and `timeout 900 bash tests/build/ci-pushed-branches.acceptance.sh`. Expected: PASS.

- [ ] **Step 5: Commit**

`git commit -m "feat(tools): convert recordings to size traces"`.

### Task 12: Recorded desktop and game traces

**Files:**
- Create: `tools/media-traces/record.sh`, `tools/media-traces/record-nvenc.sh`, `tools/media-traces/README.md`, `tools/media-traces/desktop-1440p120.trace`, `tools/media-traces/game-1440p120.trace`
- Test: `tests/Doment.Core.Tests/media-sources.acceptance.cs`

**Interfaces:**
- Consumes: `trace.sh` (Task 11), Traces (Task 9).
- Produces: the committed traces (Contracts).

**Items:** 1, 4
**Depends on:** Task 11
**Evaluation:** files 2 - spec 2 - coupling 1 - risk 0 = 5

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Core.Tests/media-sources.acceptance.cs::a3_trace_shapes` (unit, reads the committed traces): desktop header `desktop 2560x1440 120 30000 x264`, median frame ≤ 5% of 31,250 and p99 ≥ 50%; game header `game 2560x1440 120 50000 x264`, median from 50% to 110% of 52,083; in both the key frame ≥ 2 × the budget and no frame > 4 ×; every `cut` frame of the game trace ≥ 1.5 × its budget; both 3,600 frames with segment labels from spec section 4's lists. Fails today because the traces do not exist.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test tests/Doment.Core.Tests --filter "FullyQualifiedName~a3_trace_shapes"`
Expected: FAIL (file not found).

- [ ] **Step 3: Implement**

1. `record.sh` per spec section 4. It renders one `-filter_complex` graph per content from `lavfi` sources at 2560 × 1440 and 120 fps, each segment ending in `format=yuv420p,setsar=1` and joined with `concat=n=<segments>:v=1:a=0`, so one encode covers 30 s with one key frame. Text uses the font `fc-match -f '%{file}' monospace` prints (Assumptions) and a 300-line text file the script writes. The desktop base `B` is `color=c=0x1e3a5f:s=2560x1440:r=120` with `drawbox` a taskbar (`y=1392:h=48:c=0x202020:t=fill`) and a window (`x=400:y=200:w=1400:h=900:c=0xf0f0f0:t=fill`) holding the first 40 text lines (`drawtext`, `x=420:y=220`, size 22, black).
   - `still` 10 s: `B`.
   - `typing` 6 s: `B` plus `drawtext=text='%{eif\:floor(t*5)\:d}':x=420:y=1060` (five changes a second in one text line).
   - `scroll` 5 s: `B` with the window's text drawn from all 300 lines at `y=220-mod(t*1200\,6000)` (the page moves every frame).
   - `drag` 4 s: `B` with the window box and its text at `x=400+t*300` (`drawbox` and `drawtext` take `t` in their position expressions).
   - `video` 5 s: `B` overlaid with `testsrc2=s=640x360:r=120` at `x=1000:y=500`.
   - Game, six 5 s segments, each followed by `noise=alls=12:allf=t`: `mandelbrot=s=2560x1440:r=120`; `life=s=640x360:r=120:mold=10:ratio=0.5,scale=2560:1440:flags=neighbor`; `cellauto=s=640x360:r=120:rule=110,scale=2560:1440:flags=neighbor`; `testsrc2=s=2560x1440:r=120`; `gradients=s=2560x1440:r=120:speed=0.05`; `mandelbrot=s=2560x1440:r=120:start_scale=1.5`. The first frame of segments 2 to 6 is labelled `cut`, every other frame `motion`.
   The script writes one segment label per frame from these durations. Encoding: libx264 into Matroska with `-preset veryfast -tune zerolatency -bf 0 -g 100000 -x264-params scenecut=0`, `-b:v` = `-maxrate` = the content's bitrate, `-bufsize` four frame intervals (bitrate × 4 ÷ 120); then `trace.sh --encoder x264 --fps 120`.
   Tunable if A3 fails: the noise strength `alls` (8 to 30), the scroll and drag speeds, and the generators' own parameters. Not tunable: the encoder settings, the segment durations and A3's bounds.
2. Run it (`timeout 1800`) for both contents and commit the two traces. If A3 fails, change only the tunable content parameters above; if no content reaches A3 after three attempts, stop for an owner ruling (`bash /root/.claude-alt2/plugins/cache/darkraise/dforge/5.8.1/scripts/auto-run decision add`).
3. `record-nvenc.sh` (ddagrab at 120 fps into `h264_nvenc`, low-latency CBR, buffer of four frame intervals, no B-frames, 2560 × 1440, Matroska, 30 s) and the README (its use in Git Bash on Windows and the `trace.sh --encoder nvenc` step for media-sources register row 4).

- [ ] **Step 4: Run test to verify it passes**

Run: the Step 2 command. Expected: PASS.

- [ ] **Step 5: Commit**

`git commit -m "feat(tools): record desktop and game traces"`.

### Task 13: Synthetic content model

**Files:**
- Create: `src/Doment.Core/TestStream/ContentModel.cs` (`ContentModelData`, `ContentState`, `ContentModel`), `src/Doment.Core/TestStream/ContentModels.cs`
- Test: `tests/Doment.Core.Tests/ContentModelFitTests.cs`, `tests/Doment.Core.Tests/ContentModelTests.cs`

**Interfaces:**
- Consumes: Sizes (Task 8), Traces (Task 9), the committed traces (Task 12).
- Produces: Synthetic (Contracts).

**Items:** 1
**Depends on:** Task 12
**Evaluation:** files 2 - spec 2 - coupling 1 - risk 0 = 5

- [ ] **Step 1: Write the failing test**

- `ContentModelFitTests::a6_models_match_fit` (unit): fitting each committed trace (state quantiles from its `d` frames per label; dwell = mean run length per label in file order, not joined across the wrap; transitions counted cyclically; `KeyRelative` = mean key size ÷ budget) equals `ContentModels.Desktop` and `ContentModels.Game` to 6 significant digits; on a mismatch the failure message prints the C# initializer that would match. Fails today because the types do not exist.
- `ContentModelTests::a7_matches_trace_per_state` (unit): over 432,000 frames with seed 1 at each trace's budget, each state's drawn sizes are within 15% (relative, or 200 bytes under 1,333 bytes) of the trace's labelled `d` frames at p10, p50, p90, p99, and each state's share is within 5 percentage points of the trace's.
- `ContentModelTests::a8_seeded_and_covers_states` (unit): seeds 1 and 1 give equal size and kind sequences over 5,400 frames; seeds 1 and 2 differ; with seed 1 `Desktop` enters all five states within 5,400 frames (via `CurrentState`) and `Game` reaches `cut` within 1,200.
- `ContentModelTests::a19_line_of_states_cycles` (unit): a hand-made three-state model fitted from a trace whose labels run `a`, `b`, `c` once visits all three repeatedly over 36,000 frames.
- `ContentModelTests::dwell_and_key_rules` (unit): a state with mean dwell 1 always lasts 1 frame; a mean of 10 gives dwells from 5 to 15; `Next(Key, b)` returns `max(b, KeyRelative × b)` and advances the state by one frame without a size draw; the model starts in the trace's first state.
- `ContentModelTests::allocates_nothing_per_frame` (unit, A16): `ReferenceEncoder` driven by `ContentModel(ContentModels.Desktop, 1)` over 5,400 frames allocates nothing after frame 120.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test tests/Doment.Core.Tests --filter "FullyQualifiedName~ContentModel"`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `ContentModel` per spec section 5 and Contracts: one SplitMix64 stream from the seed; inverse-transform sampling over the 11 quantiles with linear interpolation; dwell uniform in [0.5, 1.5) × mean, rounded half up, at least 1.
2. The fitter lives in `ContentModelFitTests`; run it, paste its printed initializers into `ContentModels.cs`, rerun.

- [ ] **Step 4: Run test to verify it passes**

Run: the Step 2 command. Expected: PASS.

- [ ] **Step 5: Commit**

`git commit -m "feat(teststream): add fitted content models"`.

### Task 14: listen content, trace and seed options

**Files:**
- Modify: `src/Doment.Agent/ListenCommand.cs` (options, start line, link factory)
- Test: `tests/build/media-sources.acceptance.sh`

**Interfaces:**
- Consumes: Sizes (Task 8), Traces (Task 9), `TraceReplay` (Task 10), Synthetic (Task 13).
- Produces: listen (Contracts).

**Items:** 1
**Depends on:** Task 10, Task 13
**Evaluation:** files 1 - spec 2 - coupling 1 - risk 1 = 5

- [ ] **Step 1: Write the failing test**

- `tests/build/media-sources.acceptance.sh` case `a14_content_options` (integration, the built `doment-agent`): `--content desktop` prints `content desktop seed 1`; `--content game --seed 7` prints `content game seed 7`; `--trace tools/media-traces/game-1440p120.trace` prints `content trace game frames 3600`; no option prints `content reference`; `--seed 7 --content reference` is accepted; `--content desktop --trace x`, `--content film` and `--seed -1` each exit 2 with the usage line. Fails today because the options do not exist.
- case `a1_bad_trace_exits_2` (integration): `--trace` of a file whose line 3 is `x 10` prints `trace <path> line 3: frame` and exits 2; a trace with no `k` line prints `trace <path>: no-key` and exits 2 before listening (A19).
- case `a2_converted_trace_is_accepted` (integration): the case encodes the same 2 s Matroska clip as Task 11's `a2_trace_matches_ffprobe` and runs `trace.sh` on it itself; that trace is accepted by the built `doment-agent listen --trace <it>` (it prints `content trace t frames 240` and listens), which is A2's "the reader accepts it".
- `tests/build/media-sources.acceptance.sh` case `a14_release_listen_streams_each_source` (integration): release `listen --content desktop`, `--content game --seed 7` and `--trace <committed game trace>` each stream a paired 600-frame `connect --size 2560x1440 --fps 120` over loopback with sink counters 0; with no option the media transport's A27 `clean` harness run still reports shown 600 (its existing case is rerun, not copied).

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 1800 bash tests/build/media-sources.acceptance.sh`
Expected: FAIL (`a14_content_options`: unknown option `--content`).

- [ ] **Step 3: Implement**

1. `ListenCommand.TryParse` is shared by release and simulation builds (only the `--yes` usage text is under `#if DOMENT_SIMULATION`), so the spec's "Simulation builds take the same options" holds by construction; Task 16's harness scenarios run them on simulation builds. Parse the options per Contracts; read a trace once at start; build `ConstantSizes`, `ContentModel(ContentModels.<x>, seed)` or `TraceReplay(trace)` per session in the link factory, so each session starts from the seed and trace frame 1; print the start line once.

- [ ] **Step 4: Run test to verify it passes**

Run: the Step 2 command. Expected: PASS.

- [ ] **Step 5: Commit**

`git commit -m "feat(agent): choose content, trace and seed"`.

### Task 15: Link-model runs of every source

**Files:**
- Modify: `tests/Doment.Core.Tests/TransportScenario.cs` (`Sizes`, `Width`, `Height`, `EncodedToDecodable`)
- Test: `tests/Doment.Core.Tests/media-sources.acceptance.cs`

**Interfaces:**
- Consumes: Sink (Task 4), Sizes (Task 8), `TraceReplay` (Task 10), Synthetic (Task 13), the committed traces (Task 12).
- Produces: TransportScenario (Contracts).

**Items:** 2, 3
**Depends on:** Task 13
**Evaluation:** files 1 - spec 2 - coupling 2 - risk 1 = 6

- [ ] **Step 1: Write the failing test**

- `media-sources.acceptance.cs::a9_every_source_verifies` (integration, `TimedGroup`): no loss, 2560 × 1440, 120 fps, `--bitrate` = `--max-bitrate` = the content's bitrate (reference 50,000): synthetic desktop 5,400 frames, each committed trace's replay 3,600, reference and synthetic game 1,200; each ends with `corrupt`, `orderBroken`, `timingBroken`, `captureMismatch`, `lostInNetwork`, `referenceLost` and `decodeFailed` all 0. Fails today because `Sizes` does not exist.
- `media-sources.acceptance.cs::a12_transport_bound` (integration, `TimedGroup`, theory over twelve rows): `ContentModels.Game` (seed 1) and the game trace's replay, 2,400 frames at 50,000 kbit/s; `ContentModels.Desktop` (seed 1) and the desktop trace's replay, 5,400 frames at 30,000 kbit/s; each at 0%, 1% and 5% random loss on the default 1 ms link; presented ≥ 99% of requested at 0% and 1%, ≥ 95% at 5%; over every presented frame `EncodedToDecodable` less 1 ms is ≤ 8 ms at p50 and ≤ 16 ms at p99; sink counters 0.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 1800 dotnet test tests/Doment.Core.Tests --filter "FullyQualifiedName~a9_every_source_verifies|FullyQualifiedName~a12_transport_bound"`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `TransportScenario` builds its `ReferenceEncoder` with `settings.Sizes?.Invoke() ?? new ConstantSizes()` (its destination is already sized 4 × the budget at the maximum, `TransportScenario.cs:183`), computes `CaptureMismatch` and the sink counters per Contracts, passes `Width`/`Height` as capture metadata, and records `EncodedToDecodable` per presented frame (equal to `CaptureToReceive` there, as its encoder takes no virtual time).
2. A miss on a bound or share stops the run for the owner (Global Constraints); record the measured numbers in the pending decision.

- [ ] **Step 4: Run test to verify it passes**

Run: the Step 2 command. Expected: PASS.

- [ ] **Step 5: Commit**

`git commit -m "test(media): run every source over the link model"`.

### Task 16: Exit-criterion bench scenarios

**Files:**
- Create: `tools/harness/desktop-1440p120-loss0.json`, `-loss1.json`, `-loss5.json`, `tools/harness/game-1440p120-loss0.json`, `-loss1.json`, `-loss5.json`
- Modify: `tests/build/media-sources.acceptance.sh`

**Interfaces:**
- Consumes: listen (Task 14), Client reporting (Task 6).
- Produces: Harness scenarios (Contracts).

**Items:** 3
**Depends on:** Task 14, Task 15
**Evaluation:** files 1 - spec 2 - coupling 1 - risk 0 = 4

- [ ] **Step 1: Extend the test `tests/build/media-sources.acceptance.sh`**

- case `a13_exit_scenarios` (e2e): runs the six scenarios with `tools/harness.sh run`; always asserts each completes, its report's `sink` counters are 0 and it carries `sink` and `stages.encodedToReceived`; when the saved `DOMENT_CHECK_TIMING_TESTS` was unset or `run`, also asserts `sink.verified` ≥ 99% of requested at loss 0 and 1 and ≥ 95% at loss 5, and `encodedToReceived` p50 − 1 ms ≤ 8 ms and p99 − 1 ms ≤ 16 ms; under `skip` it prints those values as one `::notice::` line per scenario. Fails today because the scenario files do not exist.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 3600 bash tests/build/media-sources.acceptance.sh`
Expected: FAIL (`harness: no scenario`).

- [ ] **Step 3: Implement**

1. The six files from `tools/harness/clean.json`'s shape: both nodes' `up` at `delayMs` 1 and `lossPercent` 0, 1 or 5; agent `listen --content desktop|game --seed 1`; client `connect --frames 5400` (desktop) or `--frames 1200` (game) `--fps 120 --size 2560x1440 --refresh 120 --bitrate 30000 --max-bitrate 30000` (desktop) or `50000` (game) `--report report.json --report-frames`; desktop files `"timeoutSeconds": 120`.
2. If a run misses a bound locally, stop for the owner with the numbers (Global Constraints); a runner that cannot complete a run later becomes a register row with a floor, not a removed check.

- [ ] **Step 4: Run test to verify it passes**

Run: the Step 2 command (local, timing checks on). Expected: PASS.

- [ ] **Step 5: Commit**

`git commit -m "test(media): add 1440p120 exit scenarios"`.

### Task 17: Architecture record and the exit-criterion record

**Files:**
- Modify: `docs/architecture.md`, `docs/dforge/registers/2026-11-24-m2-sessions-transport.md` (row 3 note), `docs/dforge/registers/2026-12-09-media-sources.md` (rows cite statements)

**Interfaces:**
- Consumes: everything above.

**Items:** 3
**Depends on:** Task 16
**Evaluation:** files 1 - spec 2 - coupling 0 - risk 0 = 3

- [ ] **Step 1: No new test, because the changes are prose no script reads; A18 is a demo statement and the final review reads it**

- [ ] **Step 2: Write the record**

1. `docs/architecture.md`: the spec section 10 list — Module map `Doment.Core` and `Doment.Simulation` rows; the Media transport "Test stream" paragraph (24-byte header, `IFrameSizes`, `VerifyingSink`, `MaxSide` 7,680); the commands paragraph (`listen --content`, `--trace`, `--seed`); harness report fields (`sink`, `encodedToReceived`); the Runners paragraph's package list and the `build/ci.sh` section (script count, list, `quick`); Rules handed to later epics (Encoder control logic keeps `IFrameSizes` and re-bases the sink's grid on a frame-rate change; M6 and M7 own real bitstream replay; M7 owns variable capture timing and the trace format version that records it).
2. Run `timeout 3600 bash tests/build/media-sources.acceptance.sh` locally with timing checks on, and write each scenario's `sink.verified`/requested and `encodedToReceived` p50 and p99 with the date and commit into the M2 register's row 3 note (`bash /root/.claude-alt2/plugins/cache/darkraise/dforge/5.8.1/scripts/register set ... --note`).
3. Set the media-sources register rows' Acceptance cells to the statements that discharge them (row 1: A1-A8, A14-A16, A18, A19; row 2: A9-A11, A17; row 3: A12, A13).

4. Put the owner action (Contracts) in the run's final report as its first line.

- [ ] **Step 3: Verify**

Run: `bash /root/.claude-alt2/plugins/cache/darkraise/dforge/5.8.1/scripts/register check docs/dforge/registers/2026-12-09-media-sources.md` and the Integration check. Expected: `0 errors`; PASS.

- [ ] **Step 4: Commit**

`git commit -m "docs(architecture): record media sources"`.
