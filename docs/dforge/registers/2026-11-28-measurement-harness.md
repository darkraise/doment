# Measurement harness — requirements

**Source:** docs/dforge/specs/2026-11-24-doment-design.md, section 6, epic "Measurement harness"; docs/architecture.md, "Platform seams and build order", "Rules handed to later epics"
**Covers:** docs/dforge/specs/2026-11-28-measurement-harness-design.md

| # | Item | Assigned | Acceptance | State | Note |
|---|---|---|---|---|---|
| 1 | R12 Every frame carries timestamps for each stage it passes (capture, encode, send, receive, decode, present); the harness reports p50 and p99 per stage and end to end without a camera, and writes a machine-readable report. | docs/dforge/plans/2026-11-28-measurement-harness.md | A1-A4, A6, A9-A17, A19-A22, A24 | verify | owed by the owner: A20 test time unmet (561 s / 144 s against 420 s / 120 s, amendment A11, row 4); A21 CI on both doment-linux machines after the push |
| 2 | R13 The harness measures frame delivery (late, dropped and duplicated frames) over a timed run. | docs/dforge/plans/2026-11-28-measurement-harness.md | A5, A18, A23 | done | - |
| 3 | The video encode, video decode and presentation seams (IVideoEncoder, IVideoDecoder, IFramePresenter) have their signatures declared by the Measurement harness, each with a simulated implementation in Doment.Simulation and one contract suite (docs/architecture.md, Platform seams). | docs/dforge/plans/2026-11-28-measurement-harness.md | A7, A8 | done | - |
| 4 | A20 follow-up: bring build/check.sh test and the EndToEnd suite within 420 s / 120 s (measured 561 s / 144 s at 3f79250) | - | - | planned | ruling 2026-11-29 (owner): recover the time with dforge:test-simplifier before M1 closes |
| 5 | Nested check.sh runs inside the build acceptance suites (repository-build A17/A18/A19, nativeaot A17) flake timing-bound bench and EndToEnd tests under host load (seen: bench a3, a28, a9, a2, EndToEnd a3, Client MeasurementHarnessAcceptance a8, HarnessScenarioTests.Offset); each passes alone | - | - | open | ruling 2026-11-29: keep; absorbs walking-skeleton 14/15 and bench 29; debug after bench row 20 shows the counters cause |
| 6 | CI check job's 30-minute limit (.github/workflows/ci.yml) may not cover build/check.sh now that its test step allows 1200 s; confirm on the owner's A21 run | - | - | open | ruling 2026-11-29: owed by the owner's A21 push; estimate about 17 min (inference) |
| 7 | SessionPairTests FailureOutcomes PresenterLostOnceAt20 never asserts the lost presenter's held frames land in replaced | - | - | deferred | final review residual R4: the obvious assertion is timing-dependent; AssertAccounted checks the drop classes sum |
| 8 | SessionPairTests FailureOutcomes DecoderInvalidAt7 and DecoderLostOnceAt10 assume frames 7 and 10 are captured and delivered | - | - | deferred | final review residual R5: latent, never observed; a fix needs a fault redesign |
| 9 | ClientProcessTests test no connect option at its upper bound (--duration 3600, --refresh 360, --deadline-ms 1000, --decode-ms 8) | - | - | deferred | final review residual R7: code accepts the bounds inclusively; coverage gap only |
| 10 | SessionPairTests RunPair leaves the host thread running when a run fails before stop.Cancel() | - | - | deferred | final review residual R8: only after a prior failure; in-memory network, no port held |
| 11 | connect leaves <path>.tmp when Connect throws an unhandled exception | - | - | deferred | final review residual R9: <path> stays absent or complete as the spec requires; the next run overwrites the .tmp |
| 12 | ClientSession.Run sends the first Hello and starts presenting outside its try, so a throw there leaks the decoder, presenter and receive thread | - | - | deferred | final review residual R11: needs restructuring (finally joins an unstarted thread); the only production caller exits the process |
| 13 | SimulatedPresenter drops a frame that would have been shown when its 512-entry ring overflows, without counting it | - | - | deferred | Task 4 deferred minor |
| 14 | SimulatedPresenterTests: test names differ from the brief's, and the anchor-equivalence case ignores the status values | - | - | deferred | Task 4 deferred minors |
| 15 | ClientSessionTests: no test covers probes stopping after the End; the Task 14 red evidence was a compile failure | - | - | deferred | Task 14 deferred minors |
| 16 | ClockOffsetEstimator.TryEstimate is undefined when samples exist only outside the window and no estimate was returned yet | - | - | deferred | preflight-26 ruling: nothing downstream reaches it; worst case a few frames untimed after a stall over 2 s |
| 17 | ParserTests.RandomBytesNeverThrow still steers message types 1-7, not the ten types | - | - | deferred | Task discovered note: outside the A12 adaptation list, left as is |
| 18 | The first packet of each bench flow takes 13-16 ms (first five probes' half round trip 8.1 ms, above A3's 2 ms) | - | - | deferred | amendment A10: the harness probes on a warm flow, so A3 holds; recorded in the plan's Measurements |
| 19 | Task 15 mechanical check flagged MainSteadyAllocatedBytes as present at head | - | - | deferred | parked as a false positive of the check (it searched the plan file); no code change |
