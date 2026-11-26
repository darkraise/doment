# Gates declared — requirements

**Source:** docs/dforge/specs/2026-11-24-doment-design.md, section 6, epic "Gates declared"; docs/architecture.md, "Rules handed to later epics", "Gates declared"
**Covers:** docs/dforge/specs/2026-11-27-gates-declared-design.md

| # | Item | Assigned | Acceptance | State | Note |
|---|---|---|---|---|---|
| 1 | R9 docs/dforge/gates.md declares the gates every later milestone runs: build, tests, NativeAOT publish and the exception-register check, and marks the latency and sharpness measurements that need Windows hardware as applying from M7. | docs/dforge/plans/2026-11-27-gates-declared.md | A1-A6, A10, A11 | planned | - |
| 2 | The exception-register gate is `build/gate.sh`; `tests/build/run.sh` and `tests/build/repository-build.acceptance.sh` are part of the tests gate. | docs/dforge/plans/2026-11-27-gates-declared.md | A2, A3, A12 | planned | second half changed by decision 2: they run as gate 5 when build files change |
| 3 | The build, tests and NativeAOT gates are `build/check.sh build`, `test` and `aot`, with `portable` part of the build gate. | docs/dforge/plans/2026-11-27-gates-declared.md | A2 | planned | - |
| 4 | qa_procs in tests/build/repository-build-nativeaot.acceptance.sh prints a Permission denied line for every unreadable /proc/<pid>/environ into each acceptance log | docs/dforge/plans/2026-11-27-gates-declared.md | A13 | planned | decision 6: folded into this epic |
