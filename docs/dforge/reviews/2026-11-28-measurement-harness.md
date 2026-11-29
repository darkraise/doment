# Review record: 2026-11-28-measurement-harness

Plan: docs/dforge/plans/2026-11-28-measurement-harness.md
Retained: 2026-11-29

Review depth: full (spec,task-risk:4)
Acceptance QA: complete — 20 pass, 1 fail, 0 flaky, 0 cannot-test, 3 demo
Final review: parked — R2 — Ruling: tests/build/repository-build.acceptance.sh (nested check.sh runs flake under load). The finding is real, and the fixer's "pre-existing on master" ground is not supported: progress.md lines 51-53 and 77 record the flakes on this branch. But no small change fixes it. The nested check.sh runs are pinned acceptance cases (repository-build A17 and A18, and nativeaot A17), and making the network-bench tests stable under host load is a design question. Every recorded failure passed 3 of 3 when run alone. List it to the owner at finishing as a follow-up: nested check.sh runs flake the timing-bound bench and EndToEnd tests on a loaded host. — Why: it is real, but no downstream task builds on it, and any fix changes pinned acceptance structure. — Cost if wrong: gate 5 and the owner's A21 CI acceptance job may be red at times, needing a rerun.
Final review: parked — R4 — Ruling: tests/Doment.Client.Tests/SessionPairTests.cs FailureOutcomes PresenterLostOnceAt20 (no `replaced` assertion). The re-review's ground is wrong: progress.md line 66 records this as a Task 15 deferred minor. Also, CodecFaults.LoseDeviceOnceAt is a refresh index for the presenter (CodecFaults.cs lines 7 and 29-36, SimulatedPresenter.cs line 145). Whether any decoded frame is still waiting at refresh 20 depends on timing, so `Replaced >= 1` could itself flake. AssertAccounted already checks that the drop classes add up. — Why: this is a deferred test gap with no product defect, and the obvious assertion is not deterministic. — Cost if wrong: a regression that sends a lost presenter's held frames to the wrong drop class goes unnoticed in this one row.
Final review: parked — R5 — Ruling: SessionPairTests.cs FailureOutcomes DecoderInvalidAt7 and DecoderLostOnceAt10 (Assert.Single on frames 7 and 10). The re-review's ground is wrong here too: progress.md line 68 records this as a Task 15 deferred minor. The risk is real only when capture or the ring skips frame 7 or 10 in a 120-frame, 64x64 run over the lossless simulated network. None of the recorded gate-2 reds involved these rows: the reds at 3f79250 were five bench tests. Fixing the frame-7 row without weakening it needs a redesign of the fault rather than a value change. List it to the owner with R2. — Why: latent, never observed, and deferred. — Cost if wrong: an intermittent gate-2 red that names these rows. It is easy to diagnose and would cost one rerun.
Final review: parked — R7 — Ruling: tests/Doment.EndToEnd.Tests/ClientProcessTests.cs (no option tested at its upper bound). The code is correct: ConnectCommand.cs lines 175, 195, 199, 203 and 250-251 accept 3600, 360, 1000 and 8 inclusively, as spec lines 437-440 require. This is a mutation-coverage gap with no defect, and a `--duration 3600` acceptance run is not cheap to add. — Why: the code stands, and nothing downstream builds on the test. — Cost if wrong: a future off-by-one at an upper bound would go unnoticed until someone uses that bound.
Final review: parked — R8 — Ruling: SessionPairTests.cs RunPair (the host thread outlives a failing run). This happens only after a test has already failed (an assertion or exception inside RunPair before `stop.Cancel()` at line 440). The leftover thread is a background thread on an in-memory SimulatedDatagramNetwork, so it holds no port. The first failure is still reported in its own test. The disputed cascade is possible but needs a prior red. — Why: test hygiene on a path that is already failing, with no product defect. — Cost if wrong: after a real failure, later timing tests in the same project may fail as well, which adds noise to triage.
Final review: parked — R9 — Ruling: src/Doment.Cli/ConnectCommand.cs line 47 (`<path>.tmp` left when Connect throws). A throw out of Connect is an unhandled exception that ends the process, outside every exit code spec line 442 lists. `<path>` itself stays absent, so the spec's guarantee that `<path>` is "absent or complete" holds. The next run's FileMode.Create at line 35 overwrites the leftover. — Why: the code meets the spec, and the leftover is harmless. — Cost if wrong: after a crash, a stray `.tmp` sits beside the report path until the next run.
Final review: parked — R11 — Ruling: src/Doment.Client/ClientSession.cs lines 88 and 96 (the first Hello Send and StartPresenting run outside the try at line 99). The finding is real but does not reduce to "start the try at line 88". The finally calls `receiver.Join()` (line 188) on a thread that would not be started yet, which throws ThreadStateException. So the fix needs restructuring, not a one-line move. The only production caller is ConnectCommand, where such a throw ends the process and the OS releases everything. — Why: the leak lasts only until the process exits, and in tests the run has already failed. — Cost if wrong: an in-process caller that catches a throw from Run leaks a started decoder and presenter, and on line 96 a running receive thread.
final review lens security — 0 Critical, 0 Important, 1 Minor; fixed 0, rejected 1
final review lens silent-failures — 0 Critical, 0 Important, 0 Minor; fixed 0, rejected 0
final review lens test-quality — 0 Critical, 5 Important, 5 Minor; fixed 5, rejected 5
final review lens code-quality — 0 Critical, 0 Important, 10 Minor; fixed 4, rejected 6; parts lang-bash=0,lang-csharp=4,type-design=4,docs-comments=2
Test ratio: 7478 test / 2440 code lines (041ec34..be85251)
Final review: clean (commits 041ec34..be85251, 7 parked)

## Amendments

## A1 — Task 6
Reason: The link cannot read a worker count that only exists from Task 9; the interim constant must be stated.
Cost if wrong: One interim line that Task 9 replaces.
### Old
````text
- Modify: `src/Doment.Worker/IMediaLink.cs`, `src/Doment.Worker/InProcessWorkerLink.cs` (maps the capture's start status; `EncodeFailures` reads the worker's, 0 today), `src/Doment.Host/HostEndpoint.cs` (the Busy mapping in the Hello handler)
````
### New
````text
- Modify: `src/Doment.Worker/IMediaLink.cs`, `src/Doment.Worker/InProcessWorkerLink.cs` (maps the capture's start status; `EncodeFailures` returns 0, because `MediaWorker` counts encode failures only from Task 9, which makes it return the worker's count), `src/Doment.Host/HostEndpoint.cs` (the Busy mapping in the Hello handler)
````

## A2 — Task 9
Reason: `EncoderFaultsReachClient` consumes Task 7's End field and close line.
Cost if wrong: None; sequential order is unchanged.
### Old
````text
**Depends on:** Task 3, Task 6, Task 8
````
### New
````text
**Depends on:** Task 3, Task 6, Task 7, Task 8
````

## A3 — Task 1
Reason: A15's "one without does not" and "before any node starts" are untested at the bench level.
Cost if wrong: One extra short bench run.
### Old
````text
- `tests/Doment.Bench.Tests/LaunchTests.cs::TimeNamespacePrerequisite` (integration): `Prerequisites.Check(timeNamespaces: true)` returns null on this host; with `PATH` led by a stub `unshare` that exits 1 when one of its arguments is exactly `--time` and otherwise `exec`s the real one, `Check(true)` returns a message containing `time namespaces (unshare --time --monotonic)` and `Check(false)` returns null; a bench run of a scenario with an offset node under that stub exits 4 naming it on standard error; fails today because `Check` takes no argument.
````
### New
````text
- `tests/Doment.Bench.Tests/LaunchTests.cs::TimeNamespacePrerequisite` (integration): `Prerequisites.Check(timeNamespaces: true)` returns null on this host; with `PATH` led by a stub `unshare` that exits 1 when one of its arguments is exactly `--time` and otherwise `exec`s the real one, `Check(true)` returns a message containing `time namespaces (unshare --time --monotonic)` and `Check(false)` returns null; a bench run of a scenario with an offset node under that stub exits 4 naming it on standard error, and the node's command, which creates a marker file in the test's temporary directory, never ran (no marker exists); the same scenario with `clockOffsetSeconds` removed, under the same stub, exits 0 and its marker exists (A15: a scenario without an offset does not run the prerequisite); fails today because `Check` takes no argument.
````

## A4 — Task 4
Reason: Spec section 4's contract cases and A7's allocation window are missing from the presenter contract.
Cost if wrong: Three small test methods.
### Old
````text
- `tests/Doment.Core.Tests/FramePresenterContract.cs` (abstract, family factory returning a decoder, a presenter and a released-count reader): `Start` with a refresh rate outside `Capabilities` returns `Unsupported`; one event per refresh in index order; the newest submitted frame is shown; a refresh with no new frame has `IsNew` false; a frame submitted at or below the shown one is not shown and is released; `Submit` on one thread and `WaitRefresh` on another for 1,000 refreshes (refresh 360, `SystemClock`) keep events in order and the released count equals the submitted count after `Dispose`; `Submit` and `WaitRefresh` allocate 0 bytes after warm-up.
````
### New
````text
- `tests/Doment.Core.Tests/FramePresenterContract.cs` (abstract, family factory returning a decoder, a presenter and a released-count reader): `Start` with a refresh rate outside `Capabilities` returns `Unsupported`; no call throws for any status the class can reach (`Unsupported` from `Start`, `Timeout` from `WaitRefresh` before the first `Submit`, `Stopped` from `WaitRefresh` with a cancelled `stop` token), and `Dispose` works after each of them; one event per refresh in index order; the newest submitted frame is shown; a refresh with no new frame has `IsNew` false; a frame submitted at or below the shown one is not shown and is released; `Submit` on one thread and `WaitRefresh` on another for 1,000 refreshes (refresh 360, `SystemClock`) keep events in order and the released count equals the submitted count after `Dispose`; `Submit` and `WaitRefresh` allocate 0 bytes over 1,000 calls after 100 warm-up calls, read on the test thread (A7).
````

## A5 — Task 9
Reason: The spec's `InvalidData` start mapping to Busy 2 has no test.
Cost if wrong: One theory row.
### Old
````text
- `tests/Doment.Worker.Tests/MediaWorkerTests.cs::EncoderFailureOutcomes` (unit, theory, A8): `StartStatus` `Unsupported` makes `InProcessWorkerLink.Start` return `Unsupported`, `Unavailable` and `DeviceLost` return `Unavailable`; `LoseDeviceOnceAt` 10 recreates the encoder, `Recreations` is 1 and the stream ends `Done`; `LoseDeviceAlways` ends `DeviceLost` after three encodes; `RestartStatus` `Unavailable` after a loss ends `DeviceLost`; `InvalidDataFrom` 0 `InvalidDataTo` 99 on a 200-frame stream gives `EncodeFailures` 100 and leaves all 8 slots acquirable after the stream; fails today for the same reason.
````
### New
````text
- `tests/Doment.Worker.Tests/MediaWorkerTests.cs::EncoderFailureOutcomes` (unit, theory, A8): `StartStatus` `Unsupported` and `InvalidData` make `InProcessWorkerLink.Start` return `Unsupported`, `Unavailable` and `DeviceLost` return `Unavailable`; `LoseDeviceOnceAt` 10 recreates the encoder, `Recreations` is 1 and the stream ends `Done`; `LoseDeviceAlways` ends `DeviceLost` after three encodes; `RestartStatus` `Unavailable` after a loss ends `DeviceLost`; `InvalidDataFrom` 0 `InvalidDataTo` 99 on a 200-frame stream gives `EncodeFailures` 100 and leaves all 8 slots acquirable after the stream; fails today for the same reason.
````

## A6 — Task 15
Reason: The task is too large for one unit; it splits along the recreation logic, and Part A picks up A2's untested clauses.
Cost if wrong: One extra commit and test run.
### Old
````text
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
````
### New
````text
**Items:** 1, 2

**Depends on:** Task 4, Task 13, Task 14

#### Part A: Decode, present and the report model

**Files:**
- Modify: `src/Doment.Client/ClientSession.cs` (constructor, decoder and presenter start before the first Hello, decode and submit on the receive thread, the present thread, the report model), `src/Doment.Client/ClientResult.cs` (`Report`, `Failure`, exit order)
- Create: `src/Doment.Client/PresentOptions.cs`
- Modify (construction sites): `src/Doment.Cli/ConnectCommand.cs` (simulated decoder and presenter, refresh = fps, deadline 33, anchor `fps / 2`, until Task 16 adds options), every `ClientSession` construction in `tests/Doment.Client.Tests`
- Test: `tests/Doment.Client.Tests/ClientSessionTests.cs`, `tests/Doment.Client.Tests/SessionPairTests.cs`

**Interfaces:**
- Consumes: Contracts "Seams"; "`Doment.Simulation`" — `SimulatedDecoder`, `SimulatedPresenter`, `SimulatedVideoFamily`, `CodecFaults`; "`Doment.Core.Timing`" — `FrameTimeline`, `HarnessReportModel`
- Produces: Contracts "`Doment.Client`" — the constructor, `PresentOptions`, `ClientResult.Report`, `ClientResult.Failure` for a failed start, exit 6 at start; the present lock and the decoder and presenter factories Part B consumes

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 3 = 8
**Lenses:** lang-csharp, silent-failures

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Client.Tests/SessionPairTests.cs::DeliveryAccounted` (integration, host and client over `SimulatedDatagramNetwork`, `SystemClock`, 120 frames at 60 fps): the client exits 0; its report's `shown + dropped` equals `captured`, the five drop classes sum to `dropped`, `refreshes` is at least `shown`, every stage's count equals `onTime + late`, and every stage with `count` above 0 has `minNs <= p50Ns <= p99Ns <= maxNs` (A2); fails today because the client has no decode or present path.
- `tests/Doment.Client.Tests/SessionPairTests.cs::FailureOutcomes` (integration, theory, A23), its first case: decoder `InvalidDataFrom` 7 `InvalidDataTo` 7 leaves frame 7 in `decodeFailed`, exit 0; fails today for the same reason.
- `tests/Doment.Client.Tests/ClientSessionTests.cs::StartFailureExits6` (unit, A23, A2): a decoder or presenter whose `Start` returns `Unavailable` makes `Run` return exit 6 with `Failure` naming it, no datagram sent (counted on the scripted host's socket), and a `Report` with `exitCode` 6 and `accepted` false; fails today because the client starts no decoder.
- `tests/Doment.Client.Tests/ClientSessionTests.cs::ReportOnEveryExit` (unit, theory, A2): scripted sessions ending with exits 0, 1, 3, 4 and 5 each return a `Report` with `exitCode` equal to the exit; on exit 3 without End every End-derived count and `workerEnd` are null; on exits 4 and 5, where no frame was timed, every stage has `count` 0 and null `p50Ns`, `p99Ns`, `minNs` and `maxNs`; fails today because `ClientResult` has no report.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. Constructor and `PresentOptions` per Contracts; the session's `FrameTimeline` is built with `present.DeadlineMs` (Task 14 built it with 33). The client draws its id, then starts its decoder and presenter at the requested format before the first Hello; a non-`Ok` start returns exit 6 at once (spec section 4).
2. The receive thread: a frame the sink accepts is decoded; `Ok` calls `Decoded` and `Submit` (under the present lock, one `System.Threading.Lock`); any non-`Ok` status, `DeviceLost` included, calls `DecodeFailed`, and the sink's corrupt frames call `DecodeFailed` too. Recreation is Part B's.
3. One dedicated present thread loops on `WaitRefresh`, calling `Refreshed` with the event's ticks in nanoseconds; a `DeviceLost` ends presentation as spec section 4 describes after the limit (later decoded frames are released unsubmitted and count in `replaced`), until Part B adds recreation; it ends as spec section 8 "The end of presentation" says.
4. `ClientResult` gains `Report` (built from the session fields and `FrameTimeline.Summarize`) and `Failure`; the exit order per Contracts.
5. `ConnectCommand` builds the simulated decoder and presenter per Files.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release`
Expected: PASS, three runs in a row.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Client src/Doment.Cli tests/Doment.Client.Tests
git commit -m "feat(client): decode and present frames on a refresh grid"
```

#### Part B: Decoder and presenter recreation

**Files:**
- Modify: `src/Doment.Client/ClientSession.cs` (decoder and presenter recreation, the three-in-a-row limits, exit 6 after End)
- Test: `tests/Doment.Client.Tests/SessionPairTests.cs`

**Interfaces:**
- Consumes: Part A's constructor, decoder and presenter factories and present lock; Contracts "`Doment.Simulation`" — `CodecFaults`
- Produces: Contracts "`Doment.Client`" — exit 6 after End, `ClientResult.Failure` `decoder <status>` or `presenter <status>` for a seam lost for good

**Evaluation:** files 1 - spec 2 - coupling 1 - risk 3 = 7
**Lenses:** lang-csharp, silent-failures

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Client.Tests/SessionPairTests.cs::FailureOutcomes` (integration, theory, A23) gains the remaining cases: decoder `LoseDeviceOnceAt` 10: recreated, frame 10 in `decodeFailed`, exit 0; decoder `LoseDeviceAlways`: decoding stops after three, End still arrives, sums hold, exit 6 with `Failure` `decoder DeviceLost`; decoder `RestartStatus` `Unavailable` after a loss: exit 6; presenter `LoseDeviceOnceAt` 20: recreated, its held frames in `replaced`, exit 0; presenter `LoseDeviceAlways`: presenting stops after three, sums hold, exit 6; presenter `RestartStatus` `Unavailable` after a loss: exit 6; fails today because the client recreates neither seam.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release -- --filter-method "*FailureOutcomes*"`
Expected: FAIL.

- [ ] **Step 3: Implement**

1. The receive thread: `DeviceLost` from `Decode` recreates the decoder from its factory, with the three-in-a-row limit reset by an `Ok` decode; after the limit, or when a recreated decoder's `Start` is not `Ok`, it decodes no more and each later complete frame counts as `DecodeFailed` (spec section 4).
2. The present thread: on `DeviceLost` it recreates the presenter under the lock `Submit` takes, with the same anchor; an `Ok` refresh resets the count; after three in a row or a failed restart it stops presenting as Part A does.
3. Exit 6 after End when a seam was lost for good, with `Failure` naming the seam and the status.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release`
Expected: PASS, three runs in a row.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Client tests/Doment.Client.Tests
git commit -m "feat(client): recreate a lost decoder or presenter"
```
````

## A7 — Task 17
Reason: The A17 allocation case lives in `tests/Doment.Client.Tests/walking-skeleton.acceptance.cs` as `a17_…`, not in the EndToEnd file; the filter as written matches nothing.
Cost if wrong: None. As written, the task creates a duplicate test or passes with zero tests run.
### Old
````text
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
````
### New
````text
- Test: `tests/Doment.Client.Tests/walking-skeleton.acceptance.cs` (its A17 allocation case, `a17_the_worker_sender_and_client_receive_threads_allocate_0_bytes_over_frames_100_to_1100`, superseded by this spec's A13 per spec section 6)

**Interfaces:**
- Consumes: Contracts "`SteadyAllocatedBytes` properties"
- Produces: Contracts "`Doment.Host`" and "`Doment.Client`" — the new allocation properties

**Items:** 1

**Depends on:** Task 9, Task 10, Task 15

**Evaluation:** files 1 - spec 2 - coupling 1 - risk 2 = 6

- [ ] **Step 1: Extend the test `tests/Doment.Client.Tests/walking-skeleton.acceptance.cs` A17 allocation case (`a17_the_worker_sender_and_client_receive_threads_allocate_0_bytes_over_frames_100_to_1100`)**

- The case (integration, loopback `UdpDatagramSocket`, `SystemClock`, its 1,500 frames at 120 fps, the client's `PresentOptions(120, 33)`, Probes running) asserts 0 for the worker's, the sender's and the receive thread's `SteadyAllocatedBytes`, and also for `HostEndpoint.ReceiveSteadyAllocatedBytes` and `ClientSession.MainSteadyAllocatedBytes` (each read at its own loop iteration after the 100th and 1,100th frame, Contracts) and `ClientSession.PresentSteadyAllocatedBytes` (over refreshes 100 to 1,100) (A13); fails today because those three properties do not exist.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release -- --filter-method "*a17_the_worker_sender_and_client_receive_threads*"`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. The three properties per Contracts "`SteadyAllocatedBytes` properties", each read by its own thread at the points Contracts gives, with the frame counters published through `Volatile`; any allocation they expose on those paths is removed, not excused.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release -- --filter-method "*a17_the_worker_sender_and_client_receive_threads*"`
Expected: PASS (exactly one test run), three runs in a row.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Host src/Doment.Client tests/Doment.Client.Tests
git commit -m "test(client): measure steady-state allocation with timing"
```
````

## A8 — Task 18
Reason: Spec section 9 fixes `clean` at 10 s, `64x64`, refresh 60, and `offset` at 5 s; the shipped files are the tested ones and should state these values.
Cost if wrong: None; the explicit values equal the spec's.
### Old
````text
1. `tools/harness/clean.json` and `offset.json` per spec section 9, seed 1, the walking skeleton's clean network (agent `10.0.0.1`, client `10.0.0.2`); the client's command is the walking skeleton's `sh -c` wait for `../agent.log`'s `listening` line, then `exec doment connect 10.0.0.1:9300 --duration <s> --fps 60 --report report.json --report-frames`; `offset.json` adds `"clockOffsetSeconds": 1000` to the client and `--duration 5`.
````
### New
````text
1. `tools/harness/clean.json` and `offset.json` per spec section 9, seed 1, the walking skeleton's clean network (agent `10.0.0.1`, client `10.0.0.2`); the client's command is the walking skeleton's `sh -c` wait for `../agent.log`'s `listening` line, then `exec doment connect 10.0.0.1:9300 --duration <s> --fps 60 --size 64x64 --refresh 60 --report report.json --report-frames`, with `<s>` 10 in `clean.json`; `offset.json` is `clean.json` with `"clockOffsetSeconds": 1000` on the client and `<s>` 5.
````

## A9 — Header
Reason: The test that pins the literal schema text is Task 13's `HarnessReportTests::Schema`, not Task 11's.
Cost if wrong: None.
### Old
````text
- `Utf8JsonWriter` with default options writes no spaces, so the report holds the literal `"schema":"doment-harness-report/1"` that `tools/harness.sh` checks: documentation, https://learn.microsoft.com/dotnet/api/system.text.json.jsonwriteroptions.indented (default false); Task 11's test pins it.
````
### New
````text
- `Utf8JsonWriter` with default options writes no spaces, so the report holds the literal `"schema":"doment-harness-report/1"` that `tools/harness.sh` checks: documentation, https://learn.microsoft.com/dotnet/api/system.text.json.jsonwriteroptions.indented (default false); Task 13's test (`HarnessReportTests::Schema`) pins it.
````

## A10 — Task 18
Reason: Task 1 found a cold first-packet round trip of 16 ms. A3's 2 ms bound still applies to `maxBoundNs` with the first estimate included, because the harness's probes start after the Accept on a warm flow. Task 18 must check this and must not loosen the bound.
Cost if wrong: five extra `Offset` runs and one recorded row in the plan's Measurements section.
### Old
````text
3. Measure, for the riskiest assumption: run `Delivery` ten times and record, in the plan's `## Measurements` section, the `replaced` count before and after frame 30 and the spread of `receivedNs - captureNs` from frame 30 on, for each run; if any run breaks A18's bar, record it and raise a ruling before Task 20.
````
### New
````text
3. Measure, for the riskiest assumption: run `Delivery` ten times and record, in the plan's `## Measurements` section, the `replaced` count before and after frame 30 and the spread of `receivedNs - captureNs` from frame 30 on, for each run; if any run breaks A18's bar, record it and raise a ruling before Task 20.
4. A3's bound (ruling after Task 1): `Offset` asserts `maxBoundNs` at most 2,000,000 as spec section 7 defines it, the first estimate's bound included; do not raise the bound, and do not exclude early probes or frames timed with the first estimate. Task 1's 16 ms first round trip was a cold flow's first packet; the client's first Probe follows Hello and Accept on the same socket pair. Run `Offset` five times and record each run's `maxBoundNs` and `boundNs` in the plan's `## Measurements` section (Task 18 rows); if any run's `maxBoundNs` exceeds 2,000,000, record it and raise a ruling on A3's bound before Task 19.
````

## A11 — Task 20
Reason: The plan says "raise a ruling" when A20 is over, but gives no step to carry out after that. The ruling is to record A20 as unmet and continue, because no file in Task 20 can reduce test time and the owner confirmed the limits.
Cost if wrong: The epic merges with A20 unmet but recorded, and the owner has to schedule test-time work afterwards.
### Old
````text
Run on an idle host: `time timeout 1200 bash build/check.sh test`, then `time timeout 900 dotnet test --project tests/Doment.EndToEnd.Tests -c Release`, and record both real times in the plan's `## Measurements` section. Expected: under 420 s and under 120 s. If either is over, record the figures and raise a ruling.
````
### New
````text
Run on an idle host: `time timeout 1200 bash build/check.sh test`, then `time timeout 900 dotnet test --project tests/Doment.EndToEnd.Tests -c Release`, and record both real times in the plan's `## Measurements` section. Expected: under 420 s and under 120 s. If either is over, record the figures and raise a ruling.

Ruling (2026-11-29, both limits exceeded at 3f24a0e on a shared host that was not idle): change no test, no `build/check.sh` and no limit. A20 stays unmet and is reported to the owner.
1. Add Task 20 rows to `## Measurements`, dated 2026-11-29, at 3f24a0e:
   - `check.sh test`: run 1 took 584 s and exited 1. Two EndToEnd bench tests failed the `Links()` teardown check while another session's Docker containers added and removed veth links; load average 4.1. Run 2 took 561 s and exited 0 with 581 passed; load average 1.6 at the start and 2.3 at the end.
   - EndToEnd alone: 144 s real (test-platform duration 137 s), 63 passed.
   - Each project alone, wall time including its build: Bench 187 s, Client 156 s, EndToEnd 139 s, Host 65 s, Worker 17 s, Simulation 14 s, Core 10 s, Protocol 4 s.
   - The Result column says: "A20 not met: over 420 s and 120 s. The host was not idle (other sessions' benchmarks, tests and containers ran throughout), so the idle-host figure is unknown. Walking skeleton baseline: 337 s and 55 s. `step_test`'s 600 s limit leaves 16 to 39 s of headroom."
2. In `docs/architecture.md`, the "Walking skeleton" test-time bullet (Step 3) gives these figures with the limits 420 s and 120 s, says A20 is not met, and points at the plan's `## Measurements`. It must not say that the limits hold.
3. In Step 4, if `bash build/check.sh` fails only because its test step reached the 600 s limit, or only on a `BenchRun` teardown `Links()` assertion while another process changed the host's links, rerun it once and record both runs. Any other failure, or a second failure, stops the task and needs a ruling.
4. The task's completion line lists "A20 not met (561 s / 144 s against 420 s / 120 s)" under remaining.
````

## A12 — Spec A20
Reason: Owner ruling 2026-11-29 on register row 4. `Doment.EndToEnd.Tests` runs its 89 tests in one serial collection, mostly real-time scenario runs that spec acceptance statements own, and module parallelism in `build/check.sh` does not shorten it: 207 s at load average 3 on 2026-11-29 with its 89 tests (the 144 s figure predates its 26 acceptance tests). `build/check.sh test` meets 420 s by running three test modules at a time (`docs/dforge/test-simplifier/2026-11-29.md`).
Cost if wrong: The EndToEnd suite keeps costing up to 240 s per run; tightening it later means parallelizing its classes or shortening scenario runs.
### Old
````text
A20. [demo, confirmed] On this host `bash build/check.sh test` finishes in under 420 seconds and `Doment.EndToEnd.Tests`' share in under 120 seconds, both measured and recorded.
````
### New
````text
A20. [demo, confirmed] On this host `bash build/check.sh test` finishes in under 420 seconds and `Doment.EndToEnd.Tests`' share in under 240 seconds, both measured and recorded.
````

## A13 — Spec A21
Reason: network test bench amendment A14 skips the bench-starting tests on CI machines that refuse unprivileged user namespaces, so `skipped: 0` cannot hold there. Owner ruling 2026-11-30.
Cost if wrong: A21 proves less on CI; the harness's bench runs are proven by gate 2 and gate 5 on this host.
### Old
````text
A21. [demo, high] On the pushed epic branch, the CI `check` job ends `success` on each of the two `doment-linux` machines, re-run until both have run it, each with `skipped: 0`; the `acceptance` job ends `success`.
````
### New
````text
A21. [demo, high] On the pushed epic branch, the CI `check` job ends `success` on each of the two `doment-linux` machines, re-run until both have run it, each with `skipped: 0`, or, on a machine that refuses unprivileged user namespaces, with the bench-starting tests skipped and the skip warning in its log; the `acceptance` job ends `success`.
````
