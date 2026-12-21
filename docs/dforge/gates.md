# Gates

The gates every change to doment passes, in run order. A plan (dforge:planning) copies into its `## Gates` those whose
`Applies` its files meet, each with a time budget, and dforge:verifying runs them once when every phase is built. A
gate the push runs on CI is listed there as `on CI` and is not run here as well.

Before the gates, a checkout (a new clone or a plan's worktree) is synced with `bash tools/framework.sh sync` and has
`dotnet tool restore` run; gate 1 fails with DOMENT001, DOMENT003 or DOMENT032 when either is missing, each naming its
remedy. After the gates, `bash build/ci.sh timing` runs the tests of `build/timing-tests.txt` that gate 2 leaves out;
its result is reported with the gates and does not gate. Gate 5 takes about 58 minutes on this host (2026-11-28, with the walking skeleton's tests), and its longest
CI job, `acceptance-repo`, about 51 (2026-12-02, run 46857360177), so a session runs it in the background.

**Applies from M7, not yet gates.** The latency measures SM1 (wired LAN), SM2 (Wi-Fi 6 LAN) and SM3 (internet, direct
path) and the sharpness measure SM4, as section 3 of `docs/dforge/specs/2026-11-24-doment-design.md` states them, run
on the owner's Windows machines and apply from M7; the sharpness measurement joins the measurement harness in M9. They
have no gate number because no command can run them yet. The first epic, in M7 or later, that runs one of them end to
end on the owner's Windows machines adds it here as a numbered gate, with the measure's thresholds as its `Green`, and
removes it from this paragraph.

## 1. Build
Command: `bash build/check.sh build portable`
Green: `check: 2 steps run, 0 failed`
Applies: always
Evidence: output
Why: the Release build with the framework's format, analyzer and audit checks, and the portable build that keeps the
  portable projects free of platform APIs, are what every later gate builds on.

## 2. Tests
Command: `DOMENT_CHECK_TIMING_TESTS=skip bash build/check.sh test`
Green: `check: 1 steps run, 0 failed`
Applies: always
Evidence: output
Why: the solution's test projects, under Microsoft.Testing.Platform. The tests of `build/timing-tests.txt` are left
  out, as on CI: under load from other work on the host they miss their time bounds whatever the change.

## 3. NativeAOT publish
Command: `bash build/check.sh aot`
Green: `check: 1 steps run, 0 failed`
Applies: always
Evidence: output
Why: every executable ships with NativeAOT (SM8); trim and AOT warnings fail this step and nothing else catches them.

## 4. Exception register
Command: `bash build/gate.sh`
Green: a line `gate: <n> projects checked, <m> packages seen, 0 violations`
Applies: always
Evidence: output
Why: every component that is not doment, darkraise-framework, .NET, an operating-system API or a GPU-driver interface
  must have an entry in `docs/third-party-exceptions.md` (R4, SM8). On master the gate also fetches the framework's
  remote to check the pin's ancestry, so a milestone close needs network access to it; a failed fetch is only a
  warning.

## 5. Build-system acceptance
Command: `bash build/ci.sh acceptance`
Green: a `ci: suite <path> exit=0` line for every `ci: suite <path>` line, and no `exit=` value other than 0
Applies: changes touching any file other than these two kinds: C# source (`*.cs`) under `src/` or under `tests/`
  outside `tests/build/`; Markdown (`*.md`) under `docs/` other than `docs/architecture.md`,
  `docs/third-party-exceptions.md` and `docs/dforge/gates.md`
Evidence: output
Why: the build scripts, the build checks' own C# source under `build/`, the MSBuild targets, the framework pin, the CI
  workflow and this manifest are tested only by these suites. CI runs the same ten scripts split over two jobs,
  `acceptance-repo` and `acceptance-fixtures`: all of them on master pushes, pull requests and `workflow_dispatch`,
  and six quick suites on other branch pushes. CI's test steps run one test module at a time under the runners'
  3-CPU quota and leave out the tests of `build/timing-tests.txt`, which miss their bounds there and run in a
  reported, non-gating step; a local run of this command runs every script and every test. It takes about 58
  minutes here; on CI `check` takes about 33 minutes, `acceptance-repo` about 51 and `acceptance-fixtures` about 29,
  with at most two jobs on a host (full runs 46857360177, 46868814080 and 46878259096, 2026-12-02).
