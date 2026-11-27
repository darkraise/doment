# Network test bench — requirements

**Source:** docs/dforge/specs/2026-11-24-doment-design.md, section 6, epic "Network test bench"; docs/architecture.md, "Module map"
**Covers:** docs/dforge/specs/2026-11-27-network-test-bench-design.md

| # | Item | Assigned | Acceptance | State | Note |
|---|---|---|---|---|---|
| 1 | R10 A scripted test bench runs two or more doment processes on isolated networks with configurable delay, jitter, loss, rate limit and NAT behaviour, gives repeatable results, and runs in CI on this Linux machine. | - | - | open | - |
| 2 | The test bench and the measurement harness are build-only tools under tools/ (test bench half). | - | - | open | - |
| 3 | t_A19's /proc/$q/cmdline fallback read in tests/build/repository-build-nativeaot.acceptance.sh can print one stray stderr line (gates-declared register row 5, folded in by decision 11) | - | - | open | - |
