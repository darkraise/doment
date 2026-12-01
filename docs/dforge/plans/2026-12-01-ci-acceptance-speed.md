# CI acceptance speed and the 3-CPU quota Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: dforge:executing-plans. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Timing-bound tests pass under ghr's 3-CPU runner quota by running test modules one at a time on CI, and the acceptance work moves into three jobs with a quick scope for branch pushes and one shared full `check.sh` record, so a full run's longest job takes under 60 minutes.

**Architecture:** `build/check.sh` takes its module parallelism from `DOMENT_CHECK_TEST_MODULES`, which `build/ci.sh` sets to 1. `build/ci.sh` gains `acceptance-repo` and `acceptance-fixtures` modes whose suite lists depend on `DOMENT_CI_SCOPE`, set by the workflow per event. A sourced helper, `tests/build/lib/records.sh`, makes one recorded full `check.sh` run that both repository-build suites read instead of calling `check.sh` on the real tree.

**Tech Stack:** bash, GitHub Actions on self-hosted ghr runners (`doment-linux`), .NET 10 SDK 10.0.404 with Microsoft Testing Platform (`dotnet test --max-parallel-test-modules`), `gh` CLI.

**Spec:** docs/dforge/specs/2026-12-01-ci-acceptance-speed-design.md

**Execution:** inline — `claude --model opus --effort high` — the highest task total is 7 (Tasks 1, 2 and 4), and the floor row for 6 to 8 is opus/high

**Parallelism:** sequential — inline execution

**Task check:** none — full suite every 3 tasks

**Integration check:** `bash build/check.sh && bash build/ci.sh acceptance`

**CI:** `.github/workflows/ci.yml` — platforms: self-hosted doment-linux — local: `bash build/ci.sh check`; `bash build/ci.sh acceptance` — uncovered: none

**Worktree setup:** `bash tools/framework.sh sync && dotnet tool restore`

**Plan review:** 2026-12-01 — dforge:judge-opus — executability 9 / coherence 14 / coverage 14 / assumptions 12 (round 1)

## Global Constraints

- No file under `tests/Doment.*` changes: no test's timing bound or assertion is loosened to fit the quota (spec A13).
- ghr's quota and pool settings on the hosts are not changed from this repository (spec decision 1, §3.9).
- Every acceptance mode keeps the contract: each script runs even when an earlier one failed, prints `ci: suite <path>` and `ci: suite <path> exit=<n>`, and the mode fails when any script failed.
- Gate 5's command (`bash build/ci.sh acceptance`) and Green rule in `docs/dforge/gates.md` do not change.
- No step before the framework checkout runs a file from the checked-out tree (CI spec A23).
- Pushes of the probe and work branches, `workflow_dispatch` runs and deleting probe branches are consented (spec decision 12, 2026-12-01); master is pushed only at finishing.
- If the serial probe (Task 1) still fails a timing-bound test: stop the run, record the failing tests and throttling numbers in bench register row 36, and return to the owner (spec §3.10 item 1).
- Run `dotnet build-server shutdown` after local builds; never kill processes by a pattern your own shell's command line contains.
- Commits: `<type>(<scope>): <subject>`, subject at most 50 characters, no attribution lines.

## Contracts

- **`DOMENT_CHECK_TEST_MODULES`** (read by `build/check.sh`): a whole number of at least 1, default 3; an empty value counts as unset. Any other value: exit 2, before any step, printing `check: DOMENT_CHECK_TEST_MODULES must be a whole number of at least 1, got '<value>'` to stderr. The test step passes `--max-parallel-test-modules <value>`.
- **`build/ci.sh` exports `DOMENT_CHECK_TEST_MODULES=1`** for every mode.
- **`DOMENT_CI_SCOPE`** (read by `build/ci.sh`): `full` or `quick`; unset or empty means `full`. Any other value: exit 2 with `ci: DOMENT_CI_SCOPE must be full or quick, got '<value>'` (stderr), before any suite runs.
- **`build/ci.sh` modes:** `verify`, `check`, `acceptance`, `acceptance-repo`, `acceptance-fixtures`. Usage line: `usage: build/ci.sh verify|check|acceptance|acceptance-repo|acceptance-fixtures`, exit 2.
- **Suite lists in `build/ci.sh`** (paths under `tests/build/`):
  - `REPO_SUITES` (full `acceptance-repo`, in order): `repository-build.acceptance.sh`, `repository-build-nativeaot.acceptance.sh`, `ci-pushed-branches.acceptance.sh`, `gates-declared.acceptance.sh`, `walking-skeleton.acceptance.sh`, `measurement-harness.acceptance.sh`.
  - `QUICK_SUITES` (quick `acceptance-repo`): the last four of `REPO_SUITES`, in that order.
  - `FIXTURE_SCRIPTS` (full `acceptance-fixtures`): `run.sh`, `architecture-decisions.acceptance.sh`, each under `timeout -k 30 2400`.
  - `acceptance` runs the first two of `REPO_SUITES`, then `FIXTURE_SCRIPTS`, then the last four of `REPO_SUITES`, whatever the scope.
- **Acceptance mode output:** first line `ci: scope=<full|quick>`; for each script the scope leaves out, `::notice::ci: tests/build/<script> skipped: DOMENT_CI_SCOPE=quick`; per script `ci: suite tests/build/<script>` and `ci: suite tests/build/<script> exit=<n>`.
- **`ACCEPT_CHECK_LOG`:** exported by `build/ci.sh acceptance` and by `acceptance-repo` under `full` as `<dir>/check.log`, `<dir>` from `mktemp -d`, removed on exit; the file does not exist when the first suite starts.
- **Workflow:** `strategy.matrix.suite: [check, acceptance-repo, acceptance-fixtures]`; run step `bash build/ci.sh ${{ matrix.suite }}`; step env `DOMENT_CI_SCOPE: ${{ ((github.event_name == 'push' && github.ref == 'refs/heads/master') || github.event_name == 'pull_request' || github.event_name == 'workflow_dispatch') && 'full' || 'quick' }}`.
- **`tests/build/lib/records.sh`** (sourced, never executed):
  - `records_path` prints the record path: `$ACCEPT_CHECK_LOG` when set and non-empty, else `$RECORDS_DIR/check.log`, where the sourcing suite sets `RECORDS_DIR` to its own temporary directory before its first case.
  - `full_check_record <tree root>`: when the record file exists, returns 0. Otherwise runs `bash <root>/build/check.sh` (no step argument) with `DOMENT_RECORD_MARK=<random>` in its environment, under `timeout -k 30 $RECORDS_LIMIT` (`RECORDS_LIMIT` default 2400, set from Task 1's measurement), writes its combined output straight to the record file (never through `$(...)`, so a background child cannot hold it open), followed by one line `exit=<n>`, then 10 s after it exits writes `<record>.left` with one `<pid> <command line>` line per process whose environment holds that mark, kills them, and prints `records: made <path>` once. On a non-zero exit it also prints the record's `check: <step> failed` line and the indented lines after it, once.
  - `record_ok <path>`: returns 0 when the last line is `exit=0`; else prints `record <path>: check.sh exited <n>, first failed step: <step>` and returns 1.
  - `record_left <path>`: prints the `.left` file's lines; when `<path>.left` is missing prints `record <path>: no <path>.left beside it` and returns 1.
- **`DOMENT_CHECK_CALL_LOG`** (read by `build/check.sh`): when set, `check.sh` appends one line `check.sh <its arguments>` (`check.sh` alone for no arguments) to that file after argument validation, before any step.
- **Case names in `tests/build/ci-pushed-branches.acceptance.sh`:** its runner discovers only `t_A<n>` functions and `t_usage` (`:428`) and describes each in `DESC` (`:417`); new cases: `t_A26` (Task 1), `t_A27` (Task 2), `t_A28` to `t_A31` (Task 3), each with a `DESC` entry.
- **New stand-in fixture:** `tests/build/fixtures/aot-ok/` — a one-project solution whose console project passes `check.sh`'s aot step (publishes with NativeAOT, prints `<name> <version>` for `--version`).

## Assumptions (evidence)

- Serial test modules pass the timing-bound tests under a 3-CPU quota: dev-linux, `systemd-run --scope -p CPUQuota=300%`, 2026-12-01 — 736 of 736 passed in 12 min 11 s with 1 module, 1 failure in 4 min 47 s with 3. On ghr runners: unverified — Task 1 verifies it.
- `run.sh` and `architecture-decisions.acceptance.sh` pass in a fresh CI workspace without suite 2's earlier builds: unverified — Task 6 verifies it on the first three-job full run.
- Suite 2's A5 still passes when the last restore before it is A2's build: `repository-build-nativeaot.acceptance.sh:219` asks for the aot step first; unverified — Task 6 verifies it on the first full run.
- Suite 1 runs each case in a subshell (`tests/build/repository-build.acceptance.sh:709`), so records are found by file, never by a shell variable.
- No branch protection or ruleset names the old job names: `gh api repos/darkraise/doment/branches/master/protection` returned 404 "Branch not protected" and `.../rulesets` returned `[]`, 2026-12-01.
- The `doment-linux` pool holds `primary` and `secondary-25-10-2028` (job logs of runs 46392859691, 46554734351 and bench register row 36); the owner undertook to make it start at least three jobs at once (spec decision 11). Core counts come from the probe's `nproc` line instead of asking, since the run asks nothing; if the probe's three jobs do not overlap (start times more than 5 minutes apart), Task 1 records that in row 36 and continues, and Task 6's three runs carry the concurrency evidence.
- The plan review scored executability 9 (borderline): every Important finding of round 1 was fixed in place (test names the runner discovers, exact files for the unset check, filters, the A8 call log, the probe commit order, the run's branch, the pool assumption).
- `network-test-bench.acceptance.sh` hands a record to suite 2's `^A19$` (`tests/build/network-test-bench.acceptance.sh:64-66, 161-162`).

## Task index

1. Serial test modules on CI, proven by a CI probe
2. Scoped acceptance modes and the three-job workflow
3. The record helper and variable isolation
4. Both repository-build suites read one record
5. Documents, QA suites and amended statements
6. CI evidence, timeouts and durations

---

### Task 1: Serial test modules on CI, proven by a CI probe

**Files:**
- Modify: `build/check.sh` (the `DOMENT_CHECK_TIMEOUT` validation block near the top; `step_test`)
- Modify: `build/ci.sh` (top-level exports before `case $1 in`)
- Test: `tests/build/repository-build.acceptance.sh` (new case `t_A29`, registered in its `TESTS` list)
- Test: `tests/build/ci-pushed-branches.acceptance.sh` (new case `t_A26` with its own stand-in `check.sh`)

**Interfaces:**
- Produces: `DOMENT_CHECK_TEST_MODULES` and `build/ci.sh exports DOMENT_CHECK_TEST_MODULES=1` (Contracts).

**Items:** 2026-11-27-network-test-bench#36

**Depends on:** none

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 2 = 7

- [ ] **Step 1: Write the failing test**

- `tests/build/repository-build.acceptance.sh::t_A29` (integration): on a copy of `build/check.sh` in a stand-in tree (the suite's existing stand-in helper) with a stub `dotnet` first on `PATH` that appends its arguments to a file and prints a passing `Test run summary:` block (`  total: 1`, `  failed: 0`, `  succeeded: 1`, `  skipped: 0`), asserts: with `DOMENT_CHECK_TEST_MODULES` unset (run through `env -u DOMENT_CHECK_TEST_MODULES`, since `build/ci.sh` exports it), `check.sh test` exits 0 and the stub saw `--max-parallel-test-modules 3`; with it empty, the same; with `1`, it saw `--max-parallel-test-modules 1`; with `0`, `-1` and `two`, `check.sh` exits 2, prints `check: DOMENT_CHECK_TEST_MODULES must be a whole number of at least 1, got '<value>'`, and the stub saw no call; fails today because `check.sh` always passes `3` and ignores the variable.
- `tests/build/ci-pushed-branches.acceptance.sh::t_A26` (integration): a stand-in tree whose own stand-in `build/check.sh` and stand-in suite each print `modules=${DOMENT_CHECK_TEST_MODULES-unset}` (a dedicated stub; the shared stub and `t_A6`'s pins stay as they are); with the variable unset in the caller, `build/ci.sh check` and `build/ci.sh acceptance` each show `modules=1`; fails today because `ci.sh` exports nothing. `DESC[A26]="ci.sh exports DOMENT_CHECK_TEST_MODULES=1"`.

- [ ] **Step 2: Run test to verify it fails**

Run: `bash tests/build/repository-build.acceptance.sh '^A29:' ; bash tests/build/ci-pushed-branches.acceptance.sh '^A26$'`
Expected: A29 FAIL (stub saw `3` for value `1`; no exit 2); A26 FAIL on `modules=unset`.

- [ ] **Step 3: Implement**

1. `build/check.sh`: beside the `DOMENT_CHECK_TIMEOUT` check, validate `DOMENT_CHECK_TEST_MODULES` with the Contracts message and exit 2 (empty counts as unset). In `step_test`, pass `--max-parallel-test-modules "${DOMENT_CHECK_TEST_MODULES:-3}"`. Rewrite the comment above the call: local runs keep 3 (no quota on the development host); CI sets 1 because ghr gives each runner a 3-CPU quota and three modules at once push timing-bound tests past their bounds (bench register row 36).
2. `build/ci.sh`: `export DOMENT_CHECK_TEST_MODULES=1` once, before `case $1 in`.
3. Leave the 1200 s test-step limit until step 6.

- [ ] **Step 4: Run test to verify it passes**

Run: `bash tests/build/repository-build.acceptance.sh '^A29:' && bash tests/build/ci-pushed-branches.acceptance.sh`
Expected: PASS

Then commit: `git add build/check.sh build/ci.sh tests/build/repository-build.acceptance.sh tests/build/ci-pushed-branches.acceptance.sh && git commit -m "fix(ci): run test modules one at a time on CI"`.

- [ ] **Step 5: CI probe on three concurrent jobs**

1. Create branch `probe/serial-tests` from that commit. On it only: cherry-pick `dce1414` (the throttling probe of `check.sh`/`ci.sh` from branch `probe/cpu-throttling`; resolve its `step_test` hunk to keep the new variable, and add `nproc` to its record so each host's core count is logged, spec §3.9), and change the workflow matrix to `[check, check-2, check-3]`, each running `bash build/ci.sh check` (map the run step), so three 3-CPU jobs run at once and each test step is measured three times. Push it.
2. Wait for the run (`gh run list --branch probe/serial-tests`, then `gh run view <id> --json jobs`). From each job log read: line 4 (`Machine name`), the `== probe` records (`nr_periods`, `nr_throttled` before and after each test step), each `check.sh test` step's duration, and every `failed Doment.` line.
3. Ask the owner nothing; record in bench register row 36's note: the run id, each job's host, each test step's duration and `nr_throttled / nr_periods`, and the failing tests if any.
4. If the three jobs did not overlap, record that in row 36 and continue (header Assumptions).
5. **Stop rule:** if any timing-bound test failed in a `check.sh test` step run with 1 module: `scripts/auto-run stop --reason "serial test modules still miss timing bounds on ghr (run <id>)"` and end as auto-run Stopping says. Otherwise continue.
6. Delete the probe branches: `git push origin --delete probe/serial-tests probe/cpu-throttling` and the local branches.

- [ ] **Step 6: Set the test-step limit from the measurement**

Set `step_test`'s `call` limit to at least 1.5 times the longest serial test step measured in Step 5, rounded up to the next 60 s (keep 1200 if that is already enough). Record the figure and its source run in the comment above the call.

Run: `bash tests/build/repository-build.acceptance.sh '^A29:'`
Expected: PASS

- [ ] **Step 7: Commit**

```bash
git add build/check.sh docs/dforge/registers/2026-11-27-network-test-bench.md
git commit -m "fix(ci): size the test step for serial modules"
```

### Task 2: Scoped acceptance modes and the three-job workflow

**Files:**
- Modify: `build/ci.sh` (header comment, `usage`, `acceptance`, new `acceptance_repo` and `acceptance_fixtures`, scope validation, `case $1 in`)
- Modify: `.github/workflows/ci.yml` (matrix, `timeout-minutes`, run step)
- Test: `tests/build/ci-pushed-branches.acceptance.sh` (stubs, A4 suite-list case, A7/A8 workflow cases, usage case, new cases for scope)

**Interfaces:**
- Consumes: `build/ci.sh exports DOMENT_CHECK_TEST_MODULES=1` (Contracts).
- Produces: `build/ci.sh` modes, suite lists, acceptance mode output, `DOMENT_CI_SCOPE`, `ACCEPT_CHECK_LOG`, the workflow (Contracts).

**Items:** 2026-11-25-ci-pushed-branches#16

**Depends on:** Task 1

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 2 = 7

- [ ] **Step 1: Extend the test `tests/build/ci-pushed-branches.acceptance.sh::t_A4`**

Add `tests/build/run.sh` and `tests/build/architecture-decisions.acceptance.sh` to the stub list (`CI_STUBS`), and cases, each with stand-in suites that log their name and exit with a chosen code:
- `build/ci.sh acceptance` with `DOMENT_CI_SCOPE` unset, `quick` and `full`: runs all eight scripts in the Contracts order, prints `ci: scope=` first, `ci: suite <path>` and `ci: suite <path> exit=<n>` for each, runs all when the second exits 3, and exits 1; exits 0 when all pass.
- `acceptance-repo` with scope unset, empty and `full`: runs `REPO_SUITES` in order; with `quick`: runs `QUICK_SUITES` and prints `::notice::ci: tests/build/repository-build.acceptance.sh skipped: DOMENT_CI_SCOPE=quick` and the same for `repository-build-nativeaot.acceptance.sh`, and `ci: scope=quick`.
- `acceptance-fixtures` with scope `full`: runs `run.sh` then `architecture-decisions.acceptance.sh`, each started under `timeout -k 30 2400` (the stand-in logs its parent's command line); with `quick`: runs nothing, prints two `::notice::` skip lines, exits 0.
- The `acceptance` list equals `REPO_SUITES` plus `FIXTURE_SCRIPTS` as sets (read from `build/ci.sh` by the test).
- `DOMENT_CI_SCOPE=bogus`: exit 2, the Contracts message, no stand-in suite ran.
- `build/ci.sh acceptance` and `acceptance-repo` under `full`: the first stand-in suite sees `ACCEPT_CHECK_LOG` naming a non-existent file in a directory that exists; after `ci.sh` exits the directory is gone; under `quick`, `ACCEPT_CHECK_LOG` is unset.
- Usage: no argument and `bogus` print the Contracts usage line and exit 2.
- New case `t_A27` (`DESC[A27]="three-entry matrix, run step and scope per event"`): the matrix line is `suite: [check, acceptance-repo, acceptance-fixtures]`, the run step is `bash build/ci.sh ${{ matrix.suite }}`, and the run step's env holds the Contracts `DOMENT_CI_SCOPE` expression.

Each fails today because `ci.sh` has no such modes, no scope and six suites.

- [ ] **Step 2: Run test to verify it fails**

Run: `bash tests/build/ci-pushed-branches.acceptance.sh`
Expected: FAIL on the new cases (unknown mode, six suites).

- [ ] **Step 3: Implement**

1. `build/ci.sh`: define the three lists once (Contracts); validate `DOMENT_CI_SCOPE` (Contracts) before dispatch; one shared runner function takes a list, prints the scope line, the skip notices for scripts of the full list not in the run list, and runs each script with the existing exit bookkeeping; `FIXTURE_SCRIPTS` entries run as `timeout -k 30 2400 bash <path>`. `acceptance` and full `acceptance-repo` create the `ACCEPT_CHECK_LOG` directory with `mktemp -d` and remove it in an EXIT trap. Update the header comment and the usage line.
2. `.github/workflows/ci.yml`: matrix, run step and its `DOMENT_CI_SCOPE` env (Contracts); `timeout-minutes: ${{ matrix.suite == 'acceptance-repo' && 90 || 60 }}`. Keep the `check` entry's `DOMENT_CI_PIN_ON_MASTER` expression as is.
3. Update the suite's other pins of the old names: stubs, the six-suite list, the usage line.

- [ ] **Step 4: Run test to verify it passes**

Run: `bash tests/build/ci-pushed-branches.acceptance.sh && bash tests/build/gates-declared.acceptance.sh`
Expected: PASS (gate 5's command is unchanged)

- [ ] **Step 5: Commit**

```bash
git add build/ci.sh .github/workflows/ci.yml tests/build/ci-pushed-branches.acceptance.sh
git commit -m "feat(ci): split acceptance into scoped jobs"
```

### Task 3: The record helper and variable isolation

**Files:**
- Create: `tests/build/lib/records.sh`
- Modify: the `unset` lines of `tests/build/run.sh` and of every `tests/build/*.acceptance.sh` except `repository-build.acceptance.sh` and `repository-build-nativeaot.acceptance.sh`: `architecture-decisions`, `ci-pushed-branches`, `ci-pushed-branches.qa`, `gates-declared`, `gates-declared.qa`, `measurement-harness`, `measurement-harness.qa`, `network-test-bench`, `walking-skeleton`, `walking-skeleton.qa`
- Test: `tests/build/ci-pushed-branches.acceptance.sh` (new cases `records`; per-runner check at its lines 373-380)

**Interfaces:**
- Consumes: `ACCEPT_CHECK_LOG` (Contracts).
- Produces: `tests/build/lib/records.sh` (Contracts).

**Items:** 2026-11-25-ci-pushed-branches#16

**Depends on:** Task 2

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 1 = 6

- [ ] **Step 1: Write the failing test**

- `tests/build/ci-pushed-branches.acceptance.sh::t_A28` (integration, `DESC[A28]="the record is made once and lists left processes"`): a stand-in tree whose `build/check.sh` appends one line to a call counter, prints `check: build ok`, `check: test ok`, `check: 2 steps run, 0 failed`, starts `sleep 300 > /dev/null 2>&1 &` with its environment, and exits 0; with `ACCEPT_CHECK_LOG` naming an absent file, calling `full_check_record <tree>` twice (each from a separate subshell) leaves the counter at 1, prints `records: made <path>` exactly once, the record's last line is `exit=0`, `record_ok` returns 0, `<path>.left` holds one line containing `sleep 300`, and that `sleep` is no longer running; fails today because the helper does not exist.
- `t_A29` (integration, `DESC[A29]="a failed record fails its readers"`): a stand-in `check.sh` that prints `check: build ok`, `check: test failed`, `    failed X.Y (1s)`, `check: 2 steps run, 1 failed` and exits 1: `full_check_record` prints `check: test failed` and `    failed X.Y (1s)` once; `record_ok` returns 1 printing `record <path>: check.sh exited 1, first failed step: test`.
- `t_A30` (unit, `DESC[A30]="a record without .left fails"`): a record file holding `exit=0` with no `.left` beside it: `record_left` returns 1 printing `record <path>: no <path>.left beside it`.
- `t_A31` (unit, `DESC[A31]="records_path without ACCEPT_CHECK_LOG"`): with `ACCEPT_CHECK_LOG` unset and `RECORDS_DIR=<dir>`, `records_path` prints `<dir>/check.log`.
- Extend the per-runner check `t_A16` (lines 373-380, which loops over `run.sh` and every `*.acceptance.sh`) so each file except the two repository-build suites unsets `DOMENT_CI_SCOPE`, `DOMENT_CHECK_TEST_MODULES` and `ACCEPT_CHECK_LOG`; fails today for all eleven files in the Modify list.

- [ ] **Step 2: Run test to verify it fails**

Run: `bash tests/build/ci-pushed-branches.acceptance.sh`
Expected: FAIL (no `tests/build/lib/records.sh`; missing `unset` names)

- [ ] **Step 3: Implement**

1. `tests/build/lib/records.sh` with the four functions of Contracts. Find marked processes by scanning `/proc/<pid>/environ` for `DOMENT_RECORD_MARK=<mark>` (the pattern suite 2's `qa_procs` uses); write `.left` before killing; kill with TERM, then KILL after 5 s.
2. Add the three names to the `unset` line of each file in the Modify list.

- [ ] **Step 4: Run test to verify it passes**

Run: `bash tests/build/ci-pushed-branches.acceptance.sh && bash tests/build/gates-declared.acceptance.sh`
Expected: PASS

- [ ] **Step 5: Commit**

```bash
git add tests/build/lib/records.sh tests/build/run.sh tests/build/*.acceptance.sh
git commit -m "test(build): add the shared check.sh record helper"
```

### Task 4: Both repository-build suites read one record

**Files:**
- Modify: `tests/build/repository-build.acceptance.sh` (`t_A4`, `t_A7`, `t_A17`, `t_A18`, `t_A19`; set `RECORDS_DIR`; source the helper)
- Modify: `tests/build/repository-build-nativeaot.acceptance.sh` (`full_check`, `t_A17`, `t_A19`; remove `t_A25` and its `TESTS` entry; header line 2)
- Modify: `tests/build/network-test-bench.acceptance.sh` (its record at lines 64-66)
- Create: `tests/build/fixtures/aot-ok/` (Contracts)
- Modify: `build/check.sh` (`DOMENT_CHECK_CALL_LOG`, after argument validation)

**Interfaces:**
- Consumes: `tests/build/lib/records.sh`, `ACCEPT_CHECK_LOG`, `DOMENT_CHECK_TEST_MODULES` (Contracts).

**Items:** 2026-11-25-ci-pushed-branches#16

**Depends on:** Task 3

**Evaluation:** files 2 - spec 2 - coupling 1 - risk 2 = 7

- [ ] **Step 1: Extend the test `tests/build/repository-build.acceptance.sh::t_A18`**

The "build and test" case becomes `check.sh build aot` on a stand-in tree from `tests/build/fixtures/aot-ok/`: exit 0, step lines `check: build ok|check: aot ok|check: 2 steps run, 0 failed`; fails today because the fixture does not exist. The remaining changes keep each case's assertions and change only where they read `check.sh` output (Step 3); Step 4 proves spec A8 with `DOMENT_CHECK_CALL_LOG`, which a reader still calling `check.sh` on the real tree would add lines to.

- [ ] **Step 2: Run test to verify it fails**

Run: `bash tests/build/repository-build.acceptance.sh '^A18:'`
Expected: FAIL (no `fixtures/aot-ok`)

- [ ] **Step 3: Implement**

0. `build/check.sh`: implement `DOMENT_CHECK_CALL_LOG` (Contracts).
1. Every reader below calls `full_check_record "$REPO_ROOT"` then `record_ok "$(records_path)"` first, so a filtered run of one case still finds its record. Suite 1: source `tests/build/lib/records.sh`; set `RECORDS_DIR` to the suite's temporary directory before the first case. `t_A4`: `full_check_record "$REPO_ROOT"`, then `record_ok`, read `check: aot ok` and the warning check's verdict from the record; keep the binary checks. `t_A7`: read the 28 `check: portable <project> <rid>` lines and `check: portable ok` from the record. `t_A17`: read `check: test ok` and the `check: dotnet` line from the record; keep its probe build. `t_A18` "every step": the record's step lines; "build and test": the stand-in of Step 1; failed-build and unknown-step cases unchanged. `t_A19` "after build and test": `record_left` must succeed and print nothing; timeout and SIGTERM cases unchanged.
2. Suite 2: source `tests/build/lib/records.sh` and set `RECORDS_DIR=$OUTSIDE` before the first case; `full_check` calls `full_check_record` and reads the record; `t_A17` reads `check: test ok` and the four summary lines from the record instead of `check.sh test`; `t_A19`'s last case reads `record_left`, and the extra marked full run (`:689-698`) goes; remove `t_A25`; header line 2 drops A25.
3. `network-test-bench.acceptance.sh`: source the helper, set `RECORDS_DIR=$OUTSIDE`, replace the `run ... bash build/check.sh` at line 64 with `full_check_record "$REPO_ROOT"`, set `CHECK_LOG=$(records_path)`, and load `OUT` (the record without its last line) and `RC` (its `exit=` value) from the record before the assertions at lines 67-77, so the record it hands suite 2's `^A19$` has its `.left` file.
4. `tests/build/fixtures/aot-ok/`: a solution with one console project (`PublishAot=true`, `AssemblyName` and `VersionPrefix` set, prints `<name> <version>` for `--version`) that passes the analyzers the stand-in trees enable.

- [ ] **Step 4: Run test to verify it passes**

Run: `rm -f artifacts/calls.log; DOMENT_CHECK_CALL_LOG=$PWD/artifacts/calls.log DOMENT_CI_SCOPE=full bash build/ci.sh acceptance-repo > artifacts/task4.log 2>&1; grep -E '^ci: suite .*exit=|^records: made' artifacts/task4.log; sort artifacts/calls.log | uniq -c`
Expected: every `exit=0`; exactly one `records: made` line; the call log holds exactly one bare `check.sh` line from the real tree and no `check.sh test`, `check.sh aot`, `check.sh portable` or `check.sh build test` line (spec A8).

Run: `bash tests/build/repository-build.acceptance.sh && bash tests/build/repository-build-nativeaot.acceptance.sh`
Expected: both pass, each printing its own `records: made` line (spec A9).

- [ ] **Step 5: Commit**

```bash
git add build/check.sh tests/build/repository-build.acceptance.sh tests/build/repository-build-nativeaot.acceptance.sh tests/build/network-test-bench.acceptance.sh tests/build/fixtures/aot-ok
git commit -m "test(build): share one check.sh record across suites"
```

### Task 5: Documents, QA suites and amended statements

**Files:**
- Modify: `tests/build/ci-pushed-branches.qa.acceptance.sh` (lines 216, 263, 384, 456, 479, 721, 745, 764, 842), `tests/build/gates-declared.qa.acceptance.sh` (276-302)
- Modify: `docs/architecture.md` (690-691, 698, 738, 746-749, 765-769), `docs/dforge/gates.md` (8-9, 58-59)
- Modify: `docs/dforge/specs/2026-11-25-ci-pushed-branches-design.md`, `docs/dforge/specs/2026-11-24-repository-build-nativeaot-design.md` (amended statements, spec §3.11)

**Interfaces:**
- Consumes: modes, suite lists and workflow (Contracts).

**Items:** 2026-11-25-ci-pushed-branches#16

**Depends on:** Task 4

**Evaluation:** files 2 - spec 2 - coupling 1 - risk 0 = 5

- [ ] **Step 1: No new test, because the QA suites are themselves tests whose pins this task updates and which nothing runs (CI register rows 14 and 15, spec §3.8), and the documents are prose no script reads except gate 5's Command and Green lines, which `tests/build/gates-declared.acceptance.sh` already checks and this task does not change**

- [ ] **Step 2: Update**

1. QA suites: the matrix `[check, acceptance-repo, acceptance-fixtures]`, job names, three jobs, the eight-script `acceptance` list; their cases reading past runs from GitHub accept both the two-job and the three-job layout.
2. `docs/architecture.md` CI section and `docs/dforge/gates.md` gate 5's Why: three jobs, the scope rule, serial test modules on CI with the reason; leave the duration figures for Task 6.
3. Each statement spec §3.11 lists gets its amended text and a trailing `(amended by docs/dforge/specs/2026-12-01-ci-acceptance-speed-design.md)`.

- [ ] **Step 3: Verify**

Run: `bash tests/build/gates-declared.acceptance.sh && bash tests/build/ci-pushed-branches.acceptance.sh && bash -n tests/build/ci-pushed-branches.qa.acceptance.sh && bash -n tests/build/gates-declared.qa.acceptance.sh`
Expected: PASS

- [ ] **Step 4: Commit**

```bash
git add tests/build/*.qa.acceptance.sh docs/architecture.md docs/dforge/gates.md docs/dforge/specs/2026-11-25-ci-pushed-branches-design.md docs/dforge/specs/2026-11-24-repository-build-nativeaot-design.md
git commit -m "docs(ci): describe the scoped three-job acceptance"
```

### Task 6: CI evidence, timeouts and durations

**Files:**
- Modify: `.github/workflows/ci.yml` (`timeout-minutes`)
- Modify: `docs/architecture.md` (CI durations), `docs/dforge/gates.md` (gate 5's duration)
- Modify: `docs/dforge/registers/2026-11-27-network-test-bench.md` (row 36 note)
- Modify: `tests/build/lib/records.sh` (`RECORDS_LIMIT` default)

**Interfaces:**
- Consumes: every Contracts entry.

**Items:** 2026-11-27-network-test-bench#36, 2026-11-25-ci-pushed-branches#16

**Depends on:** Task 5

**Evaluation:** files 2 - spec 2 - coupling 1 - risk 0 = 5

- [ ] **Step 1: No new test, because this task's evidence is CI runs read with `gh run view <id> --json jobs` (spec A11, A12), and its file changes are durations and limits read from those runs**

- [ ] **Step 2: Branch push and a concurrent full run**

Push the run's branch (the branch `git branch --show-current` prints, never `master`; scope `quick`) and, while that run is in progress, start `gh workflow run ci.yml --ref <branch>` (scope `full`; its concurrency group differs, so neither cancels the other). For the quick run: every entry passes, `acceptance-fixtures` printed its two skip notices, and each job's duration (`completedAt - startedAt`) is under 40 minutes (A12). For the full run: every entry passes, including `a4`, `a5`, `DelaysWithinBounds` and `HarnessScenarioTests.Offset`, `run.sh` and `architecture-decisions.acceptance.sh` pass in the fresh workspace (a failure there is fixed in those scripts, committed, and the full run repeated), suite 2's A5 passes, and `acceptance-repo` takes under 60 minutes.

- [ ] **Step 3: Two more full runs on the hosts**

Dispatch two more full runs, one after the other. Read each job's host (line 4 of its log). If no job has landed on a pool host by the third run, ask nothing: record it in row 36 and dispatch one more run while another is in progress. A failure of a timing-bound test in any of the three: record the failing tests and throttling numbers in bench register row 36, run `scripts/auto-run stop --reason "serial test modules still miss timing bounds on ghr (run <id>)"`, and end as auto-run Stopping says.
**Time bar (decision 10):** if any full run's `acceptance-repo` job exceeds 60 minutes, record it in CI register row 16's note and open a register row "batch check.sh portable and the shared gate record (spec §3.10 item 4)" with `scripts/register add`, then continue.

- [ ] **Step 4: Record**

1. Bench register row 36's note: the three full run IDs, each job's host and duration, and each test step's duration; with `nr_throttled / nr_periods` where a probe recorded it.
2. `.github/workflows/ci.yml`: each entry's `timeout-minutes` to about twice its longest measured duration.
3. `tests/build/lib/records.sh`: `RECORDS_LIMIT` default at least 1.5 times the longest measured record run.
4. `docs/architecture.md` and `docs/dforge/gates.md`: one measured duration per job with its run IDs, replacing the disagreeing figures.

Run: `bash tests/build/ci-pushed-branches.acceptance.sh && bash tests/build/gates-declared.acceptance.sh`
Expected: PASS

- [ ] **Step 5: Commit**

```bash
git add .github/workflows/ci.yml docs/architecture.md docs/dforge/gates.md docs/dforge/registers/2026-11-27-network-test-bench.md tests/build/lib/records.sh
git commit -m "chore(ci): set timeouts from measured runs"
```
