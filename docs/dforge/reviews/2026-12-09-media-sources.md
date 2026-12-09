# Review record: 2026-12-09-media-sources

Plan: docs/dforge/plans/2026-12-09-media-sources.md
Retained: 2026-12-10

Review depth: full (spec)
Acceptance QA: complete — 15 pass, 2 fail, 0 flaky, 1 cannot-test, 1 demo
final review lens security — 0 Critical, 1 Important, 0 Minor; fixed 1, rejected 0
final review lens silent-failures — 0 Critical, 0 Important, 0 Minor; fixed 0, rejected 0
final review lens test-quality — 0 Critical, 5 Important, 0 Minor; fixed 3, rejected 2
final review lens code-quality — 0 Critical, 3 Important, 0 Minor; fixed 3, rejected 0; parts lang-bash=1,lang-csharp=0,type-design=0,docs-comments=2
Test ratio: 3779 test / 8992 code lines (6d1a820..8e74ad0)
Final review: clean (commits 6d1a820..8e74ad0)

## Amendments

## A1 — Task 6
Reason: `MediaPath.Decode` is where the verdict and bytes are, so Task 6 must modify it.
Cost if wrong: one extra Files entry.
### Old
````text
- Modify: `src/Doment.Client/MediaClient.cs`
````
### New
````text
- Modify: `src/Doment.Client/MediaClient.cs`, `src/Doment.Client/MediaPath.cs` (`Decode` hands the verdict and the in-band capture instant to the timeline)
````

## A2 — Task 6
Reason: `IFrameSink` exposes no counters, wrapper test sinks must keep reporting `corrupt`, and order and timing refusals must not count as `corrupt`.
Cost if wrong: `firstRefusal` is null for wrapper test sinks.
### Old
````text
1. `FrameTimeline` records each frame's verdict and in-band capture instant (`Verified(uint frame, long captureNs)`, `Refused(uint frame, FrameVerdict verdict)`); `encodedToReceived` covers verified frames with a Timing, shown or replaced; `captureMismatch` is computed at summary time.
2. `HarnessReport` and `ClientResult` write the Contracts fields; `MediaClient` reads the counters and `FirstRefusal` from the sink, prints the refusal line once, and exits 1 under Contracts' rule.
````
### New
````text
1. `FrameTimeline` records each frame's verdict and in-band capture instant (`Verified(uint frame, long captureNs)`, `Refused(uint frame, FrameVerdict verdict)`) and counts `verified`, `corrupt`, `orderBroken` and `timingBroken` from those calls; `encodedToReceived` covers verified frames with a Timing, shown or replaced; `captureMismatch` is computed at summary time. `MediaPath.Decode` makes the calls: on `Ok` it reads the capture instant with `ReferenceFrames.TryReadHeader` and calls `Verified` before decoding; on any other verdict it calls `Refused` (which counts `decodeFailed` as `DecodeFailed` does today) in place of `DecodeFailed` and returns `FrameOutcome.Refused`.
2. `HarnessReport` and `ClientResult` write the Contracts fields. The `sink` counters come from the timeline, not from the sink object, because `MediaClient` holds an `IFrameSink` and the closed-epic test sinks wrap one (`FlippingSink` must still give top-level `corrupt` 1). `MediaClient` drops its own `_corrupt` counter: top-level `corrupt` is the timeline's `corrupt`, so an order or timing refusal does not count as corrupt. `firstRefusal` is the sink's `FirstRefusal` when the client's sink is a `VerifyingSink`, and `null` otherwise. `MediaClient` prints the refusal line once, when `firstRefusal` is not null, and exits 1 under Contracts' rule.
````

## A3 — Task 5
Reason: the a10 tests cannot reach `ConnectCommand`. Through a shared factory they fail first and run the exact sink `connect` builds.
Cost if wrong: one one-line public static method.
### Old
````text
- `tests/Doment.Client.Tests/media-sources.acceptance.cs::a10_connect_refuses_out_of_order_frame` (integration, a `SecureRawHost` that sends a valid key frame 0 then a delta 1 whose transport reference is 0, so the client's recovery tracker hands it to decode, and whose in-band header reference alone is 7: `FramePackets(1, reference: 0, headerReference: 7, captureNs: <its grid instant>)`): the client's sink counts `orderBroken` 1 with `firstRefusal` rule `delta-reference`, and the client exits 1; fails today because `connect` builds `ReferenceSink`, which checks bytes only.
- `media-sources.acceptance.cs::a10_connect_refuses_off_grid_frame` (integration, same host, delta 1 captured 2 ms off its 120 fps grid slot): `timingBroken` 1, exit 1.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test tests/Doment.Client.Tests --filter "FullyQualifiedName~a10_connect"`
Expected: FAIL (exit 0, counters absent).

- [ ] **Step 3: Implement**

1. `ConnectCommand` and `TransportScenario` build `new VerifyingSink(SinkChecks.All)`; `MediaClient` calls `_sink.Start(granted.FramesPerSecond)` when it handles StreamAccept. `MediaClient` exits 1 on a refused frame as it does for `corrupt` today (its counters and output are Task 6's).
````
### New
````text
- `tests/Doment.Client.Tests/media-sources.acceptance.cs::a10_connect_refuses_out_of_order_frame` (integration, the client built with `ClientSession.ConnectSink()`, the sink `connect` uses, and a `SecureRawHost` that sends a valid key frame 0 then a delta 1 whose transport reference is 0, so the client's recovery tracker hands it to decode, and whose in-band header reference alone is 7: `FramePackets(1, reference: 0, headerReference: 7, captureNs: <its grid instant>)`): that sink counts `OrderBroken` 1 with `FirstRefusal` rule `delta-reference`, and the client exits 1; fails today because `ClientSession.ConnectSink` does not exist and `connect` builds `ReferenceSink`, which checks bytes only.
- `media-sources.acceptance.cs::a10_connect_refuses_off_grid_frame` (integration, the client built with `ClientSession.ConnectSink()`, same host, delta 1 captured 2 ms off its 120 fps grid slot, which the sink can only judge once `MediaClient` calls `Start`): `TimingBroken` 1, exit 1.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test tests/Doment.Client.Tests --filter "FullyQualifiedName~a10_connect"`
Expected: FAIL to build (`ClientSession.ConnectSink` missing).

- [ ] **Step 3: Implement**

1. `ClientSession` (`src/Doment.Client/ClientSession.cs`; public, unlike the internal `MediaClient`) gains `public static VerifyingSink ConnectSink() => new(SinkChecks.All);`. `ConnectCommand` passes `ClientSession.ConnectSink()` where it passes `new ReferenceSink()` today, and `TransportScenario` builds `new VerifyingSink(SinkChecks.All)`. `MediaClient` calls `_sink.Start(granted.FramesPerSecond)` when it handles StreamAccept. `MediaClient` exits 1 on a refused frame as it does for `corrupt` today (its counters and output are Task 6's).
````

## A4 — Task 6
Reason: the new summary, report and stage fields break four closed-epic tests that assert exact field sets; spec section 3 requires them to be listed.
Cost if wrong: two extra numeric fields (`minNs`, `maxNs`) in the `encodedToReceived` stage.
### Old
````text
- Test: `tests/Doment.Core.Tests/FrameTimelineTests.cs`, `tests/Doment.Client.Tests/media-sources.acceptance.cs`
````
### New
````text
- Test: `tests/Doment.Core.Tests/FrameTimelineTests.cs`, `tests/Doment.Client.Tests/media-sources.acceptance.cs`
- Modify (closed-epic field lists; identifiers kept, each statement named in the commit body; `encodedToReceived` carries the same five fields as every other stage, `count`, `p50Ns`, `p99Ns`, `minNs`, `maxNs`): `tests/Doment.Client.Tests/walking-skeleton.acceptance.cs` (A24's `Fields` gains `sink` and `firstRefusal`, its count 19 becomes 21), `tests/Doment.Client.Tests/measurement-harness.acceptance.cs` (A2's `TopFields` gains `sink` and `firstRefusal`, `StageNames` gains `encodedToReceived`), `tests/Doment.EndToEnd.Tests/measurement-harness.acceptance.cs` (A12's `SummaryFields` gains `sink` and `firstRefusal`), `tests/Doment.EndToEnd.Tests/ClientProcessTests.cs` (`ReportFile`'s count 19 becomes 21); Step 4 also runs `timeout 1800 bash build/check.sh test`
````

## A5 — Task 13
Reason: `Doment.Core` cannot use Simulation's SplitMix64 and `ReferenceFrames.Next` is private, so the model would add a fourth verbatim copy of the generator.
Cost if wrong: one small file, plus a three-line edit whose output Task 2's tests pin.
### Old
````text
- Create: `src/Doment.Core/TestStream/ContentModel.cs` (`ContentModelData`, `ContentState`, `ContentModel`), `src/Doment.Core/TestStream/ContentModels.cs`
````
### New
````text
- Create: `src/Doment.Core/TestStream/ContentModel.cs` (`ContentModelData`, `ContentState`, `ContentModel`), `src/Doment.Core/TestStream/ContentModels.cs`, `src/Doment.Core/TestStream/TestStreamRandom.cs` (`internal static class TestStreamRandom` with `ulong Next(ref ulong state)`, the SplitMix64 step `ReferenceFrames` uses today, and `double NextUnit(ref ulong state) => (Next(ref state) >> 11) * (1.0 / (1UL << 53))`; `ContentModel` draws from it)
- Modify: `src/Doment.Core/TestStream/ReferenceEncoder.cs` (`ReferenceFrames` calls `TestStreamRandom.Next` and deletes its private copy; its output is unchanged, which Task 2's tests check)
````

## A6 — Task 13
Reason: spec A16 names the desktop trace's replay at 5,400 frames and every `IFrameSizes` source; the plan measures only `Desktop` and a hand-built trace.
Cost if wrong: about 13,000 extra encoded frames in one unit test.
### Old
````text
- `ContentModelTests::allocates_nothing_per_frame` (unit, A16): `ReferenceEncoder` driven by `ContentModel(ContentModels.Desktop, 1)` over 5,400 frames allocates nothing after frame 120.
````
### New
````text
- `ContentModelTests::allocates_nothing_per_frame` (unit, A16, a theory over four sources): `ReferenceEncoder` driven by `ContentModel(ContentModels.Desktop, 1)` and by `TraceReplay` of the committed desktop trace, each over 5,400 frames, and by `ContentModel(ContentModels.Game, 1)` and `TraceReplay` of the committed game trace, each over 1,200 frames, allocates nothing after frame 120.
````

## A7 — Header
Reason: Tasks 9, 10 and 13, and spec section 5 (`ContentModelFitTests`), place statement tests in named test classes.
Cost if wrong: none; it only loosens where a test may live.
### Old
````text
- Acceptance statement tests live in `<project>/media-sources.acceptance.cs` with methods named `a<n>_<what>` as the earlier epics' acceptance files do.
````
### New
````text
- Acceptance statement tests are methods named `a<n>_<what>` as the earlier epics' acceptance files do; they live in `<project>/media-sources.acceptance.cs` unless the task names another test class for them (Tasks 9, 10 and 13; spec section 5 puts the fitter, and so A6, in `ContentModelFitTests`).
````

## A8 — Task 6
Reason: Integrity-mode fixtures write capture instant 0 with real Timing instants, so an unconditional comparison makes closed-epic `ScriptedPair` tests exit 1.
Cost if wrong: an Integrity-sink client never reports `captureMismatch`; no shipped path builds one.
### Old
````text
1. `FrameTimeline` records each frame's verdict and in-band capture instant (`Verified(uint frame, long captureNs)`, `Refused(uint frame, FrameVerdict verdict)`) and counts `verified`, `corrupt`, `orderBroken` and `timingBroken` from those calls; `encodedToReceived` covers verified frames with a Timing, shown or replaced; `captureMismatch` is computed at summary time. `MediaPath.Decode` makes the calls: on `Ok` it reads the capture instant with `ReferenceFrames.TryReadHeader` and calls `Verified` before decoding; on any other verdict it calls `Refused` (which counts `decodeFailed` as `DecodeFailed` does today) in place of `DecodeFailed` and returns `FrameOutcome.Refused`.
````
### New
````text
1. `FrameTimeline` records each frame's verdict and in-band capture instant (`Verified(uint frame, long? captureNs)`, `Refused(uint frame, FrameVerdict verdict)`) and counts `verified`, `corrupt`, `orderBroken` and `timingBroken` from those calls; `encodedToReceived` covers verified frames with a Timing, shown or replaced; `captureMismatch` is computed at summary time over frames whose capture instant is not null. `MediaPath.Decode` makes the calls: on `Ok` it calls `Verified` before decoding, passing the capture instant read with `ReferenceFrames.TryReadHeader` only when the sink is `VerifyingSink { Checks: SinkChecks.All }` and the header reads, and `null` otherwise (`src/Doment.Core/TestStream/VerifyingSink.cs` gains `public SinkChecks Checks => checks;`); `Integrity` fixtures write capture instant 0 by design, so they never count `captureMismatch` and the closed-epic `ClientSessionTests` stay unchanged; on any other verdict it calls `Refused` (which counts `decodeFailed` as `DecodeFailed` does today) in place of `DecodeFailed` and returns `FrameOutcome.Refused`. `a11` and `a17` build the client with `ClientSession.ConnectSink()`.
````

## A9 — Header
Reason: the clamp to `destination.Length` breaks `VideoEncoderContract` and closed statement A7. The spec bounds sizes by the ring slot, and 4 × the current budget stays within it.
Cost if wrong: a source burst above 4 × the current budget is cut while the target is below the granted maximum. No shipped source produces one.
### Old
````text
**Sizes** (`Doment.Core.TestStream`): `interface IFrameSizes { int Next(FrameKind kind, int budgetBytes); }`; `ConstantSizes` (delta and recovery = budget, key = 4 × budget). `ReferenceEncoder(IMonotonicClock clock, TimeSpan processing, IFrameSizes sizes)`; the two-argument constructor stays and uses `ConstantSizes`. The encoder clamps every size to `[ReferenceFrames.HeaderBytes, destination.Length]`: the host leases a ring slot sized for a key frame at the granted maximum (`src/Doment.Host/HostSession.cs:139`, media transport section 4), so the destination is the spec's ring-slot bound and no new property is needed; today's `destination.Length < bytes → Unsupported` becomes the clamp.
````
### New
````text
**Sizes** (`Doment.Core.TestStream`): `interface IFrameSizes { int Next(FrameKind kind, int budgetBytes); }`; `ConstantSizes` (delta and recovery = budget, key = 4 × max(`ReferenceFrames.HeaderBytes`, budget), today's sizes). `ReferenceEncoder(IMonotonicClock clock, TimeSpan processing, IFrameSizes sizes)`; the two-argument constructor stays and uses `ConstantSizes`. The encoder passes `budget = target kbps × 125 / fps` to `Next` and clamps every size to `[ReferenceFrames.HeaderBytes, 4 × max(ReferenceFrames.HeaderBytes, budget)]`. The upper bound is today's key-frame size at the current target. Because the target never exceeds the granted maximum, the bound is never above the host's ring slot (`src/Doment.Host/HostSession.cs:139`, media transport section 4). Spec A3 bounds every trace frame at 4 × its budget, so for every shipped source this clamp gives the same sizes as the spec's ring-slot clamp, and no new property is needed. Today's `destination.Length < size → Unsupported` check stays as it is (nothing written, the frame not a reference afterwards), so `VideoEncoderContract` and closed statement A7 are unchanged.
````

## A10 — Task 8
Reason: Step 1's test expects the clamp to `destination.Length`. Under A1 it has to pin the `Unsupported` check that stays.
Cost if wrong: one extra assertion in a unit test.
### Old
````text
- `ReferenceEncoderTests::sizes_come_from_frame_sizes_and_are_clamped` (unit): with an `IFrameSizes` stub returning 10, then 10,000,000, at 20,000 kbit/s and 120 fps into a 83,332-byte destination, the frames are 24 bytes and 83,332 bytes, both `CodecStatus.Ok`; the stub saw `(Key, 20833)` first and `(Delta, 20833)` next. Fails today because the encoder computes sizes itself and returns `Unsupported` when the destination is short.
````
### New
````text
- `ReferenceEncoderTests::sizes_come_from_frame_sizes_and_are_clamped` (unit): with an `IFrameSizes` stub returning 10, then 10,000,000, at 20,000 kbit/s and 120 fps into a 83,332-byte destination, the frames are 24 bytes and 83,332 bytes (4 × the 20,833-byte budget), both `CodecStatus.Ok`; the stub saw `(Key, 20833)` first and `(Delta, 20833)` next; a third frame with the stub returning 10,000,000 into an 83,331-byte destination is `CodecStatus.Unsupported` with `default` `EncodedFrame`, and the next frame into the 83,332-byte destination still references frame 1. Fails today because the encoder has no `IFrameSizes` constructor. `VideoEncoderContract`, `SimulatedEncoderTests` and `ReferenceEncoderTests.SizesAndKinds` stay unchanged and must still pass.
````

## A11 — Task 8
Reason: Step 3 repeats the header's clamp to `destination.Length`, so it has to follow A1.
Cost if wrong: none beyond A1's.
### Old
````text
1. `IFrameSizes`, `ConstantSizes` as Contracts. `ReferenceEncoder` takes `IFrameSizes` (two-argument constructor uses `ConstantSizes`), computes the budget `target kbps × 125 / fps`, asks `Next(kind, budget)` once per encoded frame, and clamps to `[24, destination.Length]` (Contracts), so the production path clamps to the ring slot the host sized from the grant.
````
### New
````text
1. `IFrameSizes`, `ConstantSizes` as Contracts. `ReferenceEncoder` takes `IFrameSizes` (two-argument constructor uses `ConstantSizes`), computes the budget `target kbps × 125 / fps`, asks `Next(kind, budget)` once per started `Encode` call, and clamps to `[24, 4 × max(24, budget)]` (Contracts). It keeps `destination.Length < size → Unsupported` exactly as today. Because the target never exceeds the granted maximum, the production path never exceeds the ring slot the host sized from the grant and never sees `Unsupported`.
````

## A12 — Task 13
Reason: Step 3 repeats the miscount and does not define the fitter's quantile, which A6's exact match and A7's comparison both depend on.
Cost if wrong: one constant array and one quantile helper in the test code.
### Old
````text
1. `ContentModel` per spec section 5 and Contracts: one SplitMix64 stream from the seed; inverse-transform sampling over the 11 quantiles with linear interpolation; dwell uniform in [0.5, 1.5) × mean, rounded half up, at least 1.
````
### New
````text
1. `ContentModel` per spec section 5 and Contracts: one SplitMix64 stream from the seed; inverse-transform sampling over the 12 quantiles with linear interpolation (u = `TestStreamRandom.NextUnit`, find i with P[i] ≤ u < P[i + 1] over the Contracts probabilities, size ÷ budget = Q[i] + (u − P[i]) ÷ (P[i + 1] − P[i]) × (Q[i + 1] − Q[i])); dwell uniform in [0.5, 1.5) × mean, rounded half up, at least 1. The fitter and A7's trace-side percentiles compute a quantile of n sorted values x[0..n−1] as linear interpolation between order statistics: h = (n − 1) p, x[floor h] + (h − floor h) × (x[floor h + 1] − x[floor h]), with x[n − 1] at p = 1; n = 1 gives that value for every p.
````

## A13 — Header
Reason: The spec's list names twelve quantiles (p0, p10 … p90, p99, p100) and its count says eleven. The list wins because A7 tests p99.
Cost if wrong: one constant array and a refit of `ContentModels`.
### Old
````text
**Synthetic:** `ContentModelData(string Name, ContentState[] States, double KeyRelative)`; `ContentState(string Label, double[] Quantiles /* 11: p0, p10..p90, p99, p100 of size ÷ budget */, double MeanDwell, double[] Transitions /* to each state, by index */)`. `ContentModel(ContentModelData data, ulong seed) : IFrameSizes` with `string CurrentState`; it starts in `States[0]`, which the fitter makes the state of the trace's first frame. `ContentModels.Desktop`, `ContentModels.Game` (`ContentModelData`). States: desktop `still`, `typing`, `scroll`, `drag`, `video`; game `motion`, `cut`.
````
### New
````text
**Synthetic:** `ContentModelData(string Name, ContentState[] States, double KeyRelative)`; `ContentState(string Label, double[] Quantiles /* 12: p0, p10..p90, p99, p100 of size ÷ budget */, double MeanDwell, double[] Transitions /* to each state, by index */)`. The quantile probabilities are one constant array `{ 0, 0.1, 0.2, 0.3, 0.4, 0.5, 0.6, 0.7, 0.8, 0.9, 0.99, 1 }`; spec section 5's list names these twelve values and its count "eleven" is a miscount. `ContentModel(ContentModelData data, ulong seed) : IFrameSizes` with `string CurrentState`; it starts in `States[0]`, which the fitter makes the state of the trace's first frame. `ContentModels.Desktop`, `ContentModels.Game` (`ContentModelData`). States: desktop `still`, `typing`, `scroll`, `drag`, `video`; game `motion`, `cut`.
````

## A14 — Task 13
Reason: Fable ruling t13-a7 sets fourteen quantile levels, updating A12's "12 quantiles".
Cost if wrong: drop 0.995 and 0.999 from one constant array and refit ContentModels.
### Old
````text
1. `ContentModel` per spec section 5 and Contracts: one SplitMix64 stream from the seed; inverse-transform sampling over the 12 quantiles with linear interpolation (u = `TestStreamRandom.NextUnit`, find i with P[i] ≤ u < P[i + 1] over the Contracts probabilities, size ÷ budget = Q[i] + (u − P[i]) ÷ (P[i + 1] − P[i]) × (Q[i + 1] − Q[i])); dwell uniform in [0.5, 1.5) × mean, rounded half up, at least 1. The fitter and A7's trace-side percentiles compute a quantile of n sorted values x[0..n−1] as linear interpolation between order statistics: h = (n − 1) p, x[floor h] + (h − floor h) × (x[floor h + 1] − x[floor h]), with x[n − 1] at p = 1; n = 1 gives that value for every p.
````
### New
````text
1. `ContentModel` per spec section 5 and Contracts: one SplitMix64 stream from the seed; inverse-transform sampling over the 14 quantiles with linear interpolation (u = `TestStreamRandom.NextUnit`, find i with P[i] ≤ u < P[i + 1] over the Contracts probabilities, size ÷ budget = Q[i] + (u − P[i]) ÷ (P[i + 1] − P[i]) × (Q[i + 1] − Q[i])); dwell uniform in [0.5, 1.5) × mean, rounded half up, at least 1. The fitter and A7's trace-side percentiles compute a quantile of n sorted values x[0..n−1] as linear interpolation between order statistics: h = (n − 1) p, x[floor h] + (h − floor h) × (x[floor h + 1] − x[floor h]), with x[n − 1] at p = 1; n = 1 gives that value for every p.
````

## A15 — Header
Reason: Records Fable ruling t13-a7 (fourteen levels, superseding A13). Task 13 must correct spec section 5, which the ruling requires and which has not been done.
Cost if wrong: one redundant spec-sentence check, or drop 0.995 and 0.999 from one constant array and refit ContentModels.
### Old
````text
**Synthetic:** `ContentModelData(string Name, ContentState[] States, double KeyRelative)`; `ContentState(string Label, double[] Quantiles /* 12: p0, p10..p90, p99, p100 of size ÷ budget */, double MeanDwell, double[] Transitions /* to each state, by index */)`. The quantile probabilities are one constant array `{ 0, 0.1, 0.2, 0.3, 0.4, 0.5, 0.6, 0.7, 0.8, 0.9, 0.99, 1 }`; spec section 5's list names these twelve values and its count "eleven" is a miscount. `ContentModel(ContentModelData data, ulong seed) : IFrameSizes` with `string CurrentState`; it starts in `States[0]`, which the fitter makes the state of the trace's first frame. `ContentModels.Desktop`, `ContentModels.Game` (`ContentModelData`). States: desktop `still`, `typing`, `scroll`, `drag`, `video`; game `motion`, `cut`.
````
### New
````text
**Synthetic:** `ContentModelData(string Name, ContentState[] States, double KeyRelative)`; `ContentState(string Label, double[] Quantiles /* 14: p0, p10..p90, p99, p99.5, p99.9, p100 of size ÷ budget */, double MeanDwell, double[] Transitions /* to each state, by index */)`. The quantile probabilities are one constant array `{ 0, 0.1, 0.2, 0.3, 0.4, 0.5, 0.6, 0.7, 0.8, 0.9, 0.99, 0.995, 0.999, 1 }`, shared by `ContentModel` and the fitter. Fable ruling t13-a7, made at owner level, sets these fourteen levels and supersedes A13's twelve: with twelve levels, a state whose top 1% holds one outlier frame (such as drag) has its sampled p99 pass or fail A7 depending on the seed. Spec section 5 still reads "eleven quantiles ... eleven values"; Task 13 corrects that sentence to "fourteen quantiles of size ÷ budget (p0, p10, …, p90, p99, p99.5, p99.9, p100 — fourteen values, ...)" and adds a media-sources register note recording the change, and until then this line, not spec section 5's list, is binding. The ruling allows no further change to the levels: a later miss of A7, A12 or A13 stops for the owner. `ContentModel(ContentModelData data, ulong seed) : IFrameSizes` with `string CurrentState`; it starts in `States[0]`, which the fitter makes the state of the trace's first frame. `ContentModels.Desktop`, `ContentModels.Game` (`ContentModelData`). States: desktop `still`, `typing`, `scroll`, `drag`, `video`; game `motion`, `cut`.
````
