# Network test bench — requirements

**Source:** docs/dforge/specs/2026-11-24-doment-design.md, section 6, epic "Network test bench"; docs/architecture.md, "Module map"
**Covers:** docs/dforge/specs/2026-11-27-network-test-bench-design.md

| # | Item | Assigned | Acceptance | State | Note |
|---|---|---|---|---|---|
| 1 | R10 A scripted test bench runs two or more doment processes on isolated networks with configurable delay, jitter, loss, rate limit and NAT behaviour, gives repeatable results, and runs in CI on this Linux machine. | docs/dforge/plans/2026-11-27-network-test-bench.md | A1-A15, A17, A18, A20-A29 | doing | A18 owed: auto/network-test-bench not pushed (no push consent in the unattended run); the Task 1 CI probe is owed too (probe/bench-ci not pushed) |
| 2 | The test bench and the measurement harness are build-only tools under tools/ (test bench half). | docs/dforge/plans/2026-11-27-network-test-bench.md | A16, A19 | doing | - |
| 3 | t_A19's /proc/$q/cmdline fallback read in tests/build/repository-build-nativeaot.acceptance.sh can print one stray stderr line (gates-declared register row 5, folded in by decision 11) | docs/dforge/plans/2026-11-27-network-test-bench.md | A30 | doing | - |
| 4 | Push probe/bench-ci and run its CI probe on both doment-linux machines (Task 1; the auto run performs no push) | docs/dforge/plans/2026-11-27-network-test-bench.md | - | deferred | auto run: push never performed; branch kept locally at af339e4 |
| 5 | A17: Doment.Bench.Tests finishes in under 120 seconds on this host | - | - | deferred | holds for the bench's own 116 tests (63 s); with the acceptance class QA placed in the project it is 139 tests in 3 min 10 s (research note lines 121-125); gate 5's 2009 s figure predates the acceptance class; owner to choose: raise the budget, or move or filter the acceptance class out of check.sh test |
| 6 | A receiver reaped between NoticeExits and Release is still written and traced delivered | - | - | deferred | window of microseconds (RunLoop.cs:90-91); A28 holds with its 100 ms margin; a check-then-write gap always remains |
