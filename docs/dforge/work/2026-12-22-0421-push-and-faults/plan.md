# M1 and M2 follow-ups, part 1: a pushable master, and the faults that can be triggered

**Design:** docs/dforge/work/2026-12-22-0334-m1-m2-follow-ups/design.md · part 1 of 3
**Asked:** 1. Make `master` pushable again, and see it pass on CI. 2. Close the faults that a peer, a local user or a failing system call can trigger. 3. (added by the owner on 2026-12-22, during the build) CI uses GitHub-hosted runners beside the self-hosted ones.
**Panel:** requirements, design, feasibility, verification, risk; judge dforge:judge-opus; 18 confirmed and fixed, 1 refuted
**Approved:** 2026-12-22
**Landed:** 2026-12-22 120c4e5, from 120c4e5
**Closed:** 2026-12-22 — landed on the owner's word

## What reading the code found

- The pin is the only known block to a push. e3cb121d8 is no longer on the framework's `master`; 448b6c751 is, and both have the tree 149055d11.
- CI has run nothing since 2026-12-03, so 222 commits are untested there. The GitHub repository is public.
- Reproduced on the NativeAOT agent at its open-file limit: the receive loop uses one full core (302 CPU ticks in 3 s, against 15 idle) and logs nothing about TCP, while the control socket logs about 50 lines a second.
- `HostPairing.Hello` binds the window before it checks the PairHello. The identity spec lets only a valid one bind it, but two tests expect the present result for the host's own key.
- A capture or encoder that throws ends the process, from the worker thread and from `Start` alike.
- `HostControlTests.ConnectionRules(FifthConnection)` fails by a test fault: `ControlScene.Connects` sends on a socket the host may already have closed.
- 23 documents and `docs/dforge/work/` are uncommitted. `docs/architecture.md` is one of them, and this plan edits it too.

## Design decisions

- D1: Run CI on this plan's branch first, before the code phases — failures from 222 untested commits should surface early. `workflow_dispatch` gives the full scope; the pin's ancestry is checked here with `DOMENT_GATE_PIN_ON_MASTER=1`, because CI checks it only for `master`.
- D2: A PairHello is checked before the window is bound. An invalid one gets PairRefused 4, leaves no state, and the operator sees nothing. The window now survives bad datagrams, so checks take a start from a `HandshakeStartBucket` of their own, 64 a second, and the rest are dropped. A check costs about 26 µs, so a flood costs the receive thread under 2 ms a second. Valid ones draw on the same bucket.
- D3: An accept that fails before a connection exists is the listener's fault, except `WouldBlock`, `ConnectionAborted`, `Interrupted` and the network errors accept(2) says to retry. For 100 ms `SocketReadiness` then leaves the listener out of its socket set; the receive thread never sleeps, so UDP goes on. Later failures are the peer's and stay silent.
- D4: Accept failures log at most one line a second with the number held back, like the handshake lines: `tcp accept failed <error>` and `control accept failed <error>`.
- D5: A capture or encoder that throws ends its stream, not the agent, with a new end reason 6, `failed`. The exception goes to the host's log only, since its text can hold paths. One that throws in `Start` gives StreamBusy 3, and what was already started is disposed. Reusing `device-lost` would hide a defect as a hardware event.
- D6: The faults marked "not reachable today" are closed too (I44, I45, I47, I51, I52, I69): each is a guard of a few lines. I48 and I60, from ask 7, come along because their files change anyway.
- D7: Gates 1 to 4 run here although CI's `check` job repeats them: every push is yours to make, so a red job would cost you another one.
- Interfaces: `SocketError IStreamListener.TakeFailure()` (`Success` when none); `string? IMediaLink.Failure => null`, a default member, so the closed epics' fake links stay as they are; `EndReason.Failed = 6`; `PairingResponder.Accepts(in SecureMessage, IDeviceKey)`, beside `OnHello`'s own check, which stays; an internal `LineLimit` in `Doment.Host`, which `HandshakeAdmission` uses too.
- Out of scope: asks 3 to 7 except as named here; the owner of an existing state directory, which .NET cannot read without a new system call.
- Rules: `docs/dforge/gates.md`; `docs/architecture.md`, edited in the same change.

## Decisions for the owner

1. Commit your uncommitted documents to `master` as one `docs` commit before the branch is made? — recommended: yes, because this plan edits `docs/architecture.md` as well.
2. Push this branch, and `master` once it has landed? — recommended: yes, but it cannot be undone: it makes the 222 commits public. A pattern search found no private key or token in them or in your uncommitted documents; they do show local tool paths under `/root`. You run the commands.
3. Change two acceptance tests of closed epics? — recommended: yes. A10 of device identity expects the host's own key to end the pairing window (D2); A2 of media transport expects exactly five end reasons (D5).
4. One valid PairHello from a stranger still holds the window for up to 60 s, as the spec allows. Leave it? — recommended: yes, for the security review (roadmap part 49), because closing it needs a new protocol rule. The same goes for a flood above 64 a second, which can still crowd out a real client while it lasts; today one bad datagram is enough.

## Phases

### Phase 1: The pin, and a first CI run (done)
Delivers: asked 1 · Changes: `build/darkraise-framework.pin`, "The pin" in `docs/architecture.md` · about 12 KB to read
- Write 448b6c751ec7111ba631253ecb62c4648b04ab9b into the pin file, run `bash tools/framework.sh sync`, and record the rewrite of 2026-12-15 beside the pin's first value.
- Check: `DOMENT_GATE_PIN_ON_MASTER=1 bash build/gate.sh` ends with `0 violations`
- Stop: on each runner host run `ffmpeg -encoders | grep libx264`, and `ghr package install ffmpeg` where it finds nothing; then `git push -u origin <branch>` and `gh workflow run ci.yml --ref <branch>`, once the phase is committed and the handoff note written

### Phase 2: The pairing window (done)
Delivers: asked 2 (I57, I48) · Changes: `HostPairing.cs`, `PairingResponder.cs`, `HostPairingTests.cs`, the Host `a10_` own-key test, section 5 and A10 of the identity spec, the pairing text in `docs/architecture.md` · about 50 KB to read
- Test first: own key, off-curve identity and off-curve ephemeral key each get PairRefused 4, then a real client pairs in the same window. On a `ManualClock`, of 200 bad hellos exactly 64 are answered while the clock stands, and 64 more after one second.
- Build D2. A changed PairHello from the bound address gets PairRefused 2, as section 5 says.
- Check: `HostPairingTests` and the Host and Core `a10_` tests pass

### Phase 3: TCP accepts that keep failing (done)
Delivers: asked 2 (T21) · Changes: `TcpStreamTransport.cs`, `StreamTransport.cs`, `HandshakeAdmission.cs`, `HostEndpoint.cs` (`Accept`), the simulated listener, the test listeners in `StreamEndpointTests.cs` and `TransportRaceTests.cs`, `TcpStreamTests.cs` · about 55 KB to read
- Write `evidence/accept-limit.sh` in this plan's folder first: it publishes the agent, lowers its open-file limit while it runs, and measures as above. It fails today.
- Test first, with a listening socket that was shut down: every accept fails with `InvalidArgument`, and the wait wakes at most 20 times in a second. Of ten datagrams, each sent just after a rest begins, at least one is received within 20 ms: a sleeping receive thread fails all ten, one late wake under load fails none.
- Build D3, and D4 for TCP.
- Check: `TcpStreamTests`, `StreamEndpointTests`, `AdmissionTests` and `TransportRaceTests` without its a18 (a listed timing test) pass, and the script's TCP half

### Phase 4: The control socket (done)
Delivers: asked 2 (I58, I59), asked 1 (`FifthConnection`) · Changes: `HostControl.cs`, `HostControlTests.cs` · about 34 KB to read
- An exception from the admit check or the thread start closes that connection, takes it off the list, logs one line, and accepting goes on.
- Build D4 for the control socket.
- `Connects` first waits up to 50 ms for its socket to turn readable, so a refused connection is already closed when it sends: today's `Send` then fails every time, and `TrySend` fixes it.
- Check: `HostControlTests` passes, and all of `evidence/accept-limit.sh`

### Phase 5: Captures and encoders that throw (done)
Delivers: asked 2 (W6) · Changes: `MediaWorker.cs`, `InProcessWorkerLink.cs`, `IMediaLink.cs`, `StreamTypes.cs`, `HostSession.cs`, `HostEndpoint.cs` (`StreamRequest`), `MediaClient.cs` (its end-reason bound), their tests, the count in `media-transport.acceptance.cs` of the Protocol tests, the host session rules in `docs/architecture.md` · about 68 KB to read
- Test first: a throw from the wait, the encode, the disposal and `Start`. The ring is always completed, even when a disposal throws, and an encoder that throws in `Start` leaves the capture disposed.
- `ClientSessionTests` gets a StreamEnd with reason 6, reported as `failed`; reason 9 stays rejected.
- Check: `MediaWorkerTests`, `HostEndpointTests`, `ClientSessionTests` and all of `Doment.Protocol.Tests` pass

### Phase 6: State directory, key file and guards (done)
Delivers: asked 2 (I40, I42, I43, I44, I45, I47, I51, I52, I69; I60) · Changes: `StateDirectory.cs`, `EcdsaDeviceKey.cs`, `RecordDirection.cs`, `HostHandshake.cs`, `RetryTokens.cs`, `HandshakeAdmission.cs`, `HostEndpoint.cs` (its stop), `PairedListFile.cs`, `PolicyDecisionPoint.cs`, `ClientSession.cs`, their tests, the four callers of `Resolve`, the state directory text in the identity spec and `docs/architecture.md` · about 60 KB to read
- `Prepare` always creates, then always checks the mode; an internal overload takes the create step, so a test can let another process win. That test and the sealer's reach internal members by reflection, as `TcpStreamTests` does, because no project under `src/` opens its internals to tests. A key file holds only the key block and white space.
- `Resolve` ignores a relative `XDG_DATA_HOME`, and the command says so on standard error: a host that used one would otherwise get a new identity without a word. The "neither is set" messages say "no absolute XDG_DATA_HOME".
- A sealer refuses an earlier epoch; a refusal is written once and never after Dispose; the retry key is cleared when the endpoint stops, after which its use throws; a throwing sync callback counts as "not durable"; null arguments fail in the constructor.
- Check: the test classes of the changed files pass

### Phase 7: What the first CI run found (done)
Delivers: asked 1 · Changes: what the failures need · size unknown until the run is read
- A failure outside the design's ask 5 is fixed at its cause. A test named there is rerun once; if it fails again, its cause is found here. A test joins `build/timing-tests.txt` only under that file's own rule, and a job limit moves only on a measured run.
- With more than five separate causes, or one not found within the session, stop and give the owner the list and a new plan for it.
- Check: the tests that failed on CI pass here, where this host can show it
- Stop: push the branch and dispatch CI again, with the commands of phase 1, once the phase is committed and the handoff note written

### Phase 8: What the second CI run found (done)
Delivers: asked 1 · Changes: what the failures need, none when the run is green · size unknown until the run is read
- This is the first run with phases 2 to 6 in it. The rules of phase 7 hold.
- Check: the run is green, or the tests that failed on it pass here

## Sessions

Session 1: phase 1 · Session 2: phases 2-4 · Session 3: phases 5-6 · Session 4: phase 7 · Session 5: phase 8 · Session 6: Verify — each ends with a handoff note

## Acceptance

- A1 (asked 1): the pin is on the framework's `master` — `DOMENT_GATE_PIN_ON_MASTER=1 bash build/gate.sh` ends with `0 violations` on the last commit
- A2 (asked 1): a dispatched full run is green in all three jobs — `gh run view <id> --json conclusion,headSha`, whose commit is the last one that changes code or a file gate 5 applies to. If phase 8 or Verify commits a fix after the second run, the report leaves this row open and gives you the two commands for one more
- A3 (asked 1): after landing, the run of your push to `master` is green. Verify leaves this row open; closing the plan fills it
- A4 (asked 1): `FifthConnection` no longer depends on timing — test `HostControlTests.ConnectionRules`, whose refused attempt now always meets a closed socket
- A5 (asked 2): bad PairHellos leave the window usable and are limited — tests `HostPairingTests.InvalidHellosLeaveTheWindowOpen`, three rows, and `InvalidHellosAreLimited`; a changed one gets PairRefused 2 — `HostPairingTests.WindowRules`, new row
- A6 (asked 2): the published agent at its open-file limit uses under 60 CPU ticks in 3 s, logs one to four lines of each kind, and serves both sockets again once the limit is raised — `evidence/accept-limit.sh`
- A7 (asked 2): a throwing admit check costs one connection — test `HostControlTests.AdmitFailureKeepsListening`
- A8 (asked 2): a throwing capture or encoder gives the client `failed` and the host a line with the exception, and the next stream is served — new rows in `MediaWorkerTests.EndReasons`, `HostEndpointTests.EndingRules` and `ClientSessionTests`; `Start` gives StreamBusy 3
- A9 (asked 2): a directory another process makes with wider access during creation is refused, a relative `XDG_DATA_HOME` is ignored with a line, text around the key is `Corrupt` — `StateDirectoryTests.PrepareChecksWhatItDidNotMake`, `StateDirectoryTests.Resolve`, `AgentStateProcessTests.RelativeDataHomeIsReported` for the line, `EcdsaDeviceKeyTests.OnlyTheKeyBlock`
- A10 (asked 2): the guards of D6 — `RecordLayerTests.SealerRefusesAnEarlierEpoch`, `HandshakeTests.RefusalIsWrittenOnce`, `RetryTokenTests.DisposedTokensThrow`, `PairedListFileTests.ThrowingSyncIsNotDurable`, `PolicyTests.NullCapabilitiesThrow`, `ClientSessionTests.NullSecurityThrows`. Two things rest on the review alone: that the retry key's bytes are zeroed, and the failing thread start of phase 4
- A11 (asked 3): in the dispatched run of A2, `check` ran on `self-hosted, linux, x64` (the owner's change of 2026-12-22; it was `doment-linux`) and both acceptance jobs on `ubuntu-24.04` — `gh api repos/{owner}/{repo}/actions/runs/<id>/jobs --jq '.jobs[] | [.name, .labels]'`; the layout itself by `ci-pushed-branches.acceptance.sh`, A8 and A11

## Gates

- Build: `bash build/check.sh build portable` — budget 900 s
- Tests: `DOMENT_CHECK_TIMING_TESTS=skip bash build/check.sh test` — budget 1500 s
- NativeAOT publish: `bash build/check.sh aot` — budget 600 s
- Exception register: `DOMENT_GATE_PIN_ON_MASTER=1 bash build/gate.sh` — budget 180 s
- Reported, not gating: `bash build/ci.sh timing` — budget 1080 s
- On CI: gate 5, as the jobs `acceptance-repo` and `acceptance-fixtures` of the dispatched run
- Known: `MediaClientTests.PlaysAStream` under load, and the other tests the design names under ask 5

## Log

- 2026-12-22, planning: approved with the recommended answer to all four owner's decisions.
- 2026-12-22, planning: decision 1 is carried out, and this folder, the design's status and its roadmap row were written at the approval, so phase 1 no longer lists them.
- 2026-12-22, phase 1: the branch was made from `master` at 9982ec9, because `master` is the default branch.
- Owner's files: docs/dforge/work/2026-12-22-0334-m1-m2-follow-ups/design.md
- 2026-12-22, phase 2: `RefusalsAddNothing(HostsOwnKey)` is gone, since the row of `InvalidHellosLeaveTheWindowOpen` replaces it; the Host `a10_` own-key test has a new name that says what A10 now asks.
- 2026-12-22, phase 3: `TryAccept` also returns nothing while the listener rests, because the endpoint calls it after every wake, so UDP traffic would otherwise repeat the failing accept. An error .NET has no name for counts as the listener's.
- 2026-12-22, phase 3: before the change the evidence script measured 300 CPU ticks in 3 s at the limit (14 idle), no TCP line and 150 control lines; after it, 15 ticks and 3 TCP lines. `accept-limit.sh tcp` or `control` measures one half, and `AGENT=<path>` reuses a published agent.
- 2026-12-22, phase 4: a refused attempt met a closed socket only on some runs, so `FifthConnection` now makes one while all four connections are open; without `TrySend` it failed three times of three.
- 2026-12-22, phase 4: a connection joins the list once its thread has started, so a failing start leaves nothing to take off it.
- 2026-12-22, phase 5: a disposal that throws ends the stream as `failed` even when every frame was sent, so a defect there is not hidden behind `done`. The host's line is `worker failed <exception with its stack, on one line>`, for a failed start as well.
- 2026-12-22, phase 6: `StateDirectory.Resolve` takes the standard error writer and writes both of its lines itself, so the four commands no longer repeat the message. The mode of a new directory is checked too, so a file system that cannot hold mode 0700 is refused at the first run and not at the second.
- 2026-12-22, phase 6: `HostEndpoint` suppresses CA1001 as `MediaClient` does, because `Run` disposes the admission that holds the retry key.
- 2026-12-22, before phase 7: the owner made the pool serve the repository again and asked for CI on both kinds of runner. `check` stays on ghr, because it holds the tests with real-time bounds; both acceptance jobs move to `ubuntu-24.04`, so a run needs one ghr slot and a full run tests the code on both. The job limits stay until a run on GitHub's machines is measured.
- 2026-12-22, phase 7: on the owner's word the branch was pushed at 195491f and run 50968354457 dispatched; the queued runs of 3aceb0f were cancelled, so this is the first run with a result, and it holds phases 2 to 6 too.
- 2026-12-22, phase 7: on GitHub's machines `acceptance-fixtures` passed (18 min 18 s) and `acceptance-repo` failed (40 min 50 s) with one cause: `ubuntu-24.04` refuses unprivileged user namespaces, so every `tools/harness.sh run` ended with the bench's exit 4 (`measurement-harness` A16, `media-transport` a27 and a28, `media-sources` a13 and a14). The step that prepares the machine now allows them. The other five suites passed, both repository-build suites among them. `check` had no ghr runner yet.
- 2026-12-22, phase 7: taken up after an away handoff. 3ef6e7d, 2f494ef, 195491f and 43f9611 are this plan's own, and nothing was left uncommitted. `origin` still has the branch at 195491f, so 43f9611 waits for a push. The quick run 50968356163 failed with the same one cause as the full run.
- 2026-12-22 · phase 7 · Owner choice 1 (the owner pushes 43f9611): may 43f9611 be pushed and a full CI run dispatched — because a run never pushes, and the push was asked for but not answered; not a push from this session; affects asked 1 and 3, A2, A11, phase 8
- 2026-12-22 · phase 7 · Owner choice 2 (the owner makes each later push): may later CI fixes be pushed to this branch without asking — because only the owner can give a standing permission to push; not pushing until phase 8 is done, which the note recommended; affects asked 1, A2, phase 8
- 2026-12-22 · phase 7 · Owner choice 3 (leave the framework fetch as is): limit the fetch that prints the private framework's branch names in public logs — because only names show, runs have already printed them, and the check of the pin against the framework's `master` needs that history; not a fetch of the pin and `master` alone; affects `.github/workflows/ci.yml`, which stays unchanged
- 2026-12-22 · phase 7 · Owner choice 4 (close phase 7 without `check`): wait for a result of `check`, which has had no ghr runner since the push — because the next push replaces the queued job anyway, and phase 8 reads `check` in the second run; not holding phase 7 open; affects asked 1 and 3, A2, A11, phase 8
- 2026-12-22, phase 7: its check passed at 43f9611. `measurement-harness` (A16), `media-transport` (a27 and a28 among 4) and `media-sources` (a13 and a14 among 8) pass on this host, which allows user namespaces. That the new step lifts the refusal on GitHub's machines, and that the bench meets its bounds there, only the next run shows.
- 2026-12-22, phase 8: on the owner's word ("you do it") the session pushed the branch at 80859c7 and dispatched the full run 50989870021, which settles owner choice 1. The word was for this push; choice 2 stands. ghr is not on this host, so its pool is still the owner's to check.
- 2026-12-22, phase 8: nothing to fix so far. The quick run 50989870215 of 80859c7 passed both acceptance jobs on GitHub's machines, `acceptance-repo` in 15 min with all six of its suites, so 43f9611 lifts the refusal and the harness scenarios met their bounds there once. Of the full run 50989870021 `acceptance-fixtures` passed (16 min); at 14:02 `acceptance-repo` was still running and `check` had no ghr runner.
- 2026-12-22, phase 8: the owner said not to wait for CI ("no need to wait for CI, can continue"), so the phase closes before its check is met and Verify starts in the same session. The report gives A2 and A11 as the full run stands then.
- 2026-12-22, Verify: the review found that a refused sender thread ended the agent (F1, Medium), which asked 2's words cover though no phase lists it; 0cdedaf ends the stream as `failed` instead, and `evidence/thread-limit.sh` shows it on the published agent.
- 2026-12-22, Verify: `acceptance-repo` of the full run 50989870021 failed. Its `a26` is a fault of the bench under util-linux 2.39 and is fixed in 2f0d2c6; its a27 showed 590 of 600 against the owner's floor of 591, which stays for the owner. Both fixes came after the second run, so A2 stays open, as its line says.
- 2026-12-22, Verify: the review went to `dforge:judge-opus` and not to Fable, as the owner's own rules ask for reviews.
- 2026-12-22, Verify: on the owner's word ("1, and you do it") the branch was pushed at 330b01b and the full run 51003068221 dispatched. Both acceptance jobs passed, so 2f0d2c6 holds on GitHub's machines. `check` had no ghr runner at 15:58, which alone keeps A2 and A11 open; A3 waits for the push to `master`.
- 2026-12-22, Verify: the owner will not set a label for each repository in ghr, so `check` asks for `self-hosted, linux, x64` instead of `doment-linux`, and A11 names those labels. The workflow is a file gate 5 applies to, so A2 needs one more full run.
- 2026-12-22, Verify: the owner answered the handoff note's three questions. 880b7ed was pushed and the full run 51042990516 dispatched on that word. a27 keeps its floor of 591, and a job that fails only on it is rerun without asking. Once CI is green and the report is accepted, the branch lands as a fast-forward merge into `master`; the push of `master` is asked for then.
- 2026-12-22, Verify: ghr took `check` of both runs within 30 seconds of the push. Its runners for doment carry `self-hosted, linux, x64, docker, homelab`, so the missing label `doment-linux` was the cause, and ghr serves the repository.
- 2026-12-22, Verify: the full run 51042990516 of 880b7ed is green in all three jobs, so A2 and A11 are met; only A3, the run of the push to `master`, is open. In the quick run 51042992992 `MediaClientTests.PlaysAStream` failed on `secondary` (591 of 600 frames, 9 skipped by the host). It is named under ask 5, so its job was rerun once, and passed.
- 2026-12-22, Verify: the owner chose a27's floor on the figure "one of eight runs", which was wrong: only a27 itself applies the floor, once in each `acceptance-repo` job, so it was one of four then and is one of six now.
- 2026-12-22, closing: the owner accepted the report with A3 open and gave the word to merge the branch into `master` and to push `master`. a27 keeps its floor with the corrected figure known.
