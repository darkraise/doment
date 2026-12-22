# Verification: M1 and M2 follow-ups, part 1: a pushable master, and the faults that can be triggered

**Plan:** docs/dforge/work/2026-12-22-0421-push-and-faults/plan.md · **Branch:** dforge/2026-12-22-0421-push-and-faults · **Head:** 2f0d2c6 (the last commit that changes code; 38413be changed the CI workflow) · **Date:** 2026-12-22

## Choices made for the owner

| # | Choice | The question, and why this option | Not taken | What it affected | To change it |
|---|---|---|---|---|---|
| 1 | The owner pushes 43f9611 | May it be pushed and a full run dispatched: a run never pushes | A push from the run | Settled: the owner gave the word the same day, and 80859c7 was pushed | Nothing left |
| 2 | The owner makes each later push | May later CI fixes be pushed without asking: only the owner can give that permission | Pushing freely until phase 8 is done | Asked 1: every later push waited for the owner's word, given each time on the same day; 880b7ed is pushed | Give the permission |
| 3 | Leave the framework fetch as is | Limit the fetch that prints the private framework's branch names in public logs: only names show, and the check of the pin needs the history | Fetching the pin and `master` alone | The fetch in `.github/workflows/ci.yml` is unchanged | Ask for the limited fetch |
| 4 | Close phase 7 without `check` | Wait for `check`, which has no ghr runner: the next push replaces the queued job | Holding phase 7 open | Settled: `check` passed in the full run 51042990516 | Nothing left |

## Asked items

| # | Asked | Result | Evidence or what is missing |
|---|---|---|---|
| 1 | Make `master` pushable again, and see it pass on CI | not verified | Pushable: the pin is on the framework's `master`, and gate 4 gives `0 violations` with `DOMENT_GATE_PIN_ON_MASTER=1` (A1). `FifthConnection` no longer depends on timing (A4, `HostControlTests.ConnectionRules`). The full run 51042990516 of 880b7ed is green in all three jobs (A2); no commit since then changes code, CI or a test. **Open:** the run of the push to `master` itself (A3), which can only follow the landing. Owner: accept this report; then the branch is merged and `master` pushed |
| 2 | Close the faults that a peer, a local user or a failing system call can trigger | done and checked | A5 to A10: every test they name passes in gate 2. A6: `evidence/accept-limit.sh` gives 16 CPU ticks in 3 s at the open-file limit (14 idle), 3 log lines of each kind, and both sockets serve again. One more fault of this kind, found by the review, is closed: `evidence/thread-limit.sh`. By reading alone, as A10 says: the retry key's bytes are zeroed, and a failing thread start in `HostControl` costs only its connection. `NullCapabilitiesThrow`, `NullSecurityThrows` and `FailedEndIsReported` pass but were not seen to fail before the change |
| 3 | CI uses GitHub-hosted runners beside the self-hosted ones | done and checked | In the full run 51042990516 `check` ran and passed on a ghr runner, found by the labels `self-hosted, linux, x64`, and both acceptance jobs ran on `ubuntu-24.04` (A11). `ci-pushed-branches.acceptance.sh` passes (22 of 22). Before 38413be `check` never started on this branch, because it asked for `doment-linux`, which ghr's runners for doment do not have |

## CI

| Run | Commit | `acceptance-repo` | `acceptance-fixtures` | `check` |
|---|---|---|---|---|
| 51042990516, full | 880b7ed | passed, 49 min 56 s | passed, 14 min 53 s | passed, 44 min 49 s, on `primary` |
| 51042992992, quick | 880b7ed | passed, 14 min 45 s | passed | failed on `PlaysAStream`, 41 min 54 s, on `secondary`; the rerun passed, 43 min 48 s, on `primary` |
| 51003068221, full | 330b01b | passed, 65 min 33 s | passed, 18 min | never ran, wrong label |
| 51003069722, quick | 330b01b | passed, 17 min | passed | never ran, wrong label |
| 50989870021, full | 80859c7 | failed, 50 min | passed, 16 min | never ran, wrong label |

`check` passed in the full run with 1,769 tests passed, 0 failed and 3 skipped. In the quick run `MediaClientTests.PlaysAStream` failed: 591 of 600 frames arrived, and the host had skipped the other 9. The host skips a frame instead of queueing it when frames arrive in a burst after its worker or sending thread stalled, so nothing was lost and the test failed without a defect. The design lists it under ask 5, and the plan's rule for such a test is one rerun. It passed in the rerun and in the full run, both on `primary`; on `secondary` it has run once and failed. **It can come back, on `master` too.** By reading, the pacer change of the design's part 2 does not cure it, because the skip rule counts admitted bytes against elapsed time and not what the pacer sent; part 3 has to.

The failed run 50989870021 had two causes:

- **The bench misread a killed run (10 of 11 failed checks, all from `a26` of `Doment.Bench.Tests`); fixed in 2f0d2c6, and passed on GitHub's machines since.** The `unshare` of util-linux 2.39.3, which Ubuntu 24.04 has, exits 1 when SIGKILL ends its child, and the bench passed that on as "a node failed". The tests of the bench ran on GitHub's machines for the first time, so the fault is older than this branch. With Ubuntu's binary on this host `a26` failed before the change and passes after it; it passes with 2.41 too.
- **`media-transport` a27: 590 of 600 frames, against a floor of 591; it can come back.** It missed in one of the six `acceptance-repo` jobs that got that far on GitHub's machines, by one frame. An earlier version of this report said one of eight runs; that counted a second run of the scenario in each job, in `measurement-harness`, which does not look at the frame count. The owner confirmed the floor on 2026-12-09 knowing of a 590 (media transport register, row 10), and on 2026-12-22 chose to keep it and to rerun a job that fails only on it.

## Gates

All local gates ran on 2f0d2c6. An earlier round on 5389030 passed as well.

| Gate | Command | Result | Time |
|---|---|---|---|
| 1 Build | `bash build/check.sh build portable` | pass | 216 s |
| 2 Tests | `DOMENT_CHECK_TIMING_TESTS=skip bash build/check.sh test` | pass: 1,770 passed, 0 failed, 2 skipped (deferred cases of media sources, row 6) | 506 s |
| 3 NativeAOT publish | `bash build/check.sh aot` | pass | 63 s |
| 4 Exception register | `DOMENT_GATE_PIN_ON_MASTER=1 bash build/gate.sh` | pass, `0 violations`, on 880b7ed too | 43 s |
| Timing, not gating | `bash build/ci.sh timing` | pass, 14 of 14 | 86 s |
| 5 Build-system acceptance | on CI, run 51042990516 at 880b7ed | pass: every suite of both acceptance jobs | 50 min |

The `check` job of that run repeated gates 1 to 4 on ghr and passed; CI checks the pin against the framework's `master` only on a push to `master`. The timing step of `check`, which does not gate, failed in all three `check` jobs of 880b7ed: `a5` of the bench (p99 lateness 6.7 to 10.4 ms against 5 ms), and on `secondary` also `a18` with UDP working (one skipped frame of 240).

## Review

One reviewer (`dforge:judge-opus`; the owner's rules prefer it to Fable for reviews) read the whole diff, and a second one judged. No Blocker or High.

- **F1, Medium, fixed in 0cdedaf:** when the system refused the thread of a stream's sender, a paired client's ordinary StreamRequest ended the whole agent. Reproduced on the published agent with a cap on its threads. Now the client gets StreamEnd with reason `failed`, the host logs `sender failed <exception>`, and the next stream is served. No unit test covers it: a refused thread needs a limit from outside the process.
- The judge confirmed both fixes. Refuted: none.

**Low, listed and not fixed:**

- `docs/dforge/specs/2026-11-25-ci-pushed-branches-design.md:131`: the step list lacks the step that prepares a GitHub-hosted runner, line 150 gives only the 20 GB minimum, line 161 names only ghr for a missing package, and lines 98 and 206 still say that the pool needs three runners.
- `docs/dforge/specs/2026-12-06-media-transport-design.md:62`: no spec gives end reason 6 (`failed`); only `docs/architecture.md` does.

## Not in scope, noticed

- `docs/architecture.md:944` says that the acceptance jobs have not been measured on GitHub's machines. Two full runs are green there now, with at most 65 min 33 s of the 105 for `acceptance-repo` and 18 min of the 60 for `acceptance-fixtures`. The rule there asks for three such runs, so the limits stay.
- `check` now takes 42 to 45 minutes of its 65. The rule there is about twice the longest of three green full runs, which it no longer meets.
- `build/ci.sh:128` says that every skipped test lacks the bench's prerequisites. The three skipped on ghr are others: the two deferred media sources cases, and by reading `a26` of device identity (a control connection from another user), which needs root and so never runs on CI.
- ghr gave `check` 3 CPUs on `primary` and 5 on `secondary`. `docs/architecture.md:1007`, `build/ci.sh:112` and `build/check.sh:256` say 3 for every runner.
- `doment connect` exits 0 when the host ends a stream as `failed` with no frame sent. That is the documented rule, but only `--report` shows the reason.
- `media-transport` a27 prints its frame count only when it fails, so passing runs give no numbers for a floor.
- `media-sources` a13 prints its frame shares on CI and does not assert them, as its header says. In the three green jobs read, the two game scenarios with 0% and 1% loss verified 1,185 or 1,186 of 1,200 frames against the local floor of 1,187. That belongs to the design's open question 2.
- QA case A1 of `ci-pushed-branches.qa.acceptance.sh`, which no gate runs, reads the last runs on GitHub and fails while they include ones whose `check` never started.

## Next

1. **Recommended:** Accept this report, merge the branch into `master` and push `master` — asked 1 closes when the run of that push is green · `Close docs/dforge/work/2026-12-22-0421-push-and-faults/plan.md: merge, and push master.`
2. Plan the design's part 3 before part 2 — it covers the tests that fail without a defect, and one of them, `PlaysAStream`, can now turn CI red on any push · `Plan docs/dforge/work/2026-12-22-0334-m1-m2-follow-ups/design.md part 3 with dforge:planning.`
3. Plan the pacer change, the design's part 2 — expected to help the frames that a loaded machine drops · `Plan docs/dforge/work/2026-12-22-0334-m1-m2-follow-ups/design.md part 2 with dforge:planning.`
