# Gates declared Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: dforge:executing-plans. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Declare doment's gates in `docs/dforge/gates.md` (build, tests, NativeAOT publish, exception register, and the build-system acceptance suites when build files change), mark SM1-SM4 as applying from M7, and guard the manifest with a suite that CI runs.

**Architecture:** One manifest in dforge's gate format, with the M7 measures in prose before gate 1. A new bash suite, `tests/build/gates-declared.acceptance.sh`, checks the manifest with one function, `manifest_findings`, on the real file and on mutated copies. `build/ci.sh acceptance` runs it fourth. `docs/architecture.md` records the change. A one-line fix in the NativeAOT suite's `qa_procs` stops it printing `Permission denied` lines into every acceptance log.

**Tech Stack:** bash, git, Markdown; the existing `tests/build` suite structure.

**Spec:** docs/dforge/specs/2026-11-27-gates-declared-design.md

**Execution:** inline — `claude --model opus --effort high` — the highest task total is 6 (Task 1), and the floor row for 6 to 8 is opus/high

**Parallelism:** sequential — inline execution

**Task check:** none — full suite every 3 tasks

**Integration check:** `bash build/check.sh && bash build/ci.sh acceptance`

**CI:** `.github/workflows/ci.yml` — platforms: self-hosted doment-linux — local: `bash build/ci.sh check`; `bash build/ci.sh acceptance` — uncovered: none

**Worktree setup:** `bash tools/framework.sh sync && dotnet tool restore`

**Plan review:** 2026-11-27 — dforge:judge-opus — executability 14 / coherence 18 / coverage 18 / assumptions 9 (round 1)

## Global Constraints

- Every text file LF. Bash scripts start `#!/usr/bin/env bash` and `set -uo pipefail`, as the other `tests/build` scripts do.
- Every `tests/build/*.acceptance.sh` carries an `unset` line naming `DOMENT_GATE_PIN_ON_MASTER` (case A16 of `tests/build/ci-pushed-branches.acceptance.sh`).
- The new suite runs no `dotnet`, no `git` command that changes anything, and no other suite. Under `docs/` it reads `docs/dforge/gates.md` only.
- No change to `build/check.sh`, `build/gate.sh`, `.github/workflows/ci.yml`, or `docs/dforge/specs/2026-11-25-ci-pushed-branches-design.md`.
- The success measures' thresholds stay only in section 3 of `docs/dforge/specs/2026-11-24-doment-design.md`; the manifest names the measures and points there.
- No push, no workflow dispatch and no GitHub change during the run (auto-run rule). A11 (the epic branch's CI run) is verified after finishing.

## Contracts

**C1. `docs/dforge/gates.md`.** An H1 `# Gates`, then three prose paragraphs, then the five gates. Paragraph 3 begins with the bold lead `**Applies from M7, not yet gates.**` and names `SM1`, `SM2`, `SM3` and `SM4`. Paragraph 2 names `bash tools/framework.sh sync` and `dotnet tool restore`. Each gate holds, one per line and in this order, `Command:`, `Green:`, `Applies:`, `Evidence: output` and `Why:` (the `Applies` of gate 5 and every `Why` may continue on lines indented two spaces). The heading, `Command`, `Green` and `Applies` values are exact:

| Heading | `Command:` | `Green:` | `Applies:` |
|---|---|---|---|
| `## 1. Build` | `` `bash build/check.sh build portable` `` | `` `check: 2 steps run, 0 failed` `` | `always` |
| `## 2. Tests` | `` `bash build/check.sh test` `` | `` `check: 1 steps run, 0 failed` `` | `always` |
| `## 3. NativeAOT publish` | `` `bash build/check.sh aot` `` | `` `check: 1 steps run, 0 failed` `` | `always` |
| `## 4. Exception register` | `` `bash build/gate.sh` `` | ``a line `gate: <n> projects checked, <m> packages seen, 0 violations` `` | `always` |
| `## 5. Build-system acceptance` | `` `bash build/ci.sh acceptance` `` | ``a `ci: suite <path> exit=0` line for every `ci: suite <path>` line, and no `exit=` value other than 0`` | ``changes touching any file other than these two kinds: C# source (`*.cs`) under `src/` or under `tests/` outside `tests/build/`; Markdown (`*.md`) under `docs/` other than `docs/architecture.md`, `docs/third-party-exceptions.md` and `docs/dforge/gates.md` `` (one logical value; in the file it wraps onto continuation lines indented two spaces) |

**C2. `tests/build/gates-declared.acceptance.sh`.** Usage: `bash tests/build/gates-declared.acceptance.sh [<extended regex on the test name>]`. Prints `ok   <name>: <description>` or `FAIL <name>: <description>` with indented failure lines for each case, then `<n> passed, <m> failed` as its last line; exits 0 only when none failed. Cases are `t_A1` to `t_A7` and `t_A9`, run in numeric order, so `t_A9` is last. A function `manifest_findings <file>` prints one line per defect and nothing for a clean manifest. Fenced code blocks are skipped, and `.sh` paths resolve against the repository root. The lines are exactly:

- `findings: no H1` / `findings: more than one H1`
- `findings: not a gate heading: <the heading line>`
- `findings: gate numbers are <n1 n2 …>, not 1 to <count>`
- `findings: gate <n>: <k> Command lines` and `findings: gate <n>: <k> Green lines` (for `k` ≠ 1)
- `findings: gate <n>: <path> is missing or not tracked`
- `findings: gate <n>: names <SMk>, which the Applies from M7 paragraph still names`

**C3. `build/ci.sh acceptance` suite order.** `tests/build/repository-build.acceptance.sh`, `tests/build/repository-build-nativeaot.acceptance.sh`, `tests/build/ci-pushed-branches.acceptance.sh`, `tests/build/gates-declared.acceptance.sh`. Output lines and exit as today: `ci: suite <path>` and `ci: suite <path> exit=<n>`, every suite run, exit 1 when any failed.

## Assumptions (evidence)

- `build/check.sh` prints `check: <run> steps run, <failed> failed` and exits 0 only with no failed step: `build/check.sh:230-231`. So `build portable` prints `check: 2 steps run, 0 failed` on success (CI job 139976625174 printed `check: 4 steps run, 0 failed` for all four, 2026-11-26).
- `build/gate.sh` prints `gate: <n> projects checked, <m> packages seen, <count> violations`: `build/gate.sh:156`.
- `build/ci.sh acceptance` lists its suites in one `for` line and prints `ci: suite` lines: `build/ci.sh`, function `acceptance()`.
- `bash build/ci.sh acceptance` passes on this host at ad1799e, 1672 s, 2026-11-26 18:25:38 to 18:53:30 UTC (run in this session); suite-run's bound is 3600 s.
- `t_A4` of `tests/build/ci-pushed-branches.acceptance.sh` holds the stand-in list `CI_STUBS`, the expected `ci: suite` lines and three counts of 3 (`count_is '^stub tests/build/' 3` twice, `count_is ' exit=0$' 3`): read 2026-11-27.
- `qa_procs` reads `/proc/[0-9]*/environ` with `tr '\0' '\n' < "$e" 2>/dev/null`; CI job 139626007599 printed 1043 `Permission denied` lines from it (2026-11-26). Reproduced 2026-11-27 with bash 5.2.37: the same loop run as `nobody` over `/proc` printed 218 `Permission denied` lines, and the fixed form (`{ tr '\0' '\n' < "$e"; } 2>/dev/null`) printed 0. This host runs as root, where every environ is readable; as root, a stand-in `environ` that is a symlink into a directory that does not exist makes the old form print `No such file or directory` and the fixed form print nothing (same date). A directory does not work (opening it for reading succeeds; `tr`'s read error is already silenced), and neither does a symlink to `/nonexistent`, which exists on this host.
- Plan review round 1 scored assumptions 9 (borderline): its two Important findings were the false directory assumption and its missing evidence; both are replaced by the facts above. Depth standard caps the review at one round.

## Task index

1. The manifest and its suite
2. Run the suite in CI and update the architecture record
3. Silence qa_procs on unreadable environ files

---

### Task 1: The manifest and its suite

**Files:**
- Create: `tests/build/gates-declared.acceptance.sh`
- Create: `docs/dforge/gates.md`

**Interfaces:**
- Consumes: none
- Produces: C1, C2

**Items:** 1, 3

**Depends on:** none

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 1 = 6

- [ ] **Step 1: Write the failing test**

Write the suite in the structure of `tests/build/ci-pushed-branches.acceptance.sh` (its `case_`, `note`, `has`, `hasnt`, `count_is`, `eq` helpers, `DESC` table and runner loop), with an `unset` line naming `DOMENT_GATE_PIN_ON_MASTER`, a temporary directory removed on exit, and, before the first case, a stand-in `dotnet` first on `PATH` that appends its arguments to `$OUTSIDE/dotnet.log`. `GATES=$REPO_ROOT/docs/dforge/gates.md`.

- `tests/build/gates-declared.acceptance.sh::t_A1` (unit): given the real `$GATES`, asserts it exists and `manifest_findings "$GATES"` prints nothing, and that its gate headings number at least 5; fails today because the file does not exist.
- `tests/build/gates-declared.acceptance.sh::t_A2` (unit): given the real `$GATES`, asserts gates 1 to 5 have the headings, `Command` and `Green` values of C1, value form as dforge's format says (surrounding backticks stripped); fails today because the file does not exist.
- `tests/build/gates-declared.acceptance.sh::t_A3` (unit): asserts gates 1 to 4 have `Applies` `always`, and gate 5's `Applies` with continuation lines joined by one space equals C1's text; fails today because the file does not exist.
- `tests/build/gates-declared.acceptance.sh::t_A4` (unit): asserts every `.sh` path in a `Command` is tracked (`git -C "$REPO_ROOT" ls-files --error-unmatch <path>` exits 0), and no gate has a `Tier: sweep`, `Repo:`, `Setup:` or `Teardown:` line; fails today because the file does not exist.
- `tests/build/gates-declared.acceptance.sh::t_A5` (unit): asserts the prose between the H1 and `## 1.` contains `**Applies from M7, not yet gates.**`, the whole words `SM1`, `SM2`, `SM3` and `SM4`, `M7`, `docs/dforge/specs/2026-11-24-doment-design.md`, `section 3`, `bash tools/framework.sh sync` and `dotnet tool restore`; fails today because the file does not exist.
- `tests/build/gates-declared.acceptance.sh::t_A6` (unit): asserts no line from `## 1.` to the end names a whole-word measure the M7 paragraph names; fails today because the file does not exist.
- `tests/build/gates-declared.acceptance.sh::t_A7` (unit): for each mutated copy of `$GATES` written to `$OUTSIDE`, asserts `manifest_findings` prints exactly the one C2 line named here and nothing else: heading `## 3.` renumbered `## 4.` (and the later ones shifted) → a line matching `^findings: gate numbers are 1 2 4 5 6, not 1 to 5$`; gate 2's `Green:` line deleted → `findings: gate 2: 0 Green lines`; gate 4's command changed to `bash build/nogate.sh` → `findings: gate 4: build/nogate.sh is missing or not tracked`; `SM4` appended to gate 3's `Why:` → `findings: gate 3: names SM4, which the Applies from M7 paragraph still names`; a line `## Notes` appended → `findings: not a gate heading: ## Notes`; a fenced block (three backticks, `## Notes`, three backticks) appended → no output; and the clean copy → no output; fails today because there is no file to copy.
- `tests/build/gates-declared.acceptance.sh::t_A9` (unit): asserts `$OUTSIDE/dotnet.log` is absent or empty and `$SECONDS` is below 30; fails today only if the suite calls `dotnet` or takes 30 s (the other cases fail first).

- [ ] **Step 2: Run test to verify it fails**

Run: `bash tests/build/gates-declared.acceptance.sh`
Expected: `FAIL A1` to `FAIL A7`, `ok   A9`, last line `1 passed, 7 failed`, exit 1.

- [ ] **Step 3: Implement**

1. `manifest_findings <file>` in the suite: read the file line by line, toggling a fence flag on lines starting with three backticks. Collect H1 lines (`^# `), `##` lines, and per gate (from a `^## [0-9]+\. ` heading to the next `##`) the counts of `^Command:` and `^Green:` lines and the `Command` value. Read the M7 paragraph (the prose block before the first gate heading that contains `**Applies from M7, not yet gates.**`) and take its whole words matching `SM[0-9]+`. Print the C2 lines. A `.sh` path is any token of the `Command` value ending in `.sh`; it is checked with `git -C "$REPO_ROOT" ls-files --error-unmatch`.
2. A value is the rest of the line after `<Field>: `; when it begins and ends with a backtick both are stripped; continuation lines indented two spaces append with one space.
3. Write `docs/dforge/gates.md` with C1's H1, the three paragraphs of spec section 3 ("The prose under the title", SM3 included per Decision 5), and the five gates with C1's values and the spec's `Why` texts.
4. Must not change: any other file.

- [ ] **Step 4: Run test to verify it passes**

Run: `bash tests/build/gates-declared.acceptance.sh`
Expected: `8 passed, 0 failed`, exit 0, in under 30 s.
Run: `bash tests/build/ci-pushed-branches.acceptance.sh '^A16$'`
Expected: `1 passed, 0 failed` (the new suite has its `unset` line).

- [ ] **Step 5: Commit**

```bash
git add docs/dforge/gates.md tests/build/gates-declared.acceptance.sh
git commit -m "feat(gates): declare the gates and check them"
```

### Task 2: Run the suite in CI and update the architecture record

**Files:**
- Modify: `build/ci.sh` (function `acceptance()`, its suite list)
- Modify: `tests/build/ci-pushed-branches.acceptance.sh` (`CI_STUBS`, `t_A4`)
- Modify: `docs/architecture.md` (the CI section's `build/ci.sh` bullet; a new gates section beside the CI section; "Rules handed to later epics")

**Interfaces:**
- Consumes: C2 (the suite's path)
- Produces: C3

**Items:** 2

**Depends on:** Task 1

**Evaluation:** files 1 - spec 2 - coupling 1 - risk 1 = 5

- [ ] **Step 1: Extend the test `tests/build/ci-pushed-branches.acceptance.sh::t_A4`**

- `tests/build/ci-pushed-branches.acceptance.sh::t_A4` (integration): `CI_STUBS` gains `tests/build/gates-declared.acceptance.sh`; given stand-in suites where the first exits 1, asserts `build/ci.sh acceptance` exits 1, runs 4 stubs (`count_is '^stub tests/build/' 4`), and its `ci: suite` lines equal, in order, the C3 suites each followed by its `exit=` line (`exit=1` for the first, `exit=0` for the other three); with every stub at 0, asserts exit 0, 4 stubs and `count_is ' exit=0$' 4`; fails today because `build/ci.sh` runs three suites.

- [ ] **Step 2: Run test to verify it fails**

Run: `bash tests/build/ci-pushed-branches.acceptance.sh '^A4$'`
Expected: `FAIL A4` naming the stub count (3 vs 4) or the suite lines, `0 passed, 1 failed`.

- [ ] **Step 3: Implement**

1. `build/ci.sh`, function `acceptance()`: append `tests/build/gates-declared.acceptance.sh` to the suite list, last, as C3 says. Nothing else in the file changes.
2. `docs/architecture.md`:
   - The CI section's `acceptance` bullet (it begins `` - `acceptance` runs ``) names four suites, the new one last.
   - A new section `### Gates` directly after the CI section's last subsection (before `## Rules handed to later epics`): `docs/dforge/gates.md` holds the gates; gates 1 to 4 always run; `tests/build/run.sh` and the build acceptance suites run as gate 5 when build files change, not in the tests gate, because they take about 28 minutes here and 63 on CI (spec decision 2); the M7 measures are named there, not gated.
   - Remove the `### Gates declared` subsection of "Rules handed to later epics".
   - Add a subsection `### M7 measurement gates` to "Rules handed to later epics": the first epic, in M7 or later, that runs SM1, SM2, SM3 or SM4 end to end on the owner's Windows machines adds it to `docs/dforge/gates.md` as a numbered gate, with the measure's thresholds from section 3 of the product spec as its `Green`, and removes it from the file's "Applies from M7" paragraph; the subsection stays until that paragraph names no measure.

- [ ] **Step 4: Run test to verify it passes**

Run: `bash tests/build/ci-pushed-branches.acceptance.sh`
Expected: `15 passed, 0 failed`.
Run: `bash tests/build/gates-declared.acceptance.sh`
Expected: `8 passed, 0 failed`.
Run: `rg -n '^### Gates declared|^### M7 measurement gates|^### Gates$|gates-declared.acceptance.sh' docs/architecture.md`
Expected: no `### Gates declared` line; one `### M7 measurement gates` line, one `### Gates` line, and the suite named in the `acceptance` bullet.

- [ ] **Step 5: Commit**

```bash
git add build/ci.sh tests/build/ci-pushed-branches.acceptance.sh docs/architecture.md
git commit -m "feat(ci): run the gates suite in acceptance"
```

### Task 3: Silence qa_procs on unreadable environ files

**Files:**
- Modify: `tests/build/repository-build-nativeaot.acceptance.sh` (function `qa_procs`, function `t_A19`)

**Interfaces:**
- Consumes: none
- Produces: none

**Items:** 4

**Depends on:** none

**Evaluation:** files 0 - spec 2 - coupling 0 - risk 0 = 2

- [ ] **Step 1: Extend the test `tests/build/repository-build-nativeaot.acceptance.sh::t_A19`**

- `tests/build/repository-build-nativeaot.acceptance.sh::t_A19` (unit), a new first case `unreadable environ`: given a stand-in proc tree under the suite's temporary directory holding `4242/environ` as a symlink to `<that tree>/missing/environ` (the `missing` directory does not exist, so opening it fails even for root) and `4343/environ` as a file holding `QA_MARK=x` NUL-terminated, run `qa_procs x` with `QA_PROC_ROOT` set to that tree, stderr captured apart from stdout; asserts stdout is exactly `4343` and stderr is empty; fails today because `qa_procs` reads only `/proc`, and once it reads the tree, its input redirect prints `No such file or directory` before `2>/dev/null` applies.

- [ ] **Step 2: Run test to verify it fails**

Run: `bash tests/build/repository-build-nativeaot.acceptance.sh '^A19$'` (the rest of `t_A19` runs a full `build/check.sh`, up to 2400 s; run it in the background)
Expected: `FAIL A19` with the `unreadable environ` case, `0 passed, 1 failed`. To see the redirect fault itself and not only the missing `QA_PROC_ROOT`, first add the variable to `qa_procs` alone and run again: the case still fails, on a non-empty stderr.

- [ ] **Step 3: Implement**

1. `qa_procs`: iterate `${QA_PROC_ROOT:-/proc}/[0-9]*/environ` and derive the PID from the path under that root; read each file with stderr silenced for the whole read, so a failed open prints nothing (for example the redirect inside a group whose stderr goes to `/dev/null`). The `$$`/`$BASHPID` skip and the `QA_MARK=$1` match stay as they are.
2. `QA_PROC_ROOT` is set only by the new case; the rest of `t_A19` runs against `/proc` as before.

- [ ] **Step 4: Run test to verify it passes**

Run: `bash tests/build/repository-build-nativeaot.acceptance.sh '^A19$' > "$LOG" 2>&1; tail -n 1 "$LOG"; rg -c 'environ: ' "$LOG" || echo 0` (`$LOG` a file in the scratchpad; up to 2400 s, in the background)
Expected: `1 passed, 0 failed`, then `0`.

- [ ] **Step 5: Commit**

```bash
git add tests/build/repository-build-nativeaot.acceptance.sh
git commit -m "fix(test): silence qa_procs on unreadable environs"
```
