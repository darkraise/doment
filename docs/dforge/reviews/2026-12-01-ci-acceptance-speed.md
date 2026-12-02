# Review record: 2026-12-01-ci-acceptance-speed

Plan: docs/dforge/plans/2026-12-01-ci-acceptance-speed.md
Retained: 2026-12-03

Review depth: standard (spec,task-risk:1)
Acceptance QA: complete — 13 pass, 2 fail, 0 flaky, 1 cannot-test, 1 demo
final review lens security — 0 Critical, 1 Important, 0 Minor; fixed 1, rejected 0
final review lens silent-failures — 0 Critical, 1 Important, 0 Minor; fixed 1, rejected 0
final review lens test-quality — 0 Critical, 3 Important, 0 Minor; fixed 2, rejected 1
final review lens code-quality — 0 Critical, 2 Important, 0 Minor; fixed 2, rejected 0; parts lang-bash=0,lang-csharp=0,docs-comments=2
Test ratio: 1710 test / 209 code lines (8d4658c..3314717)
Final review: clean (commits 8d4658c..3314717)

## Amendments

## A1 — Task 2
Reason: spec A3 requires the modules export in every `ci.sh` mode, and nothing tests the two new acceptance modes.
Cost if wrong: one redundant assertion in `t_A26`.
### Old
````text
- Usage: no argument and `bogus` print the Contracts usage line and exit 2.
````
### New
````text
- Usage: no argument and `bogus` print the Contracts usage line and exit 2.
- Extend `t_A26` (Task 1): add stand-ins of `tests/build/run.sh` and `tests/build/architecture-decisions.acceptance.sh` to its dedicated tree, each printing `modules=${DOMENT_CHECK_TEST_MODULES-unset}`, and assert `modules=1` from `build/ci.sh acceptance-repo` and from `build/ci.sh acceptance-fixtures`, both with `DOMENT_CI_SCOPE=full` (spec A3: every mode).
````

## A2 — Task 3
Reason: the Contracts and spec §3.1 size the record limit from a measurement, and no step before Task 6 does this.
Cost if wrong: the record limit is a few minutes above what is needed.
### Old
````text
1. `tests/build/lib/records.sh` with the four functions of Contracts. Find marked processes by scanning `/proc/<pid>/environ` for `DOMENT_RECORD_MARK=<mark>` (the pattern suite 2's `qa_procs` uses); write `.left` before killing; kill with TERM, then KILL after 5 s.
````
### New
````text
1. `tests/build/lib/records.sh` with the four functions of Contracts. Find marked processes by scanning `/proc/<pid>/environ` for `DOMENT_RECORD_MARK=<mark>` (the pattern suite 2's `qa_procs` uses); write `.left` before killing; kill with TERM, then KILL after 5 s. Set the `RECORDS_LIMIT` default (spec §3.1) to the larger of 2400 and 1.5 times the sum of the build, portable, aot and test step durations of the slowest job in Task 1's probe run, rounded up to the next 60 s. Take the durations from bench register row 36, or, if row 36 lacks them, from the line timestamps of the probe run's logs (`gh run view <id> --log`, with the run id from row 36). Write the figure and its run id in a comment above the default.
````

## A3 — Task 1
Reason: the probe's `check` entry keeps a 30-minute timeout against a serial job estimated at 34 minutes, and A2 needs the four step durations.
Cost if wrong: the throwaway probe branch carries a longer timeout and row 36 carries extra figures.
### Old
````text
1. Create branch `probe/serial-tests` from that commit. On it only: cherry-pick `dce1414` (the throttling probe of `check.sh`/`ci.sh` from branch `probe/cpu-throttling`; resolve its `step_test` hunk to keep the new variable, and add `nproc` to its record so each host's core count is logged, spec §3.9), and change the workflow matrix to `[check, check-2, check-3]`, each running `bash build/ci.sh check` (map the run step), so three 3-CPU jobs run at once and each test step is measured three times. Push it.
2. Wait for the run (`gh run list --branch probe/serial-tests`, then `gh run view <id> --json jobs`). From each job log read: line 4 (`Machine name`), the `== probe` records (`nr_periods`, `nr_throttled` before and after each test step), each `check.sh test` step's duration, and every `failed Doment.` line.
3. Ask the owner nothing; record in bench register row 36's note: the run id, each job's host, each test step's duration and `nr_throttled / nr_periods`, and the failing tests if any.
````
### New
````text
1. Create branch `probe/serial-tests` from that commit. On it only: cherry-pick `dce1414` (the throttling probe of `check.sh`/`ci.sh` from branch `probe/cpu-throttling`; resolve its `step_test` hunk to keep the new variable, and add `nproc` to its record so each host's core count is logged, spec §3.9), change the workflow matrix to `[check, check-2, check-3]`, each running `bash build/ci.sh check` (map the run step), so three 3-CPU jobs run at once and each test step is measured three times, and set `timeout-minutes: 60` for every entry (the current expression gives `check` 30 minutes, below the serial job's estimated 34, spec §3.7). Push it.
2. Wait for the run (`gh run list --branch probe/serial-tests`, then `gh run view <id> --json jobs`). From each job log read: line 4 (`Machine name`), the `== probe` records (`nr_periods`, `nr_throttled` before and after each test step), the duration of each `check.sh` step (build, portable, aot and test, from the log's line timestamps), and every `failed Doment.` line.
3. Ask the owner nothing; record in bench register row 36's note: the run id, each job's host, each job's build, portable, aot and test step durations and their sum, each test step's `nr_throttled / nr_periods`, and the failing tests if any.
````

## A4 — Task 4
Reason: as written, Step 4's call-log expectation cannot hold, because stand-in copies of `check.sh` log too and the real tree has three bare runs.
Cost if wrong: one extra field on each call-log line.
### Old
````text
0. `build/check.sh`: implement `DOMENT_CHECK_CALL_LOG` (Contracts).
1. Every reader below calls `full_check_record "$REPO_ROOT"` then `record_ok "$(records_path)"` first, so a filtered run of one case still finds its record. Suite 1: source `tests/build/lib/records.sh`; set `RECORDS_DIR` to the suite's temporary directory before the first case. `t_A4`: `full_check_record "$REPO_ROOT"`, then `record_ok`, read `check: aot ok` and the warning check's verdict from the record; keep the binary checks. `t_A7`: read the 28 `check: portable <project> <rid>` lines and `check: portable ok` from the record. `t_A17`: read `check: test ok` and the `check: dotnet` line from the record; keep its probe build. `t_A18` "every step": the record's step lines; "build and test": the stand-in of Step 1; failed-build and unknown-step cases unchanged. `t_A19` "after build and test": `record_left` must succeed and print nothing; timeout and SIGTERM cases unchanged.
2. Suite 2: source `tests/build/lib/records.sh` and set `RECORDS_DIR=$OUTSIDE` before the first case; `full_check` calls `full_check_record` and reads the record; `t_A17` reads `check: test ok` and the four summary lines from the record instead of `check.sh test`; `t_A19`'s last case reads `record_left`, and the extra marked full run (`:689-698`) goes; remove `t_A25`; header line 2 drops A25.
3. `network-test-bench.acceptance.sh`: source the helper, set `RECORDS_DIR=$OUTSIDE`, replace the `run ... bash build/check.sh` at line 64 with `full_check_record "$REPO_ROOT"`, set `CHECK_LOG=$(records_path)`, and load `OUT` (the record without its last line) and `RC` (its `exit=` value) from the record before the assertions at lines 67-77, so the record it hands suite 2's `^A19$` has its `.left` file.
4. `tests/build/fixtures/aot-ok/`: a solution with one console project (`PublishAot=true`, `AssemblyName` and `VersionPrefix` set, prints `<name> <version>` for `--version`) that passes the analyzers the stand-in trees enable.

- [ ] **Step 4: Run test to verify it passes**

Run: `rm -f artifacts/calls.log; DOMENT_CHECK_CALL_LOG=$PWD/artifacts/calls.log DOMENT_CI_SCOPE=full bash build/ci.sh acceptance-repo > artifacts/task4.log 2>&1; grep -E '^ci: suite .*exit=|^records: made' artifacts/task4.log; sort artifacts/calls.log | uniq -c`
Expected: every `exit=0`; exactly one `records: made` line; the call log holds exactly one bare `check.sh` line from the real tree and no `check.sh test`, `check.sh aot`, `check.sh portable` or `check.sh build test` line (spec A8).
````
### New
````text
0. `build/check.sh`: implement `DOMENT_CHECK_CALL_LOG` (Contracts), except that each line starts with the tree root and a space: `<ROOT> check.sh <its arguments>` (`<ROOT> check.sh` for no arguments), `ROOT` being the script's own resolved root, so a stand-in copy's lines are told apart from the real tree's. This line format replaces the Contracts' `check.sh <its arguments>`.
1. Every reader below calls `full_check_record "$REPO_ROOT"` then `record_ok "$(records_path)"` first, so a filtered run of one case still finds its record. Suite 1: source `tests/build/lib/records.sh`; set `RECORDS_DIR` to the suite's temporary directory before the first case. `t_A4`: `full_check_record "$REPO_ROOT"`, then `record_ok`, read `check: aot ok` and the warning check's verdict from the record; keep the binary checks. `t_A7`: read the 28 `check: portable <project> <rid>` lines and `check: portable ok` from the record. `t_A17`: read `check: test ok` and the `check: dotnet` line from the record; keep its probe build. `t_A18` "every step": the record's step lines; "build and test": the stand-in of Step 1; failed-build and unknown-step cases unchanged. `t_A19` "after build and test": `record_left` must succeed and print nothing; timeout and SIGTERM cases unchanged.
2. Suite 2: source `tests/build/lib/records.sh` and set `RECORDS_DIR=$OUTSIDE` before the first case; `full_check` calls `full_check_record` and reads the record; `t_A17` reads `check: test ok` and the four summary lines from the record instead of `check.sh test`; `t_A19`'s last case reads `record_left`, and the extra marked full run (`:689-698`) goes; remove `t_A25`; header line 2 drops A25.
3. `network-test-bench.acceptance.sh`: source the helper, set `RECORDS_DIR=$OUTSIDE`, replace the `run ... bash build/check.sh` at line 64 with `full_check_record "$REPO_ROOT"`, set `CHECK_LOG=$(records_path)`, and load `OUT` (the record without its last line) and `RC` (its `exit=` value) from the record before the assertions at lines 67-77, so the record it hands suite 2's `^A19$` has its `.left` file.
4. `tests/build/fixtures/aot-ok/`: a solution with one console project (`PublishAot=true`, `AssemblyName` and `VersionPrefix` set, prints `<name> <version>` for `--version`) that passes the analyzers the stand-in trees enable.

- [ ] **Step 4: Run test to verify it passes**

Run: `mkdir -p artifacts; rm -f artifacts/calls.log; DOMENT_CHECK_CALL_LOG=$PWD/artifacts/calls.log DOMENT_CI_SCOPE=full bash build/ci.sh acceptance-repo > artifacts/task4.log 2>&1; grep -E '^ci: suite .*exit=|^records: made' artifacts/task4.log; awk -v r="$(pwd -P)" '$1 == r' artifacts/calls.log | sort | uniq -c`
Expected: every `exit=0`; exactly one `records: made` line; among the real tree's call-log lines (first field the repository root; stand-in copies carry their own root and are ignored), exactly three are a bare `check.sh`: the record, suite 1's A18 "failed build" and suite 2's A18 "absent framework" (the last two set a missing framework path and stop at the build step). Every other real-tree line is `check.sh build` (suite 1's A19 timeout and SIGTERM cases, `ci-pushed-branches` A25), and there is no `check.sh test`, `check.sh aot`, `check.sh portable` or `check.sh build test` line (spec A8).
````

## A5 — Task 6
Reason: Step 3's register edits (CI register row 16 and a new row) are never committed, and the CI register was already dirty at the start of the run.
Cost if wrong: a register note is left for the finishing step.
### Old
````text
- [ ] **Step 5: Commit**

```bash
git add .github/workflows/ci.yml docs/architecture.md docs/dforge/gates.md docs/dforge/registers/2026-11-27-network-test-bench.md tests/build/lib/records.sh
git commit -m "chore(ci): set timeouts from measured runs"
```
````
### New
````text
- [ ] **Step 5: Commit**

If Step 3's time bar fired, it changed a register beside the bench register (`git status --short docs/dforge/registers/` names it; row 16 lives in `docs/dforge/registers/2026-11-25-ci-pushed-branches.md`). That file already had uncommitted changes when the run started, so run `git diff -- <that file>` first. If every changed line is Step 3's, append the file to the `git add` below. Otherwise commit without it and record in the ledger that Step 3's register lines are uncommitted beside changes this plan did not make.

```bash
git add .github/workflows/ci.yml docs/architecture.md docs/dforge/gates.md docs/dforge/registers/2026-11-27-network-test-bench.md tests/build/lib/records.sh
git commit -m "chore(ci): set timeouts from measured runs"
```
````

## A6 — Header
Reason: spec decision 13 (owner, 2026-12-01) took the timing-bound tests off the gate after three probes failed them; the stop rule now covers only tests outside the list.
Cost if wrong: an unlisted timing failure is read as a regression and stops the run.
### Old
````text
- If the serial probe (Task 1) still fails a timing-bound test: stop the run, record the failing tests and throttling numbers in bench register row 36, and return to the owner (spec §3.10 item 1).
````
### New
````text
- If a one-module `check.sh test` step on ghr fails a test not in `build/timing-tests.txt`: stop the run, record the failing tests and throttling numbers in bench register row 36, and return to the owner (spec §3.10 item 1, amended by decision 13). A failure in the reported timing step is recorded in row 36 and does not stop the run.
````

## A7 — Header
Reason: spec §3.12 adds a variable, a list file, a `ci.sh` mode and a workflow step that Tasks 1-3 and 6 share.
Cost if wrong: none beyond the spec's own design.
### Old
````text
- **`build/ci.sh` exports `DOMENT_CHECK_TEST_MODULES=1`** for every mode.
````
### New
````text
- **`build/ci.sh` exports `DOMENT_CHECK_TEST_MODULES=1`** for every mode.
- **`build/timing-tests.txt`:** one fully qualified test method name per line; `#` lines and blank lines are not entries. Initial entries: the six names of spec §3.12.
- **`DOMENT_CHECK_TIMING_TESTS`** (read by `build/check.sh`): `run`, `skip` or `only`; unset or empty means `run`. `run`: no test filter. `skip`: one `--filter-not-method <name>` per entry on the test step. `only`: one `--filter-method <name>` per entry plus `--ignore-exit-code 8`. Before any step: another value exits 2 with `check: DOMENT_CHECK_TIMING_TESTS must be run, skip or only, got '<value>'` (stderr); `skip` or `only` with the list missing or holding no entry exits 2 with `check: build/timing-tests.txt lists no test` (stderr).
- **`build/ci.sh` exports `DOMENT_CHECK_TIMING_TESTS=skip`** for every mode.
- **`build/ci.sh timing`** prints `ci: timing host=<hostname> nproc=<n> cpu.max=<v> clocksource=<v> governor=<v>` and `ci: timing timer 1000 waits of 1 ms, overshoot p50 <n> us, p99 <n> us, max <n> us`, runs `DOMENT_CHECK_TIMING_TESTS=only bash build/check.sh test`, then prints `ci: timing steal=<v> cpu.pressure some=<v> full=<v>` and `ci: timing tests exit=<n>`; when `n` is not 0 also `::warning::timing-bound tests failed on <host>; not gating (bench register row 36)`; exits `n`. A reading the host does not expose prints `unknown`. Tools: bash, sort and awk only.
- **Workflow timing step:** after the run step, `name: Timing-bound tests (reported, not gating)`, `if: ${{ !cancelled() && matrix.suite == 'check' }}`, `continue-on-error: true`, `timeout-minutes: 20`, `run: bash build/ci.sh timing`.
````

## A8 — Header
Reason: Task 1 adds the `timing` mode before Task 2 adds the acceptance modes.
Cost if wrong: one usage pin to update.
### Old
````text
- **`build/ci.sh` modes:** `verify`, `check`, `acceptance`, `acceptance-repo`, `acceptance-fixtures`. Usage line: `usage: build/ci.sh verify|check|acceptance|acceptance-repo|acceptance-fixtures`, exit 2.
````
### New
````text
- **`build/ci.sh` modes:** `verify`, `check`, `timing`, `acceptance`, `acceptance-repo`, `acceptance-fixtures`. Usage line: `usage: build/ci.sh verify|check|timing|acceptance|acceptance-repo|acceptance-fixtures`, exit 2 (after Task 1 and before Task 2: `usage: build/ci.sh verify|check|timing|acceptance`).
````

## A9 — Task 1
Reason: spec decision 13 and §3.12 put the timing split in Task 1, the task that owns the 3-CPU fit.
Cost if wrong: Task 1 grows by one commit.
### Old
````text
- Modify: `build/ci.sh` (top-level exports before `case $1 in`)
- Test: `tests/build/repository-build.acceptance.sh` (new case `t_A29`, registered in its `TESTS` list)
- Test: `tests/build/ci-pushed-branches.acceptance.sh` (new case `t_A26` with its own stand-in `check.sh`)
````
### New
````text
- Modify: `build/ci.sh` (top-level exports before `case $1 in`; usage line; new `timing` mode)
- Create: `build/timing-tests.txt`
- Modify: `.github/workflows/ci.yml` (new timing step after the run step)
- Test: `tests/build/repository-build.acceptance.sh` (new cases `t_A29` and `t_A30`, registered in its `TESTS` list)
- Test: `tests/build/ci-pushed-branches.acceptance.sh` (new cases `t_A26` and `t_A32`, each with its own stand-in `check.sh`; its usage and workflow pins)
````

## A10 — Task 1
Reason: the stop rule fired three times (runs 46577589287, 46589978326, 46606782489) and the owner ruled (spec decision 13); in those nine jobs only listed tests failed.
Cost if wrong: an unlisted test that only fails under load passes this step unnoticed until Task 6's runs.
### Old
````text
5. **Stop rule:** if any timing-bound test failed in a `check.sh test` step run with 1 module: `scripts/auto-run stop --reason "serial test modules still miss timing bounds on ghr (run <id>)"` and end as auto-run Stopping says. Otherwise continue.
````
### New
````text
5. **Stop rule** (amended by spec decision 13): it fired on run 46577589287 and again on 46589978326 and 46606782489, and the owner ruled; those three runs are this step's evidence: every test outside `build/timing-tests.txt` passed in all nine one-module test steps. Continue. From here on, a failure of an unlisted test in a one-module test step on ghr stops the run: `scripts/auto-run stop --reason "a test outside build/timing-tests.txt failed on ghr (run <id>)"`.
````

## A11 — Task 1
Reason: Step 5 now spans three probe runs; naming the longest step pins the figure.
Cost if wrong: the limit is a minute or two longer than the 3-CPU runs need.
### Old
````text
Set `step_test`'s `call` limit to at least 1.5 times the longest serial test step measured in Step 5, rounded up to the next 60 s (keep 1200 if that is already enough). Record the figure and its source run in the comment above the call.
````
### New
````text
Set `step_test`'s `call` limit to at least 1.5 times the longest serial test step measured in Step 5's three probe runs, rounded up to the next 60 s (keep 1200 if that is already enough): the longest is 961 s (run 46606782489, job 142501472792), so 1500 s. Record the figure and its source run in the comment above the call.
````

## A12 — Task 1
Reason: spec §3.12 (decision 13) adds the timing split; it belongs with the serial-modules fix because Tasks 2-6 assume a gating test step that passes on ghr.
Cost if wrong: one more commit in Task 1.
### Old
````text
```bash
git add build/check.sh docs/dforge/registers/2026-11-27-network-test-bench.md
git commit -m "fix(ci): size the test step for serial modules"
```
````
### New
````text
```bash
git add build/check.sh docs/dforge/registers/2026-11-27-network-test-bench.md
git commit -m "fix(ci): size the test step for serial modules"
```

- [ ] **Step 8: Write the failing tests for the timing split (spec §3.12, A15-A17)**

- `tests/build/repository-build.acceptance.sh::t_A30` (integration): on a stand-in tree and stub `dotnet` as in `t_A29`, with the case's own `build/timing-tests.txt` holding a `#` line, a blank line, `A.B.c` and `D.E.f`: with `DOMENT_CHECK_TIMING_TESTS` unset (via `env -u`), empty and `run`, the stub's `test` call holds no `--filter`; with `skip`, it holds `--filter-not-method A.B.c --filter-not-method D.E.f` and no `--filter-method`; with `only`, `--filter-method A.B.c --filter-method D.E.f` and `--ignore-exit-code 8`; with `bogus`, exit 2, the Contracts message and no stub call; with `skip` and a list of only `#` lines, and with `only` and no list file, exit 2, `check: build/timing-tests.txt lists no test` and no stub call. A last case checks the real list: every entry of the repository's `build/timing-tests.txt` names a method declared as `void <method>(` in a file under `tests/<assembly>/`, where `<assembly>` is the entry's first three dot-separated parts. Fails today because `check.sh` ignores the variable and the list does not exist.
- `tests/build/ci-pushed-branches.acceptance.sh::t_A32` (integration, `DESC[A32]="timing mode, the skip export and the timing step"`): a dedicated stand-in tree (in the pattern of `t_A26`) whose stand-in `build/check.sh` prints `timing=${DOMENT_CHECK_TIMING_TESTS-unset} args=$*` and exits with `$STUB_RC` (default 0), with `sort` and `awk` linked in: `build/ci.sh check` prints `timing=skip`; `build/ci.sh timing` prints, in order, a line matching `^ci: timing host=[^ ]+ nproc=[0-9]+ cpu\.max=.+ clocksource=[^ ]+ governor=[^ ]+$`, one matching `^ci: timing timer 1000 waits of 1 ms, overshoot p50 -?[0-9]+ us, p99 -?[0-9]+ us, max -?[0-9]+ us$`, `timing=only args=test`, one matching `^ci: timing steal=[^ ]+ cpu\.pressure some=[^ ]+ full=[^ ]+$` and `ci: timing tests exit=0`, and exits 0; with `STUB_RC=1` it prints `ci: timing tests exit=1` and `::warning::timing-bound tests failed on <hostname>; not gating (bench register row 36)` and exits 1. The real workflow's step named `Timing-bound tests (reported, not gating)` holds the Contracts `if:`, `continue-on-error: true`, `timeout-minutes: 20` and `run: bash build/ci.sh timing`. Fails today: no `timing` mode, no export, no step.
- Update the suite's usage pin to the Contracts line for after Task 1.

- [ ] **Step 9: Run tests to verify they fail**

Run: `bash tests/build/repository-build.acceptance.sh '^A30:' ; bash tests/build/ci-pushed-branches.acceptance.sh '^A32$'`
Expected: A30 FAIL (no filter passed for `skip`; no exit 2 for `bogus`); A32 FAIL (unknown mode `timing`).

- [ ] **Step 10: Implement**

1. `build/timing-tests.txt`: a `#` header naming spec §3.12, bench register row 36 and the rule for joining and leaving the list, then the six names of spec §3.12.
2. `build/check.sh`: validate `DOMENT_CHECK_TIMING_TESTS` and the list beside the `DOMENT_CHECK_TEST_MODULES` check (Contracts); `step_test` appends the filters to the `dotnet test` call.
3. `build/ci.sh`: `export DOMENT_CHECK_TIMING_TESTS=skip` beside the modules export; a `timing` mode per the Contracts, reading the runner cgroup from `/proc/self/cgroup`; the usage line for after Task 1.
4. `.github/workflows/ci.yml`: the Contracts timing step after the run step.

- [ ] **Step 11: Run tests to verify they pass**

Run: `bash tests/build/repository-build.acceptance.sh '^A(29|30):' && bash tests/build/ci-pushed-branches.acceptance.sh`
Expected: PASS

Run (with `TMPDIR` under `artifacts/`): `DOMENT_CHECK_TIMING_TESTS=only bash build/check.sh test` then `DOMENT_CHECK_TIMING_TESTS=skip bash build/check.sh test`, then `dotnet build-server shutdown`
Expected: `total: 7` for `only`, `total: 729` for `skip`, both `check: test ok` (the counts of spec §3.12; if the solution's test count has changed since, the two totals add up to the unfiltered total).

- [ ] **Step 12: Commit**

```bash
git add build/timing-tests.txt build/check.sh build/ci.sh .github/workflows/ci.yml tests/build/repository-build.acceptance.sh tests/build/ci-pushed-branches.acceptance.sh
git commit -m "feat(ci): run timing-bound tests in their own step"
```
````

## A13 — Task 2
Reason: Task 1 adds a timing step to the workflow that the matrix change must keep (spec §3.12).
Cost if wrong: none.
### Old
````text
2. `.github/workflows/ci.yml`: matrix, run step and its `DOMENT_CI_SCOPE` env (Contracts); `timeout-minutes: ${{ matrix.suite == 'acceptance-repo' && 90 || 60 }}`. Keep the `check` entry's `DOMENT_CI_PIN_ON_MASTER` expression as is.
````
### New
````text
2. `.github/workflows/ci.yml`: matrix, run step and its `DOMENT_CI_SCOPE` env (Contracts); `timeout-minutes: ${{ matrix.suite == 'acceptance-repo' && 90 || 60 }}`. Keep the `check` entry's `DOMENT_CI_PIN_ON_MASTER` expression and Task 1's timing step as they are.
````

## A14 — Task 3
Reason: spec §3.12 adds `DOMENT_CHECK_TIMING_TESTS` to §3.6's isolated names.
Cost if wrong: none.
### Old
````text
- Extend the per-runner check `t_A16` (lines 373-380, which loops over `run.sh` and every `*.acceptance.sh`) so each file except the two repository-build suites unsets `DOMENT_CI_SCOPE`, `DOMENT_CHECK_TEST_MODULES` and `ACCEPT_CHECK_LOG`; fails today for all eleven files in the Modify list.
````
### New
````text
- Extend the per-runner check `t_A16` (lines 373-380, which loops over `run.sh` and every `*.acceptance.sh`) so each file except the two repository-build suites unsets `DOMENT_CI_SCOPE`, `DOMENT_CHECK_TEST_MODULES`, `DOMENT_CHECK_TIMING_TESTS` and `ACCEPT_CHECK_LOG`; fails today for all eleven files in the Modify list.
````

## A15 — Task 3
Reason: spec §3.12 adds `DOMENT_CHECK_TIMING_TESTS` to §3.6's isolated names.
Cost if wrong: none.
### Old
````text
2. Add the three names to the `unset` line of each file in the Modify list.
````
### New
````text
2. Add the four names to the `unset` line of each file in the Modify list.
````

## A16 — Task 5
Reason: spec A14 (amended) asks the documents to describe the reported timing step.
Cost if wrong: none.
### Old
````text
2. `docs/architecture.md` CI section and `docs/dforge/gates.md` gate 5's Why: three jobs, the scope rule, serial test modules on CI with the reason; leave the duration figures for Task 6.
````
### New
````text
2. `docs/architecture.md` CI section and `docs/dforge/gates.md` gate 5's Why: three jobs, the scope rule, serial test modules on CI with the reason, and the reported timing step with `build/timing-tests.txt` and why it does not gate (spec decision 13); leave the duration figures for Task 6.
````

## A17 — Task 6
Reason: spec A11 (amended) records each check job's timing step for decision 13's later step.
Cost if wrong: row 36 carries a few more lines.
### Old
````text
1. Bench register row 36's note: the three full run IDs, each job's host and duration, and each test step's duration; with `nr_throttled / nr_periods` where a probe recorded it.
````
### New
````text
1. Bench register row 36's note: the three full run IDs, each job's host and duration, and each test step's duration; with `nr_throttled / nr_periods` where a probe recorded it; and for each check job's timing step its outcome, failed tests, and its host and after blocks.
````

## A18 — Header
Reason: the timing split needs one new case in each build suite, numbered after the names already reserved.
Cost if wrong: none.
### Old
````text
- **Case names in `tests/build/ci-pushed-branches.acceptance.sh`:** its runner discovers only `t_A<n>` functions and `t_usage` (`:428`) and describes each in `DESC` (`:417`); new cases: `t_A26` (Task 1), `t_A27` (Task 2), `t_A28` to `t_A31` (Task 3), each with a `DESC` entry.
````
### New
````text
- **Case names in `tests/build/ci-pushed-branches.acceptance.sh`:** its runner discovers only `t_A<n>` functions and `t_usage` (`:428`) and describes each in `DESC` (`:417`); new cases: `t_A26` and `t_A32` (Task 1), `t_A27` (Task 2), `t_A28` to `t_A31` (Task 3), each with a `DESC` entry. `tests/build/repository-build.acceptance.sh` gains `t_A29` and `t_A30` (Task 1), each in its `TESTS` list.
````

## A19 — Task 6
Reason: spec A11 (amended by decision 13): the listed tests no longer gate; their timing step is recorded instead.
Cost if wrong: none.
### Old
````text
Push the run's branch (the branch `git branch --show-current` prints, never `master`; scope `quick`) and, while that run is in progress, start `gh workflow run ci.yml --ref <branch>` (scope `full`; its concurrency group differs, so neither cancels the other). For the quick run: every entry passes, `acceptance-fixtures` printed its two skip notices, and each job's duration (`completedAt - startedAt`) is under 40 minutes (A12). For the full run: every entry passes, including `a4`, `a5`, `DelaysWithinBounds` and `HarnessScenarioTests.Offset`, `run.sh` and `architecture-decisions.acceptance.sh` pass in the fresh workspace (a failure there is fixed in those scripts, committed, and the full run repeated), suite 2's A5 passes, and `acceptance-repo` takes under 60 minutes.
````
### New
````text
Push the run's branch (the branch `git branch --show-current` prints, never `master`; scope `quick`) and, while that run is in progress, start `gh workflow run ci.yml --ref <branch>` (scope `full`; its concurrency group differs, so neither cancels the other). For the quick run: every entry passes, `acceptance-fixtures` printed its two skip notices, and each job's duration (`completedAt - startedAt`) is under 40 minutes (A12). For the full run: every entry passes with the tests of `build/timing-tests.txt` left out of every gating test step, the check job's timing step ran and printed its host and after blocks, `run.sh` and `architecture-decisions.acceptance.sh` pass in the fresh workspace (a failure there is fixed in those scripts, committed, and the full run repeated), suite 2's A5 passes, and `acceptance-repo` takes under 60 minutes.
````

## A20 — Task 6
Reason: spec §3.10 item 1 (amended by decision 13): only unlisted tests stop the run.
Cost if wrong: none.
### Old
````text
Dispatch two more full runs, one after the other. Read each job's host (line 4 of its log). If no job has landed on a pool host by the third run, ask nothing: record it in row 36 and dispatch one more run while another is in progress. A failure of a timing-bound test in any of the three: record the failing tests and throttling numbers in bench register row 36, run `scripts/auto-run stop --reason "serial test modules still miss timing bounds on ghr (run <id>)"`, and end as auto-run Stopping says.
````
### New
````text
Dispatch two more full runs, one after the other. Read each job's host (line 4 of its log). If no job has landed on a pool host by the third run, ask nothing: record it in row 36 and dispatch one more run while another is in progress. A failure in any gating test step of the three of a test not in `build/timing-tests.txt`: record the failing tests and throttling numbers in bench register row 36, run `scripts/auto-run stop --reason "a test outside build/timing-tests.txt failed on ghr (run <id>)"`, and end as auto-run Stopping says. A failure in the timing step: record it (Step 4) and continue.
````

## A21 — Header
Reason: owner ruling 2026-12-02 (spec decision 14): the race fixes of bench register rows 37 and 38 change files under tests/Doment.Bench.Tests without loosening a bound or assertion.
Cost if wrong: a later task loosens a test under cover of the narrowed rule; the final review reads the diff of tests/Doment.*.
### Old
````text
- No file under `tests/Doment.*` changes: no test's timing bound or assertion is loosened to fit the quota (spec A13).
````
### New
````text
- No test's timing bound or assertion under `tests/Doment.*` is loosened to fit the quota; the only changes there are the race fixes of spec decision 14 (spec A13).
````
