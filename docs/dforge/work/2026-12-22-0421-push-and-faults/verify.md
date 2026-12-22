# Verification: M1 and M2 follow-ups, part 1: a pushable master, and the faults that can be triggered

**Plan:** docs/dforge/work/2026-12-22-0421-push-and-faults/plan.md · **Branch:** dforge/2026-12-22-0421-push-and-faults · **Head:** 2f0d2c6 (the last commit that changes code) · **Date:** 2026-12-22

## Choices made for the owner

| # | Choice | The question, and why this option | Not taken | What it affected | To change it |
|---|---|---|---|---|---|
| 1 | The owner pushes 43f9611 | May it be pushed and a full run dispatched: a run never pushes | A push from the run | Settled: the owner gave the word the same day, and 80859c7 was pushed | Nothing left |
| 2 | The owner makes each later push | May later CI fixes be pushed without asking: only the owner can give that permission | Pushing freely until phase 8 is done | Asked 1: 0cdedaf and 2f0d2c6 are not pushed, so no CI run holds them | Push, or give the permission |
| 3 | Leave the framework fetch as is | Limit the fetch that prints the private framework's branch names in public logs: only names show, and the check of the pin needs the history | Fetching the pin and `master` alone | The fetch in `.github/workflows/ci.yml` is unchanged | Ask for the limited fetch |
| 4 | Close phase 7 without `check` | Wait for `check`, which has no ghr runner: the next push replaces the queued job | Holding phase 7 open | Asked 1 and 3: `check` still has no result | ghr has to serve the repository |

## Asked items

| # | Asked | Result | Evidence or what is missing |
|---|---|---|---|
| 1 | Make `master` pushable again, and see it pass on CI | gap | Pushable: the pin is on the framework's `master`, and gate 4 gives `0 violations` with `DOMENT_GATE_PIN_ON_MASTER=1` (A1). `FifthConnection` no longer depends on timing (A4, `HostControlTests.ConnectionRules`). **Not seen to pass on CI** (A2, A3): in the full run 50989870021 of 80859c7 `acceptance-fixtures` passed, `acceptance-repo` failed for the two causes under "CI", and `check` had no runner. Closing it: a push of the two fixes, a ghr runner for `check`, a decision on a27, then the push to `master` |
| 2 | Close the faults that a peer, a local user or a failing system call can trigger | done and checked | A5 to A10: every test they name passes in gate 2. A6: `evidence/accept-limit.sh` gives 16 CPU ticks in 3 s at the open-file limit (14 idle), 3 log lines of each kind, and both sockets serve again. One more fault of this kind, found by the review, is closed: `evidence/thread-limit.sh`. By reading alone, as A10 says: the retry key's bytes are zeroed, and a failing thread start in `HostControl` costs only its connection. `NullCapabilitiesThrow`, `NullSecurityThrows` and `FailedEndIsReported` pass but were not seen to fail before the change |
| 3 | CI uses GitHub-hosted runners beside the self-hosted ones | not verified | Both acceptance jobs ran on `ubuntu-24.04` in run 50989870021, and `ci-pushed-branches.acceptance.sh` passed there. `check` is queued for `doment-linux` and has not run on it (A11). Owner: on the ghr host, see that `allow_public` is set for doment, and that the `doment-linux` pool runs and lists `darkraise/doment` |

## CI

Run 50989870021, `acceptance-repo`, 50 min 26 s. The quick run 50989870215 of the same commit passed both acceptance jobs.

- **The bench misread a killed run (10 of 11 failed checks, all from `a26` of `Doment.Bench.Tests`); fixed in 2f0d2c6.** The `unshare` of util-linux 2.39.3, which Ubuntu 24.04 has, exits 1 when SIGKILL ends its child, and the bench passed that on as "a node failed". The tests of the bench ran on GitHub's machines for the first time, so the fault is older than this branch. With Ubuntu's binary on this host `a26` failed before the change and passes after it; it passes with 2.41 too.
- **`media-transport` a27: 590 of 600 frames, against a floor of 591; open.** The clean scenario ran four times on GitHub's machines and missed once, by one frame; each CI job runs it twice. The owner confirmed the floor on 2026-12-09 knowing of a 590 (media transport register, row 10), so it was not moved.

## Gates

All local gates ran on 2f0d2c6. An earlier round on 5389030 passed as well.

| Gate | Command | Result | Time |
|---|---|---|---|
| 1 Build | `bash build/check.sh build portable` | pass | 216 s |
| 2 Tests | `DOMENT_CHECK_TIMING_TESTS=skip bash build/check.sh test` | pass: 1,770 passed, 0 failed, 2 skipped (deferred cases of media sources, row 6) | 506 s |
| 3 NativeAOT publish | `bash build/check.sh aot` | pass | 63 s |
| 4 Exception register | `DOMENT_GATE_PIN_ON_MASTER=1 bash build/gate.sh` | pass, `0 violations` | 43 s |
| Timing, not gating | `bash build/ci.sh timing` | pass, 14 of 14 | 86 s |
| 5 Build-system acceptance | on CI, run 50989870021 at 80859c7 | fail: `acceptance-repo`, as above; the bench code behind `a26` was the same at the base (compared, not run there), and a 590 of a27 is on record from before the branch | 50 min |

## Review

One reviewer (`dforge:judge-opus`; the owner's rules prefer it to Fable for reviews) read the whole diff, and a second one judged. No Blocker or High.

- **F1, Medium, fixed in 0cdedaf:** when the system refused the thread of a stream's sender, a paired client's ordinary StreamRequest ended the whole agent. Reproduced on the published agent with a cap on its threads. Now the client gets StreamEnd with reason `failed`, the host logs `sender failed <exception>`, and the next stream is served. No unit test covers it: a refused thread needs a limit from outside the process.
- The judge confirmed both fixes. Refuted: none.

**Low, listed and not fixed:**

- `docs/dforge/specs/2026-11-25-ci-pushed-branches-design.md:131`: the step list lacks the step that prepares a GitHub-hosted runner, line 150 gives only the 20 GB minimum, line 161 names only ghr for a missing package, and lines 98 and 206 still say that the pool needs three runners.
- `docs/dforge/specs/2026-12-06-media-transport-design.md:62`: no spec gives end reason 6 (`failed`); only `docs/architecture.md` does.

## Not in scope, noticed

- `docs/architecture.md:944` says that the acceptance jobs have not been measured on GitHub's machines. They are now: `acceptance-repo` 41 and 50 min of its 105, `acceptance-fixtures` 18 and 16 min of its 60. All of `acceptance-repo`'s times are of failed runs, so the limits stay.
- `doment connect` exits 0 when the host ends a stream as `failed` with no frame sent. That is the documented rule, but only `--report` shows the reason.
- `media-transport` a27 prints its frame count only when it fails, so passing runs give no numbers for a floor.

## Next

1. **Recommended:** Push the two fixes and start a full run — no CI run holds them yet, and `check` needs ghr to serve the repository first · `git push origin dforge/2026-12-22-0421-push-and-faults && gh workflow run ci.yml --ref dforge/2026-12-22-0421-push-and-faults`
2. Read that run and settle asked 1 and 3 — the plan stays open until then · `Continue docs/dforge/work/2026-12-22-0421-push-and-faults/plan.md`
3. Plan the pacer change — the design's part 2, expected to help the frames that a loaded machine drops · `Plan docs/dforge/work/2026-12-22-0334-m1-m2-follow-ups/design.md part 2 with dforge:planning.`
