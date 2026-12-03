# Gates declared — requirements

**Source:** docs/dforge/specs/2026-11-24-doment-design.md, section 6, epic "Gates declared"; docs/architecture.md, "Rules handed to later epics", "Gates declared"
**Covers:** docs/dforge/specs/2026-11-27-gates-declared-design.md

| # | Item | Assigned | Acceptance | State | Note |
|---|---|---|---|---|---|
| 1 | R9 docs/dforge/gates.md declares the gates every later milestone runs: build, tests, NativeAOT publish and the exception-register check, and marks the latency and sharpness measurements that need Windows hardware as applying from M7. | docs/dforge/plans/2026-11-27-gates-declared.md | A1-A6, A10, A11 | done | owner ruling 2026-12-03: done. A11 met by CI run 47013628316 on master at 2e343cc: check, acceptance-repo and acceptance-fixtures success; the acceptance log holds ci: suite tests/build/gates-declared.acceptance.sh exit=0 |
| 2 | The exception-register gate is `build/gate.sh`; `tests/build/run.sh` and `tests/build/repository-build.acceptance.sh` are part of the tests gate. | docs/dforge/plans/2026-11-27-gates-declared.md | A2, A3, A12 | done | second half changed by decision 2: they run as gate 5 when build files change; owner ruling 2026-12-03 (M1 audit at 7f2b626): demo statement A12 observed |
| 3 | The build, tests and NativeAOT gates are `build/check.sh build`, `test` and `aot`, with `portable` part of the build gate. | docs/dforge/plans/2026-11-27-gates-declared.md | A2 | done | - |
| 4 | qa_procs in tests/build/repository-build-nativeaot.acceptance.sh prints a Permission denied line for every unreadable /proc/<pid>/environ into each acceptance log | docs/dforge/plans/2026-11-27-gates-declared.md | A13 | done | decision 6: folded into this epic |
| 5 | t_A19's /proc/$q/cmdline fallback read in tests/build/repository-build-nativeaot.acceptance.sh can print one stray stderr line (parked preflight-6: outside the gates-declared spec, which names qa_procs only) | docs/dforge/specs/2026-11-27-network-test-bench-design.md | - | done | fixed by network-test-bench A30: proc_cmdline discards stderr; t_A19 asserts it empty (ruling 2026-11-29) |
| 6 | gates-declared A1 fails on the primary runner: GATE_HEADING's \. passed through awk -v makes GNU awk warn (escape sequence treated as plain .), and the warning lands in manifest_findings' output (CI runs 46294127617, 46392859691) | - | - | done | fixed: GATE_HEADING uses [.]; the suite passes under mawk and GNU awk 5.2.1, and the old line reproduces the CI failure under GNU awk |
