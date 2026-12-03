# Gates declared — design

**Execution strategy:** sequential — inline execution
**Depth:** standard — interface

## Decisions

1. **Process.** Asked: the full dforge flow, fast mode, or fast mode for the session. Answer: **"Full dforge flow
   (Recommended)"**.
2. **Where the long suites run.** Asked: the three build acceptance suites (about 63 minutes on CI) run as a gate on
   every branch, only when build files change, or in CI only (`Tier: sweep`). Answer: **"Only when build files change
   (Recommended)"**.
3. **The Windows measurement gates.** Asked: declare the latency (SM1, SM2) and sharpness (SM4) measurements as a
   prose section with no gate number, as numbered gates with `Applies: from M7`, or as numbered gates with a stub
   command. Answer: **"Prose section, no number (Recommended)"**.
4. **Checking `gates.md` itself.** Asked: a new suite run in CI, a new suite run by hand only, or no suite. Answer:
   **"New suite, run in CI (Recommended)"**.

5. **SM3.** Asked at the spec review (Fable left it undecided) whether the "Applies from M7" paragraph also names
   SM3, internet latency on a direct path. Answer: **"Add SM3 (Recommended)"**.
6. **Adjacent finding.** Asked at the spec review whether to fold in a fix for the `/proc/<pid>/environ: Permission
   denied` lines `qa_procs` in `tests/build/repository-build-nativeaot.acceptance.sh` prints into every acceptance
   log. Answer: **"Fold the fix in (Recommended)"**.

Finish: merge

Worktree: in-place

Approaches weighed: the do-less option was `gates.md` alone, with no suite and no CI change; decision 4 rules it out.
A wrapper script that runs every gate was not proposed: dforge:running-gates is the runner, and CI already has
`build/ci.sh`.

## 1. Goal and scope

R9: `docs/dforge/gates.md` declares the gates every later milestone runs: build, tests, NativeAOT publish and the
exception-register check, and marks the latency and sharpness measurements that need Windows hardware as applying
from M7.

The epic also carries the rules `docs/architecture.md` hands it ("Rules handed to later epics", "Gates declared"):

- The exception-register gate is `build/gate.sh`; `tests/build/run.sh` and `tests/build/repository-build.acceptance.sh`
  are part of the tests gate.
- The build, tests and NativeAOT gates are `build/check.sh build`, `test` and `aot`, with `portable` part of the build
  gate.

Decision 2 changes the first rule's second half: `tests/build/run.sh` and the acceptance suites form their own
conditional gate (gate 5), not part of the always-run tests gate. Section 5 records that change.

Out of scope: the measurement harness (M1 epic "Measurement harness", R12-R13) and any command that measures latency
or sharpness; Windows CI (M7 "Windows build and CI"); changes to `build/check.sh`, `build/gate.sh` or the workflow
file.

In scope by decision 6: `qa_procs` in `tests/build/repository-build-nativeaot.acceptance.sh` reads each
`/proc/<pid>/environ` with `tr '\0' '\n' < "$e" 2>/dev/null`; the input redirect fails before stderr is silenced,
so every run prints one `Permission denied` line per unreadable process (1043 lines in job 139626007599). The fix
silences stderr for the whole read, so a failed open prints nothing; the case's result does not change.

## 2. Where it stands (checked 2026-11-27)

No `docs/dforge/gates.md` exists, so dforge:running-gates falls back to the full test suite, and closing-a-milestone
and the final review run no declared gate. The commands the gates need exist.

CI durations are read from the logs of run 45735004164 (2026-11-26): `check` attempt 3 (job 139976625174) for the
first four rows, the `ci: suite` lines of `acceptance` attempt 1 (job 139626007599) for the last. The local duration
is `.dforge/suites.tsv`, the row for commit 153b201: `bash build/check.sh` and the three suites, clean tree, exit 0.

| Command | What it runs | CI duration | Local duration |
|---|---|---|---|
| `bash build/check.sh build portable` | Release build of `doment.slnx` with the framework's checks; the portable build of the nine portable projects for two runtimes | about 8 min 15 s (build 2 min, portable 6 min 15 s) | 1590 s in all for `bash build/check.sh` and the three suites |
| `bash build/check.sh test` | The test projects under Microsoft.Testing.Platform | about 15 s | (in the row above) |
| `bash build/check.sh aot` | NativeAOT publish of the three executables | about 1 min 15 s | (in the row above) |
| `bash build/gate.sh` | The third-party exception-register check | about 55 s | not recorded |
| `bash build/ci.sh acceptance` | `tests/build/repository-build.acceptance.sh`, `tests/build/repository-build-nativeaot.acceptance.sh` (whose case A25 runs `tests/build/run.sh` and `tests/build/architecture-decisions.acceptance.sh`) and `tests/build/ci-pushed-branches.acceptance.sh` | about 62 min 30 s | 1672 s at ad1799e (2026-11-26) |

`build/check.sh` ends with `check: <run> steps run, <failed> failed`, exits 0 only when no step failed and 2 on an
unknown step; any failed step stops the steps after it. `build/gate.sh` prints
`gate: <n> projects checked, <m> packages seen, <count> violations` and exits 0 only at 0 violations; on master it
also fetches the framework's remote and checks the pin's ancestry, and a failed fetch is only a warning.
`build/ci.sh acceptance` prints `ci: suite <path>` and `ci: suite <path> exit=<n>` for each suite, runs every suite
whatever the previous result, and exits 1 when any failed.

The suites read two Markdown files under `docs/`: `docs/architecture.md` (the module map, in
`tests/build/repository-build.acceptance.sh` and case A28 of `tests/build/repository-build-nativeaot.acceptance.sh`)
and `docs/third-party-exceptions.md`. No suite reads any other file under `docs/`. Case A16 of
`tests/build/ci-pushed-branches.acceptance.sh` requires every `tests/build/*.acceptance.sh` to carry an `unset` line
naming `DOMENT_GATE_PIN_ON_MASTER` (`docs/architecture.md`, CI section).

A gate whose `Command` equals a command of a plan's `**CI:**` line runs under dforge's `scripts/suite-run`, which
stops it at 3600 s, and reuses `scripts/ci-mirror`'s pass at the same HEAD. Once gate 5 exists, a plan's CI line holds
`bash build/ci.sh acceptance` (inference from dforge's CI-parity rules), so gate 5 reuses that record; gates 1 to 4 do
not, since their commands differ from `bash build/ci.sh check`. The local duration is well under the bound.

CI (`.github/workflows/ci.yml`) runs on `[self-hosted, doment-linux]`, a Linux pool, with `workflow_dispatch`
declared. This host is Linux, so no CI platform is uncovered.

## 3. The manifest: `docs/dforge/gates.md`

The file follows the format of dforge:running-gates: an H1, prose, then `## <n>. <title>` gates numbered from 1, each
with `Field: value` lines. Every gate states `Command`, `Green`, `Applies`, `Evidence` and `Why`. No gate uses `Repo`,
`Setup`, `Teardown`, `Known-flaky`, `Tier` or `Budget`:

- Every gate runs in doment's own checkout, and none is known to flake.
- A `Setup` would stop gate 5 reusing ci-mirror's record. The checkout preconditions go in the prose instead, and
  gate 1 fails with DOMENT001, DOMENT003 or DOMENT032 when they are missing, each naming its remedy.
- Leaving `Tier` out means `branch`. No gate is offered as a per-task check yet, because no local duration of
  `bash build/check.sh test` alone is recorded.

### The prose under the title

Three paragraphs before gate 1:

1. What the file is: the gates every change to doment passes, in run order, read by dforge:running-gates at a plan's
   final review, at finishing and at a milestone close.
2. Before the gates: a checkout (a new clone or a plan's worktree) is synced with `bash tools/framework.sh sync` and
   has `dotnet tool restore` run. Gate 5 takes about 28 minutes on this host and about 63 minutes on CI, so a session
   runs it in the background.
3. **Applies from M7, not yet gates.** The latency measures SM1 (wired LAN), SM2 (Wi-Fi 6 LAN) and SM3 (internet,
   direct path) and the sharpness measure SM4, as section 3 of `docs/dforge/specs/2026-11-24-doment-design.md` states them, run on the owner's
   Windows machines and apply from M7; the sharpness measurement joins the measurement harness in M9. They have no
   gate number because no command can run them yet. The first epic, in M7 or later, that runs one of them end to end
   on the owner's Windows machines adds it here as a numbered gate, with the measure's thresholds as its `Green`, and
   removes it from this paragraph.

The paragraph names each measure and where its thresholds live; it does not copy the thresholds, so the product spec
stays their one source.

### The gates

1. **Build**
   - Command: `bash build/check.sh build portable`
   - Green: `check: 2 steps run, 0 failed`
   - Applies: always
   - Evidence: output
   - Why: the Release build with the framework's format, analyzer and audit checks, and the portable build that keeps
     the portable projects free of platform APIs, are what every later gate builds on.
2. **Tests**
   - Command: `DOMENT_CHECK_TIMING_TESTS=skip bash build/check.sh test` (amended 2026-12-03, see A2)
   - Green: `check: 1 steps run, 0 failed`
   - Applies: always
   - Evidence: output
   - Why: the solution's test projects, under Microsoft.Testing.Platform.
3. **NativeAOT publish**
   - Command: `bash build/check.sh aot`
   - Green: `check: 1 steps run, 0 failed`
   - Applies: always
   - Evidence: output
   - Why: every executable ships with NativeAOT (SM8); trim and AOT warnings fail this step and nothing else catches
     them.
4. **Exception register**
   - Command: `bash build/gate.sh`
   - Green: a line `gate: <n> projects checked, <m> packages seen, 0 violations`
   - Applies: always
   - Evidence: output
   - Why: every component that is not doment, darkraise-framework, .NET, an operating-system API or a GPU-driver
     interface must have an entry in `docs/third-party-exceptions.md` (R4, SM8). On master the gate also fetches the
     framework's remote to check the pin's ancestry, so a milestone close needs network access to it; a failed fetch
     is only a warning.
5. **Build-system acceptance**
   - Command: `bash build/ci.sh acceptance`
   - Green: a `ci: suite <path> exit=0` line for every `ci: suite <path>` line, and no `exit=` value other than 0
   - Applies: changes touching any file other than these two kinds: C# source (`*.cs`) under `src/` or under `tests/`
     outside `tests/build/`; Markdown (`*.md`) under `docs/` other than `docs/architecture.md`,
     `docs/third-party-exceptions.md` and `docs/dforge/gates.md`
   - Evidence: output
   - Why: the build scripts, the build checks' own C# source under `build/`, the MSBuild targets, the framework pin,
     the CI workflow and this manifest are tested only by these suites; the command is the one CI's acceptance job
     runs, so a local run and CI agree. It takes about 28 minutes here and 63 on CI.

The gate order follows R9 (build, tests, NativeAOT, exception register), then the conditional gate. Each
`build/check.sh` gate is its own call, as the architecture rule says, so the first red names the failing step; the
calls after the first rebuild incrementally.

Gate 5's `Applies` names the two kinds of file that skip it, so a file type nobody listed runs the gate rather than
skipping it. That is the safe side: finishing merges locally before the master push, so CI is not a check before the
merge. A change set of C# source under `src/` or `tests/` (outside `tests/build/`) and prose under `docs/` skips it;
anything else selects it, including `build/Doment.BuildChecks.cs`, `build/Doment.PortableCheck.cs`, project files,
`Directory.Build.*`, `global.json`, `doment.slnx`, `.config/`, `.editorconfig`, `.github/`, `tests/build/`, the pin
and the three Markdown files named. A milestone close runs it whatever the change set, since closing-a-milestone
passes the base `all`.

## 4. The suite: `tests/build/gates-declared.acceptance.sh`

A bash suite in the structure of the other `tests/build` suites (`case_`, `note`, a per-case `t_A<n>` function, an
optional extended-regex filter argument, `<n> passed, <m> failed` as its last line, exit 0 only when none failed). It
carries an `unset` line naming `DOMENT_GATE_PIN_ON_MASTER`, as case A16 of
`tests/build/ci-pushed-branches.acceptance.sh` requires of every suite, although it runs no gate.

It reads files only: it runs no `dotnet`, no `git` command that changes anything, and no other suite. For its whole
run it puts a stand-in `dotnet` first on `PATH` that appends to a log. Under `docs/` it reads
`docs/dforge/gates.md` only. The expected titles, `Command`, `Green` and `Applies` values are literals in the suite.

Its core is one function, `manifest_findings <file>`, which prints one line per defect it finds in a manifest:

- the file has no H1, or more than one;
- a `##` heading that is not `## <n>. <title>`;
- gate numbers that do not run 1, 2, 3 … with no gap or repeat;
- a gate without exactly one `Command:` line and exactly one `Green:` line;
- a `Command` that names a `.sh` path, resolved against the repository root (also for a mutated copy in a temporary
  directory), that does not exist or is not tracked by git;
- a numbered gate whose title or fields name, as a whole word, a measure that the "Applies from M7" paragraph still
  names (so when a later epic moves SM1 into a numbered gate and out of the paragraph, the suite needs no edit).

Fenced code blocks are skipped, as the format says. The cases that use it run it on the real
`docs/dforge/gates.md` (no finding expected) and on mutated copies in a temporary directory (one named finding
each). Other cases compare the real file's first five gates with section 3's list: titles, `Command` and `Green`
values, and gate 5's `Applies`. The last case in the runner's order, `t_A9`, checks that the stand-in's log is empty
and that `$SECONDS` is under 30; the suite never runs itself.

`build/ci.sh acceptance` runs the suite fourth, after `tests/build/ci-pushed-branches.acceptance.sh`. Its case A4 in
`tests/build/ci-pushed-branches.acceptance.sh` changes with it: the stand-in list (`CI_STUBS`) and the expected output
gain the fourth suite, and its three counts of 3 become 4. A8 of this spec supersedes A4 of
`docs/dforge/specs/2026-11-25-ci-pushed-branches-design.md`; that spec file is left as written, and the architecture
record is the living statement. The workflow file does not change.

## 5. The architecture record

`docs/architecture.md`:

- The "Gates declared" subsection of "Rules handed to later epics" is removed, as earlier epics' subsections were
  once they shipped.
- The `build/ci.sh` bullet of the CI section names `tests/build/gates-declared.acceptance.sh` as the fourth suite
  `acceptance` runs.
- A short section beside the CI section says that `docs/dforge/gates.md` holds the gates, that `tests/build/run.sh`
  and the build acceptance suites run as gate 5 when build files change rather than in the tests gate, and why
  (decision 2).
- A new subsection of "Rules handed to later epics", "M7 measurement gates", hands the paragraph's rule on: the first
  epic, in M7 or later, that runs SM1, SM2, SM3 or SM4 end to end on the owner's Windows machines adds it to
  `docs/dforge/gates.md` as a numbered gate and removes it from the "Applies from M7" paragraph. The subsection stays
  until the paragraph names no measure.

## 6. Error handling

- A gate's command that cannot start (a script moved or renamed) is a manifest defect for dforge:running-gates; the
  suite's path check catches it first, in CI.
- `build/check.sh` exits 2 on an unknown step; the suite does not parse step names, and an unknown step fails gates
  1-3 loudly on the first run.
- A checkout without the framework worktree or the restored tools fails gate 1 with an error that names its remedy.
- A red gate stops the run; gates after it do not run. Gate 5 runs all four suites even when one fails, so one run
  shows every failing suite.

## 7. Testing

- The new suite (section 4), run locally and by CI's acceptance job.
- The `qa_procs` fix: the NativeAOT suite's case A19 still passes, and its output holds no `Permission denied` line.
- The amended case A4 of `tests/build/ci-pushed-branches.acceptance.sh`, with stand-in suites, as today.
- The final review's own dforge:running-gates run on the epic branch, with the base it computes: its report must show
  gate 5 selected by the change set (which holds `build/ci.sh` and `tests/build/` files), not by `all`.

## Acceptance

A1. [test, high] `docs/dforge/gates.md` has exactly one H1; its `##` headings are gate headings numbered contiguously from 1, at least five of them; and each gate has exactly one `Command:` line and one `Green:` line.
A2. [test, high] The first five gates are, in order: 1 Build, `bash build/check.sh build portable`, Green `check: 2 steps run, 0 failed`; 2 Tests, `bash build/check.sh test`, Green `check: 1 steps run, 0 failed`; 3 NativeAOT publish, `bash build/check.sh aot`, Green `check: 1 steps run, 0 failed`; 4 Exception register, `bash build/gate.sh`, Green naming `0 violations`; 5 Build-system acceptance, `bash build/ci.sh acceptance`, Green requiring `exit=0` on every `ci: suite` line. Amended 2026-12-03 (owner, M1 audit gate runs): gate 2's Command is `DOMENT_CHECK_TIMING_TESTS=skip bash build/check.sh test`, leaving out the timing-bound tests as CI does, after loaded runs on this host missed their bounds in both of a run's tries; the manifest's prose has `bash build/ci.sh timing` run them after the gates, reported and not gating.
A3. [test, high] Gates 1 to 4 say `Applies: always`; gate 5's `Applies` is section 3's text: every file selects it except C# source under `src/` or under `tests/` outside `tests/build/`, and Markdown under `docs/` other than `docs/architecture.md`, `docs/third-party-exceptions.md` and `docs/dforge/gates.md`.
A4. [test, high] Every `.sh` path a gate's `Command` names exists and is tracked by git, and no gate carries `Tier: sweep`, `Repo`, `Setup` or `Teardown`.
A5. [test, high] The prose before gate 1 names SM1, SM2, SM3 and SM4, says they apply from M7 on the owner's Windows machines, points to section 3 of `docs/dforge/specs/2026-11-24-doment-design.md` for their thresholds, and names `bash tools/framework.sh sync` and `dotnet tool restore` as the checkout preconditions.
A6. [test, neg, high] No numbered gate's title or fields name, as a whole word, a measure the "Applies from M7" paragraph names.
A7. [test, neg, high] `manifest_findings` reports a finding for each mutated copy: a gap in the numbering, a gate with no `Green:` line, a `Command` naming a missing script, a numbered gate naming SM4, and a `##` heading with no number.
A8. [test, high] `bash build/ci.sh acceptance` runs `tests/build/repository-build.acceptance.sh`, `tests/build/repository-build-nativeaot.acceptance.sh`, `tests/build/ci-pushed-branches.acceptance.sh` and `tests/build/gates-declared.acceptance.sh` in that order, runs each even when an earlier one failed, and fails when any failed (shown with stand-in suites; supersedes A4 of the CI spec).
A9. [test, neg, high] `tests/build/gates-declared.acceptance.sh` finishes in under 30 seconds and calls `dotnet` zero times (its own stand-in `dotnet`, first on `PATH` for the whole run, logs no call).
A10. [demo, high] The final review's dforge:running-gates run on the epic branch, with the base it computes, reports gates 1 to 5 passed, quotes each gate's Green line from the run's output, and shows gate 5 selected by the change set.
A11. [demo, high] The CI run of the pushed epic branch ends `success` for both jobs, and the acceptance job's log holds `ci: suite tests/build/gates-declared.acceptance.sh exit=0`.
A12. [demo, high] `docs/architecture.md` no longer holds the "Gates declared" rules subsection; its `build/ci.sh` bullet names four suites; it holds a section pointing to `docs/dforge/gates.md` that states gate 5 replaces "part of the tests gate" for `tests/build/run.sh` and the acceptance suites; and it holds an "M7 measurement gates" rule as section 5 says.

A13. [test, neg, high] A run of `tests/build/repository-build-nativeaot.acceptance.sh '^A19$'` passes and prints no line containing `/environ: Permission denied`.

## Riskiest assumption

That `bash build/ci.sh acceptance` passes on the development host as it does on the CI runners, in under 3600
seconds, so gate 5 is green locally, stays under suite-run's bound, and a local gate run agrees with CI. Evidence:
`.dforge/suites.tsv`, the row for commit 153b201 (2026-11-26): `bash build/check.sh` and the three suites, clean tree,
exit 0, 1590 s; and `bash build/ci.sh acceptance` itself at commit ad1799e on this host, 2026-11-26 18:25:38 to
18:53:30 UTC: the three suites exited 0 (19, 27 and 15 cases passed), 1672 s in all.

## Review rulings

Fable, spec review round 1 (depth standard, critic folded in), applied:

- Gate 5 `Applies` names the two kinds of file that skip it, each tied to a directory; A3 pins it.
- The `Applies` list stays an exclusion list: an unlisted file type runs the gate.
- The success measures are section 3 of the product spec, not section 2.
- A measure moves into a numbered gate in the first epic, in M7 or later, that runs it on the owner's Windows
  machines; the architecture subsection stays until the paragraph names no measure; sharpness joins the harness in M9.
- The suite's SM rule keys on the measures the paragraph still names; A1 asks for at least five gates and A2 pins the
  first five.
- The suite carries the `unset` line case A16 of the CI suite requires.
- A9 uses a stand-in `dotnet` for the whole run, checked in the last case; the suite never runs itself.
- The suite's expected values are literals; under `docs/` it reads `docs/dforge/gates.md` only; `.sh` paths resolve
  against the repository root.
- Section 5 also edits the `build/ci.sh` bullet; the CI spec file stays as written, superseded by A8.
- A10 is met by the final review's own gate run, which must show gate 5 selected by the change set.
- A11 is `demo`.
- Section 2 records the local duration and the 3600-second bound; gate 5's `Why` gives both durations.
- The checkout preconditions go in the prose, not a `Setup` field.
- Gate 5's `Green` gives no suite count.
- No `Tier`; the reason is stated.

## Critic findings

Folded into Fable's round 1: 0 Blocker, 1 High (1 fixed, 0 answered), 8 Medium, 8 Nit.

- [High, fixed] Gate 5 skipped a change to `build/Doment.BuildChecks.cs` or `build/Doment.PortableCheck.cs` — the
  `Applies` rewrite above.
- [Medium, fixed] The 3600-second bound and the local duration were unstated — section 2.
- [Medium, fixed] SM2 and SM4 had no owning epic — section 3's paragraph and section 5.
- [Medium, fixed] The suite forbade the hand-off it describes — the SM rule and A1.
- [Medium, fixed] Case A16's `unset` rule — section 4.
- [Medium, fixed] The `build/ci.sh` bullet of the record — section 5 and A12.
- [Medium, fixed] Checkout preconditions — section 3's prose and A5.
- [Medium, fixed] A9 recursion — section 4.
- [Medium, fixed] The extra run with `all` — section 7 and A10.
- [Nit, fixed] Product spec section number; A11 tag; gate 5 `Green` count; the reason for A4's field ban (section 3);
  "a failed `build` step" (section 2); the source of the per-step durations (section 2); gate 4 on master (its `Why`).
- [Nit] A9's 30-second limit is the suite's one timing assertion and could fail on a loaded runner; kept, since the
  suite reads files only.
