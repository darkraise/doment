# CI for pushed branches — requirements

**Source:** docs/dforge/specs/2026-11-24-doment-design.md, section 6, epic "CI for pushed branches"; docs/architecture.md, "Rules handed to later epics", "CI for pushed branches"
**Covers:** docs/dforge/specs/2026-11-25-ci-pushed-branches-design.md, docs/dforge/specs/2026-12-01-ci-acceptance-speed-design.md

| # | Item | Assigned | Acceptance | State | Note |
|---|---|---|---|---|---|
| 1 | R8 Every pushed branch is built and tested on CI on Linux, including the NativeAOT publish. | docs/dforge/plans/2026-11-25-ci-pushed-branches.md | A1-A4, A14, A20 | done | A14 ok: push run 45875030522, both jobs success (row 7) |
| 2 | Install the SDK from global.json (actions/setup-dotnet with global-json-file), have clang on the runner, run dotnet tool restore, then build/check.sh and build/gate.sh. | docs/dforge/plans/2026-11-25-ci-pushed-branches.md | A2, A11 | done | - |
| 3 | Check out the framework at the pin into external/darkraise-framework with a read-only credential for the private repository, with LFS downloads skipped. | docs/dforge/plans/2026-11-25-ci-pushed-branches.md | A3, A9, A10, A21, A23 | done | - |
| 4 | Build with FrameworkPinStrict=true. | docs/dforge/plans/2026-11-25-ci-pushed-branches.md | A3 | done | - |
| 5 | On the main branch and on pull requests into it, fail when the pin is not an ancestor of the framework's remote master. | docs/dforge/plans/2026-11-25-ci-pushed-branches.md | A5, A6, A20 | done | - |
| 6 | Never run on pull_request_target. | docs/dforge/plans/2026-11-25-ci-pushed-branches.md | A7, A22, A24 | done | - |
| 7 | After the finishing merge, push doment master and verify A13, A14 and A17 | - | - | done | pushed 2026-11-26 (0517fcb..ad1799e). A13 ok: local '^A(17\|20)$' printed ok A17, ok A20. A17 ok: dispatch run 45875050920 started check and acceptance. A14 ok: push run 45875030522 check success 18:34:57 UTC, acceptance success 19:27:08 UTC (2026-11-26) |
| 8 | The CI pool probe note states facts the probe did not print without saying where they came from (docs/dforge/research/2026-11-25-ci-pool-probe.md) | - | - | done | each fact the probe step did not print now names its source; disk size corrected to GiB; wrong "same host" claims replaced |
| 9 | Find why file disappeared from the ghr host twice on 2026-11-26 (check job of run 45735004164, attempts 1 and 2) | - | - | done | it did not disappear: the pool has two machines; attempts 1 and 2 ran on secondary-25-10-2028, which lacked file until run 45842901420 passed verify there; recorded in the probe note |
| 10 | The probe note publishes runner host details | - | - | deferred | final review: the same host name, runner names and hook paths are in every public job log |
| 11 | A8, A9s, A6s, A12 and A23 assert C5 content on every workflow file, so a second workflow fails them | - | - | deferred | final review rejection upheld: fails loudly; revisit when a second workflow is added (M7 Windows CI) |
| 12 | tests/build/run.sh portable_target_framework and real_framework_strict need nuget.org | - | - | deferred | Task 5 ruling: no requirement asks for offline tests/build runs |
| 13 | Plan Task 6: gh run list right after gh pr create can return no run, so gh run watch null fails | - | - | deferred | Task 6 ruling: loud failure, the session re-polls |
| 14 | tests/build/ci-pushed-branches.qa.acceptance.sh reads only the 100 latest runs for A10, A20 and A24 | - | - | deferred | final-residual R4: nothing runs the QA suite; the cases fail loudly |
| 15 | tests/build/ci-pushed-branches.qa.acceptance.sh A13 copies /usr/local/share/dotnet by a fixed path | - | - | deferred | final-residual R5: nothing runs the QA suite; CI covers A13's second half |
| 16 | Shorten the ~2 h acceptance job: 7 nested full check.sh runs, A25 run.sh 27 min, A4 NativeAOT 14 min; proposed: A18/A19 onto a stand-in solution, dedupe A17-A19/A2/A16 across the two repository-build suites, A25 only when build files change | docs/dforge/plans/2026-12-01-ci-acceptance-speed.md | spec A3-A12, A14 | done | plan 2026-12-01-ci-acceptance-speed merged 2026-12-03: three-job layout and quick scope; on CI check about 33 min, acceptance-repo about 51, acceptance-fixtures about 29 (full runs 46857360177, 46868814080, 46878259096) |
| 17 | QA A16's unset check (ci-pushed-branches.qa.acceptance.sh) ends its sed range at the line after a one-line unset, so a bare-word mention of DOMENT_GATE_PIN_ON_MASTER there would pass it | - | - | open | - |
| 18 | docs/architecture.md does not say that the timing step runs only after the verify step passed, nor that ci.sh timing caps check.sh at 1020 s; one added sentence (line 175) runs past the 120-column wrap and lines 211-212 break the list indentation | - | - | open | - |
| 19 | ci-acceptance-speed.acceptance.sh t_A11 and t_A12 read the latest runs from live GitHub state, so a later full run or branch push changes what they test (a new full run must be added to bench row 36 or A11 fails) | - | - | open | - |
