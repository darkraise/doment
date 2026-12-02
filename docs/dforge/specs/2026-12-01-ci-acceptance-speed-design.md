# CI acceptance speed and the 3-CPU runner quota — design

**Execution strategy:** sequential — inline execution
**Depth:** standard — interface

Amends `docs/dforge/specs/2026-11-25-ci-pushed-branches-design.md` (the CI spec) and
`docs/dforge/specs/2026-11-24-repository-build-nativeaot-design.md` (the repository-build spec). Covers network test
bench register row 36 (timing tests fail on CI) and CI register row 16 (the ~2 h acceptance job).

## Decisions

1. **Throttling fix.** Asked, after the owner's cgroup reading showed ghr's per-runner quota (`cpu.max 300000 100000`):
   raise ghr's quota on the host, or fit the tests to 3 CPUs in the repository. Answer: **"Fit tests to 3 CPUs"**.
2. **Process.** Asked: full dforge flow, fast mode, or fast mode for the session. Answer: **"Full dforge flow
   (Recommended)"**.
3. **Coverage.** Asked what may change about which pushes run which acceptance cases. Answer: **"Full set on master
   and PRs only"**: branch pushes run a fast subset; master pushes and same-repository pull requests run everything.
4. **Scope.** Asked whether the 3-CPU fit and the shorter acceptance job are one spec or two. Answer: **"One spec for
   both (Recommended)"**.
5. **Branch pushes.** Asked what a push to a branch other than master runs. Answer: **"check + quick suites
   (Recommended)"**: the check job plus `ci-pushed-branches`, `gates-declared`, `walking-skeleton` and
   `measurement-harness`.
6. **Third job.** Asked whether case A25's scripts (`tests/build/run.sh`, `architecture-decisions.acceptance.sh`, about
   29 min) move to a third parallel job, which needs ghr to start three 3-CPU jobs at once. Answer: **"Add the third
   job (Recommended)"**. This replaces CI spec decision 6 (one job, two-entry matrix) with a three-entry matrix.
7. **Shared full run.** The owner's ruling of 2026-11-30 on CI register row 16 took up its proposal: "A18/A19 onto a
   stand-in solution, dedupe A17-A19/A2/A16 across the two repository-build suites, A25 only when build files change".
   This spec dedupes A17-A19 through one recorded full run (§3.5) and, beyond the row's list, suite 1's A4 and A7,
   which suite 2 already reads from a record (`tests/build/repository-build-nativeaot.acceptance.sh:194-276`). A25
   moves to the third job instead of a path filter (decision 6).
8. **Not taken:** deduping A2 and A16 across the two suites (Fable's O7). Suite 2 is the independent reading of the
   spec, "written from the spec text" (its line 2), and merging the two was not asked for. A shared gate record
   (Fable's O3, about 1.5 min) is left out as not worth a second variable; it returns with item 10 if the time bar is
   missed.
9. **This spec's own choice:** `workflow_dispatch` runs the full set. Decision 3 names only master pushes and pull
   requests; a dispatch is the only way to run the full set on a branch without opening a pull request, and it errs
   towards running more.
10. **Time bars.** Asked whether 60 minutes (full run's longest job) and 40 minutes (each branch-push job) are bars or
    targets, given an estimate of about 61. Answer: **"Hard bars + follow-up (Recommended)"**: measured per job; if
    the first green full run misses 60, batching `check.sh portable` comes in as a follow-up spec and the bar applies
    to that result (§3.10 item 4).
11. **Hosts.** Asked which hosts the 3-CPU fix must be proven on. Answer: **"Every host in the pool (Recommended)"**:
    A11 holds on every `doment-linux` host; the owner makes the pool start at least three jobs at once and gives each
    host's core count (§3.9).
12. **Pushes.** Asked whether the plan may push the probe branch, the work branch and the CI runs A11 and A12 need,
    dispatch workflow runs and delete the probe branches afterwards without asking each time. Answer: **"Yes, all of
    those (Recommended)"** — consented 2026-12-01. Master is pushed only at finishing.
13. **Timing-bound tests off the gate** (2026-12-01, after §3.10 item 1's stop rule fired). Three probes failed the
    same timing-bound tests with one test module at a time: three jobs sharing `primary` (run 46577589287), each job
    alone on its machine (46589978326), and each alone with a 5-CPU quota (46606782489, throttling 1.4-2.4%). Asked:
    measure the hosts' latency, take the timing-bound tests off the gating step, or rethink their bounds. Answer:
    **"take them off the gate now, with a host measurement beside them; rethink the bounds later on that data"**
    (§3.12). Bounds stay as they are (A13). Decision 1 stands: module parallelism stays at 1 on CI.
14. **Race fixes in the bench tests** (2026-12-02, after the stop rule fired on tests outside the list). The analysis in
    bench register row 36 found two defects that only show when jobs share a host: scenarios whose sender starts
    before its peers have bound (a7, a29, `RunTests.RepliesRepeat`; row 37) and fixed loopback ports in `ProbeTests`
    (row 38). Asked whether those test files may change in this plan. Answer: **"yes"**: A13 narrows to what it
    protects, no bound or assertion loosened. The job cap per host stays ghr's setting on the hosts (§3.9).

Finish: merge

Worktree: in-place

## 1. Evidence (checked 2026-11-30 to 2026-12-01)

- **Quota.** Every ghr runner unit has `cpu.max 300000 100000`; `system.slice` is unlimited (owner's reading during
  run 46482528133).
- **Throttling during tests.** Probe run 46554734351 (branch `probe/cpu-throttling`, both jobs on `primary`): every
  `check.sh test` step was throttled in 16-26% of its 100 ms periods (100-130 s throttled per ~6 min step), the timing
  tests failed in the check job and in every nested acceptance run, and no left-over process shared the cgroup
  (bench register row 36).
- **Local reproduction.** On dev-linux, `systemd-run --scope -p CPUQuota=300%` around the test step of a Release build:
  `--max-parallel-test-modules 3` failed `Doment.Bench.Tests.RunTests.DelaysWithinBounds` in 4 min 47 s;
  `--max-parallel-test-modules 1` passed all 736 tests in 12 min 11 s (one run each, 2026-12-01). Serial module times:
  Client 3:35, Bench 3:32, EndToEnd 3:18, Host 1:11, Worker 0:24, the rest under 10 s. Timing-bound failures on CI
  came from Client, Bench, EndToEnd, Host and Worker, so no subset of modules can run in parallel safely.
- **Where the acceptance job's 2 h go** (run 46392859691, Fable's analysis of the timestamps): repository-build suite
  52:52, repository-build-nativeaot suite 60:30, walking-skeleton 4:22, measurement-harness 2:30, the rest seconds.
  Twelve `build/check.sh` calls on the real solution take 64:58, case A25 of suite 2 takes 28:49, and the
  whole-solution test step runs six times in the job and seven times per push (once in `check`).

## 2. Goal and scope

- The test step fits a 3-CPU quota: every test outside `build/timing-tests.txt` passes on the ghr runners without
  changing any test's bound; the listed tests run in a reported step that does not gate (amended by decision 13).
- A master push or same-repository pull request runs every acceptance case, with its longest job under 60 minutes.
- A push to any other branch runs `check` and the quick suites, each job finishing within 40 minutes.
- The whole-solution test step runs at most twice per full push: once in `check`, once in the shared record.

Out of scope: ghr's quota and pool settings on the host (an owner step, §3.9); batching `check.sh portable` (Fable's
O4, item 10); moving real-tree cases into the check job (O5); path filters (O6).

## 3. Design

### 3.1 Test parallelism (`build/check.sh`)

The test step's `--max-parallel-test-modules` value comes from `DOMENT_CHECK_TEST_MODULES`: a whole number of at least
1, default 3; an empty value counts as unset, as for `DOMENT_CHECK_TIMEOUT` (`build/check.sh:41`). Any other value
fails with exit 2 and `check: DOMENT_CHECK_TEST_MODULES must be a whole number of at least 1, got '<value>'` before
any step runs. Local runs keep 3: the development host has no quota, and serial would add about 7 minutes to every
local test gate. The comment above the call records why CI uses 1.

`build/ci.sh` exports `DOMENT_CHECK_TEST_MODULES=1` for every mode, so the check job and every nested `check.sh` run in
the acceptance suites run modules one at a time.

The test step's limit (1200 s today) is set from the first CI measurement (item 1 of §3.10): at least 1.5 times the
serial test step's duration on a ghr runner. The record helper's outer limit (§3.5) is at least 1.5 times the sum of
the four steps' measured durations.

### 3.2 Scope of a run (`.github/workflows/ci.yml`, `build/ci.sh`)

The run step of every matrix entry gets `DOMENT_CI_SCOPE`: `full` for a push to master, a pull request, and
`workflow_dispatch`; `quick` for any other push. `build/ci.sh` reads it: unset or empty means `full`, so a local run
never skips anything; `full` and `quick` are the only other accepted values, anything else exits 2 with
`ci: DOMENT_CI_SCOPE must be full or quick, got '<value>'`.

### 3.3 Modes of `build/ci.sh`

- `verify` and `check`: unchanged apart from §3.1.
- `acceptance`: every acceptance script, whatever the scope, in this order:
  `repository-build.acceptance.sh`, `repository-build-nativeaot.acceptance.sh`, `run.sh`,
  `architecture-decisions.acceptance.sh`, `ci-pushed-branches.acceptance.sh`, `gates-declared.acceptance.sh`,
  `walking-skeleton.acceptance.sh`, `measurement-harness.acceptance.sh` (all under `tests/build/`). Gate 5's command
  and Green rule stay as they are.
- `acceptance-repo`: under `full`, the same list without `run.sh` and `architecture-decisions.acceptance.sh`; under
  `quick`, only `ci-pushed-branches`, `gates-declared`, `walking-skeleton` and `measurement-harness`.
- `acceptance-fixtures`: under `full`, `run.sh` then `architecture-decisions.acceptance.sh`; under `quick`, runs
  nothing and exits 0.

The suite lists live once in `build/ci.sh`, and the `acceptance` list is the two `full` lists together. Every
acceptance mode prints `ci: scope=<full|quick>` first and a `::notice::ci: <path> skipped: DOMENT_CI_SCOPE=quick` for
each script its scope leaves out, so a green branch push shows what it did not run. Each mode keeps today's contract:
each script runs even when an earlier one failed, each prints `ci: suite <path>` and `ci: suite <path> exit=<n>`, and
the mode fails when any script failed. `run.sh` and `architecture-decisions.acceptance.sh` run under
`timeout -k 30 2400`, the limit suite 2's A25 gave them (`repository-build-nativeaot.acceptance.sh:843-846`), so a hang
still prints an `exit=` line and the next script runs. Case A25 leaves `repository-build-nativeaot.acceptance.sh`.

### 3.4 Workflow

`strategy.matrix.suite: [check, acceptance-repo, acceptance-fixtures]`, so three parallel jobs shown by those names;
the run step is `bash build/ci.sh ${{ matrix.suite }}`. Starting `timeout-minutes`: 60 for `check`, 90 for
`acceptance-repo`, 60 for `acceptance-fixtures`; once the first green full run is measured, each is set to about
twice its measured duration, as CI spec §3.2 already says. Everything else in the job (checkouts, secret, setup,
`if:`, concurrency) is unchanged and shared by all three entries.

### 3.5 One recorded full run, shared by both repository-build suites

`build/ci.sh acceptance` and `acceptance-repo` under `full` create an empty temporary directory, export
`ACCEPT_CHECK_LOG=<dir>/check.log` (not yet present), and remove the directory on exit, so a record never outlives
the `ci.sh` call that made it.

The record contract, in a helper sourced by both suites, `tests/build/lib/records.sh` (its name does not end in
`.acceptance.sh`, so the CI suite's per-runner checks do not apply to it). It takes the tree root as an input, so it
can be tested on a stand-in tree.

- **Path.** Fixed before a suite's first case: `ACCEPT_CHECK_LOG` when set, else `<suite temporary dir>/check.log`.
  Every reader tests for the file, never a shell variable, because suite 1 runs each case in a subshell
  (`repository-build.acceptance.sh:709`).
- **Making it.** The first reader that finds no file runs `build/check.sh` with no step argument once on the tree,
  with a mark in its environment and under the outer limit of §3.1. It writes the output followed by `exit=<n>`, then,
  10 s after `check.sh` exits, writes `<record>.left` holding one `<pid> <command line>` line per marked process still
  alive, and kills them. It prints `records: made <path>` once, and on a failed run prints the record's
  `check: <step> failed` block once to the suite's output.
- **Reading it.** A record whose last line is not `exit=0` fails every case that reads it, each naming the record and
  its first failed step. A record with no `<record>.left` beside it fails A19's normal-run case, naming the missing
  file; it never reads as "nothing left".
- **Other writers.** `tests/build/network-test-bench.acceptance.sh:64-66` makes its record through the same helper, so
  the record it hands suite 2's A19 (`:161-162`) has its `.left` file.

Cases that read the record instead of calling `check.sh` on the real tree:

- Suite 1 (`repository-build.acceptance.sh`): A4 (the aot step's lines and the warning check's verdict; its binary
  checks stay), A7 (the portable lines), A17 (`check: test ok` and the runtime line; its probe stays), A18's "every
  step", and A19's "after build and test" (from `<record>.left`). A18's "build and test" step order moves to a new
  one-project stand-in tree whose project passes the aot step (the suite's two stand-ins fail it on purpose,
  `repository-build.acceptance.sh:299-301, 320-326`), run as `check.sh build aot`. A18's failed-build and unknown-step
  cases and A19's timeout and SIGTERM cases are unchanged.
- Suite 2 (`repository-build-nativeaot.acceptance.sh`): A4, A7 and A18 as now; A17 reads `check: test ok` and the
  summary from the record instead of running `check.sh test`; A19's last case reads `<record>.left`, and its extra
  marked full run goes. A25 is removed (§3.3).

Order: nothing publishes before the record run, because suite 1's A1 to A3 do not publish, so A4's warning check reads
the workspace's first NativeAOT publish on CI. In a warm local workspace the check is as weak as it is today.

### 3.6 Variable isolation

The suites that must not see the new variables add `DOMENT_CI_SCOPE`, `DOMENT_CHECK_TEST_MODULES` and
`ACCEPT_CHECK_LOG` to their `unset` lines: `ci-pushed-branches` (and its QA suite), `gates-declared`,
`walking-skeleton`, `measurement-harness` and `network-test-bench`. The two repository-build suites pass
`DOMENT_CHECK_TEST_MODULES` and `ACCEPT_CHECK_LOG` through to their real runs, and strip `DOMENT_CHECK_TEST_MODULES`
only in the case that checks the default of 3. The per-runner check of `ci-pushed-branches.acceptance.sh:373-380`
covers these names.

### 3.7 Expected durations (estimates from run 46392859691 and the local serial run)

The ghr test step ran 1.25 times the local one (6:00 against 4:47), so a serial test step on ghr is about 15 min.

- `check`: build 3:22 + portable 11:14 + aot 1:27 + test about 15 + gate 1:52 + setup about 1 = about 34 min.
- `acceptance-repo` under `full`: the record run (build about 1, warm after A2; portable about 11; aot about 3, the
  first publish; test about 15) about 30 min; suite 1's other cases about 10 min; suite 2's other cases about 10 min;
  the kept and stand-in check cases about 3 min; the quick suites about 7 min; setup about 1 min: about 61 min.
  Fable's reading is 53 to 60 min. The estimate sits at the 60-minute bar.
- `acceptance-fixtures` under `full`: about 30-32 min, unmeasured in a fresh workspace (§3.10 item 2).
- Under `quick`: `acceptance-repo` about 8 min; `check` about 34 min.

### 3.8 Tests and documents

- `tests/build/ci-pushed-branches.acceptance.sh`: the matrix, the run step, the three modes with their suite lists per
  scope and the `acceptance` list as their union, the scope and skip lines, `DOMENT_CI_SCOPE` per event and its
  validation, `DOMENT_CHECK_TEST_MODULES=1` exported by `ci.sh`, the `timeout` around the two fixture scripts, and the
  record contract (A8 to A10) by sourcing `tests/build/lib/records.sh` against a stand-in tree with stand-in
  `check.sh`, in the pattern of its `ci_setup` (lines 86-110). Its pins that change: stubs (77-80), suite list
  (122-139), usage line (270).
- `tests/build/repository-build.acceptance.sh` and `repository-build-nativeaot.acceptance.sh`: the record readers of
  §3.5, plus cases for `DOMENT_CHECK_TEST_MODULES` (default 3, value 1 reaches `dotnet test`, a bad value exits 2).
- QA suites, updated to the new names and lists although nothing runs them (CI register rows 14 and 15):
  `ci-pushed-branches.qa.acceptance.sh` (216, 263, 384, 456, 479, 721, 745, 764, 842) and
  `gates-declared.qa.acceptance.sh` (276-302). Their cases that read past runs from GitHub accept both the two-job and
  the three-job layout.
- `build/ci.sh` header and usage (lines 2, 9); `.github/workflows/ci.yml` (25, 27).
- `docs/architecture.md` CI section (690-691, 698, 738, 746-749, 765-769) and `docs/dforge/gates.md` (8-9, 58-59):
  three jobs, the scope rule, serial test modules on CI, and one measured duration for gate 5 where the two documents
  disagree today (about 58 against about 34 minutes).

### 3.9 Owner setup outside the repository

The `doment-linux` pool starts at least three jobs at once (six when a branch has an open same-repository pull
request), on hosts whose cores cover their quotas. The owner gives each host's core count (decision 11), recorded in
bench register row 36. If no run lands a job on a host by the third full run, a `workflow_dispatch` run while the
other hosts are busy, or the owner pausing them, puts one there.

### 3.10 Order of work and stop rules

1. **Serial probe first.** Before the acceptance restructuring, a branch run with §3.1 and §3.2's workflow changes and
   a throwaway third matrix entry, so three 3-CPU jobs run at once, records each host's core count, each test step's
   duration and its `nr_throttled / nr_periods`. If any timing-bound test still fails: stop, record the failing tests
   and the numbers in bench register row 36, and return to the owner; decision 1 is the owner's to reopen. (Amended
   by decision 13: the stop rule fired; from then on it applies to tests not in `build/timing-tests.txt`, and the
   three probe runs of decision 13 are its evidence: every test outside the list passed in all nine jobs.)
2. **Fresh-workspace fixtures.** The first three-job run shows whether `run.sh` and
   `architecture-decisions.acceptance.sh` pass in a fresh workspace; until now they ran only after suite 2's builds
   (the repository-build spec notes the gate "needs a warm package cache"). A failure there is fixed in the scripts
   before acceptance.
3. Suite 2's A5 reads `project.assets.json` after A2's build rather than after a publish; the first full run confirms
   it still passes.
4. If the first green full run's `acceptance-repo` job exceeds 60 minutes: batching `check.sh portable` (Fable's O4,
   about 6 to 8 minutes per full run, after a probe) and the shared gate record (O3) come into scope as a follow-up
   spec; the bar applies to that result.

### 3.11 Amended statements in other specs

- CI spec: decision 6; §3.1 ("four jobs in all", "at least two concurrent runners", lines 92-94); §3.2 (matrix, run
  step, timeouts); §3.3 (modes); §3.6 item 1 (pool size, line 190); A1 (three jobs; scope by event); A4 (the
  `acceptance` list of eight scripts); A13 (suite 2's A17 reads the record); A14, A17 and A20 ("both entries" and "both
  jobs" become "every entry").
- Repository-build spec: A4, A7 and A17 read "the aot / portable / test step of `build/check.sh`, shown from one
  recorded full run"; A18 (the two-step order on a stand-in); A19 ("after a normal run" read from the record); A25
  proven by `build/ci.sh`'s `ci: suite tests/build/run.sh exit=0` and
  `ci: suite tests/build/architecture-decisions.acceptance.sh exit=0` lines.

Each amended statement gets a trailing `(amended by docs/dforge/specs/2026-12-01-ci-acceptance-speed-design.md)`.

### 3.12 Timing-bound tests in a reported step (decision 13)

- **The list.** `build/timing-tests.txt` holds one fully qualified test method name per line; `#` lines and blank
  lines are ignored. A Theory's name covers all its cases. It starts with the tests that failed in a one-module
  `check.sh test` step on ghr in decision 13's probes, plus `RunTests.DelaysWithinBounds`, which asserts the same
  delay and p99-lateness bounds as `a4` and `a5`:
  `Doment.Bench.Tests.NetworkTestBenchAcceptance.a4_delay_and_jitter_bound_the_assigned_and_measured_delay`,
  `Doment.Bench.Tests.NetworkTestBenchAcceptance.a5_p99_lateness_over_two_thousand_delayed_packets_is_at_most_five_milliseconds`,
  `Doment.Bench.Tests.RunTests.DelaysWithinBounds`, `Doment.Bench.Tests.RunTests.RepliesRepeat`,
  `Doment.EndToEnd.Tests.HarnessScenarioTests.Offset` and
  `Doment.EndToEnd.Tests.MeasurementHarnessAcceptance.a3_the_offset_scenario_estimates_minus_1000_seconds_within_its_bound_and_receive_p50_is_near_zero`
  (7 of 736 test cases, counted with `--list-tests` on 2026-12-01). A test joins the list only with a ghr job log
  showing it failed on a time bound in a one-module test step, recorded in bench register row 36; it leaves the list
  when its bound is rethought (decision 13's later step). Added 2026-12-02 under that rule, on the four job logs of row 36:
  `Doment.Client.Tests.WalkingSkeletonAcceptance.a26_a_mid_stream_failure_ends_with_that_reason_and_the_client_ends`,
  whose capture-stalled case asserts 1.0 to 2.0 s from accept to end; the list works by method, so the Theory's four
  cases leave the gate together (11 of 736).
- **`DOMENT_CHECK_TIMING_TESTS`** (read by `build/check.sh`): `run` (default; empty counts as unset) runs every test;
  `skip` adds `--filter-not-method <name>` per list entry to the test step; `only` adds `--filter-method <name>` per
  entry and `--ignore-exit-code 8`, since a module with no matching test exits 8. Any other value exits 2 before any
  step with `check: DOMENT_CHECK_TIMING_TESTS must be run, skip or only, got '<value>'`; `skip` or `only` with a
  missing list or one with no name exits 2 with `check: build/timing-tests.txt lists no test`.
- **`build/ci.sh`** exports `DOMENT_CHECK_TIMING_TESTS=skip` for every mode, as it does `DOMENT_CHECK_TEST_MODULES=1`,
  so the check job and every nested `check.sh` run (records included) leave the listed tests out. A new mode,
  `timing`, prints a host block, runs `DOMENT_CHECK_TIMING_TESTS=only bash build/check.sh test`, prints an after block
  and `ci: timing tests exit=<n>`, prints `::warning::timing-bound tests failed on <host>; not gating (bench register
  row 36)` when `n` is not 0, and exits `n`.
- **Host block.** Before: `ci: timing host=<hostname> nproc=<n> cpu.max=<runner cgroup cpu.max> clocksource=<current
  clocksource> governor=<cpu0 scaling_governor, or unknown>` and a timer sample, `ci: timing timer 1000 waits of 1 ms,
  overshoot p50 <us> us, p99 <us> us, max <us> us` (bash `read -t 0.001` on a pipe that never has data; no tool
  beyond bash, sort and awk). After: `ci: timing steal=<delta of /proc/stat steal ticks> cpu.pressure some=<delta us>
  full=<delta us>` from the runner cgroup's `cpu.pressure` totals; a value the host does not expose prints `unknown`.
- **Workflow.** A step after the run step, `Timing-bound tests (reported, not gating)`, runs only for the `check`
  entry and only once the verify step (`id: verify`) has passed:
  `if: ${{ !cancelled() && matrix.suite == 'check' && steps.verify.outcome == 'success' }}`, `continue-on-error: true`,
  `timeout-minutes: 20`, run `bash build/ci.sh timing`. After a failed verify the deploy key may still be on disk, and
  no tree code runs then (amended at the final review). The mode gives `check.sh` a 1020 s limit
  (`DOMENT_CHECK_TIMEOUT`), under the step's 20 minutes, so a hung test still leaves time for the after block. Its
  failure shows on the step and as the warning, and the job stays green.
- **Variable isolation.** `DOMENT_CHECK_TIMING_TESTS` joins §3.6's names: unset by the same suites, passed through by
  the two repository-build suites.
- **Local runs** keep `run`: `build/check.sh` alone still runs every test, so gate 1 and the development host see the
  listed tests as before.

## Acceptance

A1. [test, high] `build/check.sh test` passes `--max-parallel-test-modules 3` when `DOMENT_CHECK_TEST_MODULES` is unset or empty and `--max-parallel-test-modules 1` when it is `1`.
A2. [test, neg, high] `build/check.sh` exits 2, printing `check: DOMENT_CHECK_TEST_MODULES must be a whole number of at least 1, got '<value>'`, before any step runs, for `0`, `-1` and `two`.
A3. [test, high] Every mode of `build/ci.sh` exports `DOMENT_CHECK_TEST_MODULES=1` to the `build/check.sh` and suite processes it starts (shown with stand-ins).
A4. [test, high] With `DOMENT_CI_SCOPE` unset, empty or `full`, `build/ci.sh acceptance-repo` runs the six suites of §3.3 and `build/ci.sh acceptance-fixtures` runs `run.sh` then `architecture-decisions.acceptance.sh`, each under `timeout -k 30 2400`; with `quick`, `acceptance-repo` runs only `ci-pushed-branches`, `gates-declared`, `walking-skeleton` and `measurement-harness`, `acceptance-fixtures` runs nothing and exits 0, and each mode prints `ci: scope=quick` and a `::notice::` naming each script it skipped.
A5. [test, high] `build/ci.sh acceptance` runs all eight scripts of §3.3 in that order under any `DOMENT_CI_SCOPE`, its list equals the `full` lists of `acceptance-repo` and `acceptance-fixtures` together, and every acceptance mode runs each script even when an earlier one failed, prints `ci: suite <path>` and `ci: suite <path> exit=<n>` for each, and fails when any failed.
A6. [test, neg, high] `build/ci.sh` exits 2 with `ci: DOMENT_CI_SCOPE must be full or quick, got '<value>'` for any other non-empty value, and no event other than a push to a branch other than master gets `quick`.
A7. [test, high] The workflow's matrix is `[check, acceptance-repo, acceptance-fixtures]`, its run step is `bash build/ci.sh ${{ matrix.suite }}`, and it sets `DOMENT_CI_SCOPE` to `full` for a push to master, a pull request and `workflow_dispatch`, and to `quick` for any other push.
A8. [test, high] With `ACCEPT_CHECK_LOG` naming an absent file, the two repository-build suites together make one `build/check.sh` run that reaches the test step, and the record helper prints `records: made <path>` once (shown on a stand-in tree with a stand-in `check.sh` that counts its calls).
A9. [test, high] With `ACCEPT_CHECK_LOG` unset, each repository-build suite records its own full run and checks every case it checked before, except suite 2's A25 and suite 1's real-tree "build and test" step order, which runs on the new stand-in tree as `check.sh build aot`.
A10. [test, neg, high] A record whose last line is not `exit=0` fails every case that reads it, naming the record and its first failed step; a record with no `<record>.left` fails A19's normal-run case naming the missing file; no record survives the `build/ci.sh` call that made it.
A11. [test, high] After this change, three consecutive `full` runs of `CI` pass every entry on the three-job layout, with jobs on every host of the `doment-linux` pool among them and at least one run while a second run of the workflow is in progress, with the tests of `build/timing-tests.txt` left out of every gating test step; each run's `acceptance-repo` job takes under 60 minutes by `gh run view <id> --json jobs`; the run IDs, job durations, each check job's timing step outcome with its failed tests, host block and after block are recorded in bench register row 36. (amended by decision 13)
A12. [test, high] A push of a branch other than master after this change passes every entry, and each job takes under 40 minutes by `gh run view <id> --json jobs`.
A13. [test, neg, high] No test's timing bound or assertion under `tests/Doment.*` is loosened to fit the quota; the only changes there are the race fixes of decision 14 (a start delay on three senders and free ports in `ProbeTests`). (amended by decision 14)
A14. [demo, high] `docs/architecture.md`'s CI section and gate 5's Why in `docs/dforge/gates.md` describe the three jobs, the scope rule, serial test modules on CI, the reported timing step and one measured duration with its run IDs, and each amended statement in the CI and repository-build specs carries its amendment note.
A15. [test, high] `build/check.sh test` passes no test filter when `DOMENT_CHECK_TIMING_TESTS` is unset, empty or `run`; one `--filter-not-method <name>` per list entry with `skip`; one `--filter-method <name>` per entry and `--ignore-exit-code 8` with `only`; `#` and blank lines of the list are not entries.
A16. [test, neg, high] `build/check.sh` exits 2 before any step with `check: DOMENT_CHECK_TIMING_TESTS must be run, skip or only, got '<value>'` for `bogus`, and with `check: build/timing-tests.txt lists no test` for `skip` or `only` when the list is missing or holds only comments.
A17. [test, high] Every mode of `build/ci.sh` exports `DOMENT_CHECK_TIMING_TESTS=skip`; `build/ci.sh timing` prints the host block, runs `check.sh test` with `only`, prints the after block and `ci: timing tests exit=<n>`, warns when `n` is not 0 and exits `n` (shown with stand-ins); the workflow's timing step runs only for `check` and only after the verify step passed, with `continue-on-error: true` and `timeout-minutes: 20`. (amended at the final review)

## Riskiest assumption

That running test modules one at a time keeps the timing-bound tests inside their bounds under ghr's 3-CPU quota on
the CI runners, with three such jobs on a host at once. Evidence: on dev-linux under `CPUQuota=300%`, one module at a
time passed all 736 tests and three at a time failed one (2026-12-01, one run each, §1); not yet seen on a ghr runner
— the plan's first task verifies it (§3.10 item 1) and stops on a failure. It failed for the tests now in
`build/timing-tests.txt` and held for every other test (decision 13). A second assumption, that `run.sh` and
`architecture-decisions.acceptance.sh` pass in a fresh workspace, is checked by the first three-job run (§3.10 item 2).

## Review rulings

- Decisions 1 to 7 honoured; §3.5's shared record recorded as decision 7 from row 16's ruling; `workflow_dispatch` running `full` marked as the spec's own choice (decision 9).
- An empty value of either new variable counts as unset; A2 no longer lists an empty value.
- The four new variables are unset by the suites that must not see them, and the CI suite's per-runner check covers them (§3.6).
- The record contract is written down: fixed path, file tests, `.left` format and kill, failed and missing-`.left` outcomes, one `records: made` line, network-test-bench's record through the same helper (§3.5).
- A8 to A10 are tested in `ci-pushed-branches.acceptance.sh` on a stand-in tree; A8 is reworded to one record run reaching the test step.
- A11 needs three consecutive green `full` runs on the three-job layout, one while another run is in progress, with throttling ratios recorded in row 36.
- If the serial probe fails, the work stops and returns to the owner (§3.10 item 1).
- The test-step and record limits come from the probe's measurements with 1.5 times margin, not from the local run (§3.1).
- A18's step-order case moves to a new stand-in tree that passes the aot step.
- Final review: the timing step also requires the verify step to have passed, since `!cancelled()` alone ran tree code after a failed key check, and the timing mode caps `check.sh` at 1020 s so a hang ends inside the step's 20 minutes (§3.12, A17).
- §3.11 adds CI spec §3.1, §3.6 item 1 and A13, and repository-build spec A18 and A19; repository-build A20 stays as it is, since the gate record was dropped.

## Critic findings

- [High, answered] A8 to A10 could not be checked and A8 was false: answered by the record contract and the stand-in tests (§3.5, §3.8, A8 reworded).
- [High, answered] A11 accepted an intermittent fix on one run on one host: answered by three consecutive runs (A11); which hosts is asked at the spec review.
- [Medium, fixed] The record helper was under-specified for suite 1's subshells and network-test-bench's record (§3.5).
- [Medium, fixed] The new variables leaked into suites that assume them unset (§3.6).
- [Medium, fixed] The 50-minute estimate had no breakdown: now itemised at about 61 minutes, with a stop rule (§3.7, §3.10 item 4).
- [Medium, fixed] The 1.6 margin came from the development host (§3.1).
- [Medium, fixed] The probe had no stop rule and less load than the final layout (§3.10 item 1).
- [Medium, fixed] The fixture scripts never ran in a fresh workspace and lost their 2400 s limit (§3.3, §3.10 item 2).
- [Medium, fixed] Files pinning the old names were not listed (§3.8).
- [Medium, fixed] The amended-statement list was incomplete and the pool size unstated (§3.9, §3.11).
- [Medium, fixed] A12 measured run wall-clock with no named evidence (A11, A12 by `gh run view`).
- [Nit, fixed] The trim-warning sentence named the wrong reader (§3.5 Order).
- [Nit, fixed] The gate record was dropped (decision 8).
- [Nit, fixed] One place for the suite lists, the scope line and skip notices (§3.3, A4, A5).
- [Nit, fixed] Suite 2's A5 after a build rather than a publish is checked on the first full run (§3.10 item 3).
- [Nit, fixed] Why local keeps 3 modules (§3.1).
- [Nit, noted] `build/ci.sh:113` says the stand-in trees have no `sed` while `ci-pushed-branches.acceptance.sh:97` links it; the gate 5 duration disagreement is resolved by A14.
