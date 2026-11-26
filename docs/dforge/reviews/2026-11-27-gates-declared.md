# Review record: 2026-11-27-gates-declared

Plan: docs/dforge/plans/2026-11-27-gates-declared.md
Retained: 2026-11-27

Review depth: standard (spec)
Acceptance QA: complete — 9 pass, 1 fail, 0 flaky, 0 cannot-test, 3 demo
final review lens security — 0 Critical, 0 Important, 0 Minor; fixed 0, rejected 0
final review lens silent-failures — 0 Critical, 1 Important, 0 Minor; fixed 1, rejected 0
final review lens test-quality — 0 Critical, 3 Important, 0 Minor; fixed 2, rejected 1
final review lens code-quality — 0 Critical, 1 Important, 0 Minor; fixed 1, rejected 0; parts lang-bash=1,docs-comments=0
Test ratio: 716 test / 1 code lines (9e7bc71..525e685)
Final review: clean (commits 9e7bc71..525e685, 1 parked)

## Amendments

## A1 — Task 1
Reason: `t_A4` and `t_A6` pass when there is nothing to check (a missing file or zero parsed gates), contradicting Step 2's expected failures.
Cost if wrong: two extra assertions; no runtime cost.
### Old
````text
- `tests/build/gates-declared.acceptance.sh::t_A4` (unit): asserts every `.sh` path in a `Command` is tracked (`git -C "$REPO_ROOT" ls-files --error-unmatch <path>` exits 0), and no gate has a `Tier: sweep`, `Repo:`, `Setup:` or `Teardown:` line; fails today because the file does not exist.
- `tests/build/gates-declared.acceptance.sh::t_A5` (unit): asserts the prose between the H1 and `## 1.` contains `**Applies from M7, not yet gates.**`, the whole words `SM1`, `SM2`, `SM3` and `SM4`, `M7`, `docs/dforge/specs/2026-11-24-doment-design.md`, `section 3`, `bash tools/framework.sh sync` and `dotnet tool restore`; fails today because the file does not exist.
- `tests/build/gates-declared.acceptance.sh::t_A6` (unit): asserts no line from `## 1.` to the end names a whole-word measure the M7 paragraph names; fails today because the file does not exist.
````
### New
````text
- `tests/build/gates-declared.acceptance.sh::t_A4` (unit): asserts `$GATES` exists and holds at least 5 `Command:` lines, every `.sh` path in a `Command` is a regular file under `$REPO_ROOT` and is tracked (`git -C "$REPO_ROOT" ls-files --error-unmatch <path>` exits 0), and no gate has a `Tier: sweep`, `Repo:`, `Setup:` or `Teardown:` line; fails today because the file does not exist.
- `tests/build/gates-declared.acceptance.sh::t_A5` (unit): asserts the prose between the H1 and `## 1.` contains `**Applies from M7, not yet gates.**`, the whole words `SM1`, `SM2`, `SM3` and `SM4`, `M7`, `docs/dforge/specs/2026-11-24-doment-design.md`, `section 3`, `bash tools/framework.sh sync` and `dotnet tool restore`; fails today because the file does not exist.
- `tests/build/gates-declared.acceptance.sh::t_A6` (unit): asserts `$GATES` exists, its M7 paragraph names at least one whole-word `SM[0-9]+` measure, and at least 5 gate headings follow it; then asserts no line from `## 1.` to the end names, as a whole word, a measure the M7 paragraph names; fails today because the file does not exist.
````

## A2 — Task 1
Reason: spec §4, A4 and C2 require a finding for a `.sh` path that does not exist, not only for one that is untracked.
Cost if wrong: one file test per path.
### Old
````text
1. `manifest_findings <file>` in the suite: read the file line by line, toggling a fence flag on lines starting with three backticks. Collect H1 lines (`^# `), `##` lines, and per gate (from a `^## [0-9]+\. ` heading to the next `##`) the counts of `^Command:` and `^Green:` lines and the `Command` value. Read the M7 paragraph (the prose block before the first gate heading that contains `**Applies from M7, not yet gates.**`) and take its whole words matching `SM[0-9]+`. Print the C2 lines. A `.sh` path is any token of the `Command` value ending in `.sh`; it is checked with `git -C "$REPO_ROOT" ls-files --error-unmatch`.
````
### New
````text
1. `manifest_findings <file>` in the suite: read the file line by line, toggling a fence flag on lines starting with three backticks. Collect H1 lines (`^# `), `##` lines, and per gate (from a `^## [0-9]+\. ` heading to the next `##`) the counts of `^Command:` and `^Green:` lines and the `Command` value. Read the M7 paragraph (the prose block before the first gate heading that contains `**Applies from M7, not yet gates.**`) and take its whole words matching `SM[0-9]+`. Print the C2 lines. A `.sh` path is any token of the `Command` value ending in `.sh`; it is a finding (`missing or not tracked`) when `$REPO_ROOT/<path>` is not a regular file or `git -C "$REPO_ROOT" ls-files --error-unmatch <path> > /dev/null 2>&1` exits non-zero.
````

## A3 — Task 2
Reason: spec §5 puts the gates section beside the CI section, not inside it, and A12 asks it to state that gate 5 replaces "part of the tests gate".
Cost if wrong: a heading level and one clause in the architecture prose.
### Old
````text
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
````
### New
````text
   - A new top-level section `## Gates` directly after the CI section (after its `### DOMENT_GATE_PIN_ON_MASTER` subsection, before `## Rules handed to later epics`): `docs/dforge/gates.md` holds the gates; gates 1 to 4 always run; `tests/build/run.sh` and the build acceptance suites run as gate 5 when build files change, replacing the earlier rule that they are part of the tests gate, because they take about 28 minutes here and 63 on CI (spec decision 2); the M7 measures are named there, not gated.
   - Remove the `### Gates declared` subsection of "Rules handed to later epics".
   - Add a subsection `### M7 measurement gates` to "Rules handed to later epics": the first epic, in M7 or later, that runs SM1, SM2, SM3 or SM4 end to end on the owner's Windows machines adds it to `docs/dforge/gates.md` as a numbered gate, with the measure's thresholds from section 3 of the product spec as its `Green`, and removes it from the file's "Applies from M7" paragraph; the subsection stays until that paragraph names no measure.

- [ ] **Step 4: Run test to verify it passes**

Run: `bash tests/build/ci-pushed-branches.acceptance.sh`
Expected: `15 passed, 0 failed`.
Run: `bash tests/build/gates-declared.acceptance.sh`
Expected: `8 passed, 0 failed`.
Run: `rg -n '^### Gates declared|^### M7 measurement gates|^## Gates$|gates-declared.acceptance.sh' docs/architecture.md`
Expected: no `### Gates declared` line; one `### M7 measurement gates` line, one `## Gates` line, and the suite named in the `acceptance` bullet.
````

## A4 — Task 2
Reason: C3's fourth suite makes t_A4 and t_A16 of the tracked QA suite fail on a correct tree; they must expect four suites, as spec A8 supersedes the CI spec's A4.
Cost if wrong: five lines in a QA suite nothing runs, outside the spec's named files; reversible.
### Old
````text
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
   - A new top-level section `## Gates` directly after the CI section (after its `### DOMENT_GATE_PIN_ON_MASTER` subsection, before `## Rules handed to later epics`): `docs/dforge/gates.md` holds the gates; gates 1 to 4 always run; `tests/build/run.sh` and the build acceptance suites run as gate 5 when build files change, replacing the earlier rule that they are part of the tests gate, because they take about 28 minutes here and 63 on CI (spec decision 2); the M7 measures are named there, not gated.
   - Remove the `### Gates declared` subsection of "Rules handed to later epics".
   - Add a subsection `### M7 measurement gates` to "Rules handed to later epics": the first epic, in M7 or later, that runs SM1, SM2, SM3 or SM4 end to end on the owner's Windows machines adds it to `docs/dforge/gates.md` as a numbered gate, with the measure's thresholds from section 3 of the product spec as its `Green`, and removes it from the file's "Applies from M7" paragraph; the subsection stays until that paragraph names no measure.

- [ ] **Step 4: Run test to verify it passes**

Run: `bash tests/build/ci-pushed-branches.acceptance.sh`
Expected: `15 passed, 0 failed`.
Run: `bash tests/build/gates-declared.acceptance.sh`
Expected: `8 passed, 0 failed`.
Run: `rg -n '^### Gates declared|^### M7 measurement gates|^## Gates$|gates-declared.acceptance.sh' docs/architecture.md`
Expected: no `### Gates declared` line; one `### M7 measurement gates` line, one `## Gates` line, and the suite named in the `acceptance` bullet.

- [ ] **Step 5: Commit**

```bash
git add build/ci.sh tests/build/ci-pushed-branches.acceptance.sh docs/architecture.md
````
### New
````text
- Modify: `docs/architecture.md` (the CI section's `build/ci.sh` bullet; a new gates section beside the CI section; "Rules handed to later epics")
- Modify: `tests/build/ci-pushed-branches.qa.acceptance.sh` (`t_A4`, `t_A16`, the `DESC` entry of A4)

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
   - A new top-level section `## Gates` directly after the CI section (after its `### DOMENT_GATE_PIN_ON_MASTER` subsection, before `## Rules handed to later epics`): `docs/dforge/gates.md` holds the gates; gates 1 to 4 always run; `tests/build/run.sh` and the build acceptance suites run as gate 5 when build files change, replacing the earlier rule that they are part of the tests gate, because they take about 28 minutes here and 63 on CI (spec decision 2); the M7 measures are named there, not gated.
   - Remove the `### Gates declared` subsection of "Rules handed to later epics".
   - Add a subsection `### M7 measurement gates` to "Rules handed to later epics": the first epic, in M7 or later, that runs SM1, SM2, SM3 or SM4 end to end on the owner's Windows machines adds it to `docs/dforge/gates.md` as a numbered gate, with the measure's thresholds from section 3 of the product spec as its `Green`, and removes it from the file's "Applies from M7" paragraph; the subsection stays until that paragraph names no measure.
3. `tests/build/ci-pushed-branches.qa.acceptance.sh` (the earlier epic's QA suite; its stand-in tree copies the real `build/ci.sh`, so C3 breaks two of its cases):
   - `t_A4`: after the line `stand_in "$t/tests/build/run.sh" 0` add `stand_in "$t/tests/build/gates-declared.acceptance.sh" 0`; the `combo` loop and its three exit codes stay as they are; the `eq` expected order becomes `repository-build.acceptance.sh,repository-build-nativeaot.acceptance.sh,ci-pushed-branches.acceptance.sh,gates-declared.acceptance.sh`.
   - `t_A16`, case "acceptance suites run without it": the `for f in` stand-in list gains `gates-declared.acceptance.sh` last, and `-eq 3` becomes `-eq 4`.
   - `DESC`: A4's text `ci.sh acceptance runs the three suites, each, and fails when any failed` becomes `ci.sh acceptance runs the four suites, each, and fails when any failed`.
   - Nothing else in the file changes.

- [ ] **Step 4: Run test to verify it passes**

Run: `bash tests/build/ci-pushed-branches.acceptance.sh`
Expected: `15 passed, 0 failed`.
Run: `bash tests/build/gates-declared.acceptance.sh`
Expected: `8 passed, 0 failed`.
Run: `rg -n '^### Gates declared|^### M7 measurement gates|^## Gates$|gates-declared.acceptance.sh' docs/architecture.md`
Expected: no `### Gates declared` line; one `### M7 measurement gates` line, one `## Gates` line, and the suite named in the `acceptance` bullet.
Run: `bash tests/build/ci-pushed-branches.qa.acceptance.sh '^(A4|A16)$'` (A16's last case runs `tests/build/run.sh '^gate_main_pin$'`, up to 1800 s; run it in the background)
Expected: no `FAIL A4` or `FAIL A16` line, last line `2 passed, 0 failed, 0 skipped`. A14 of that suite reads live CI state and is not part of this check.

- [ ] **Step 5: Commit**

```bash
git add build/ci.sh tests/build/ci-pushed-branches.acceptance.sh tests/build/ci-pushed-branches.qa.acceptance.sh docs/architecture.md
````
