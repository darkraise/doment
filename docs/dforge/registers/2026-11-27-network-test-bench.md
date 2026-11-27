# Network test bench — requirements

**Source:** docs/dforge/specs/2026-11-24-doment-design.md, section 6, epic "Network test bench"; docs/architecture.md, "Module map"
**Covers:** docs/dforge/specs/2026-11-27-network-test-bench-design.md

| # | Item | Assigned | Acceptance | State | Note |
|---|---|---|---|---|---|
| 1 | R10 A scripted test bench runs two or more doment processes on isolated networks with configurable delay, jitter, loss, rate limit and NAT behaviour, gives repeatable results, and runs in CI on this Linux machine. | docs/dforge/plans/2026-11-27-network-test-bench.md | A1-A15, A17, A18, A20-A29 | verify | owner: push auto/network-test-bench (now master) and confirm A18 (CI check job success on both doment-linux machines, skipped: 0; acceptance job success); A17 is row 5 |
| 2 | The test bench and the measurement harness are build-only tools under tools/ (test bench half). | docs/dforge/plans/2026-11-27-network-test-bench.md | A16, A19 | verify | owner: confirm A19 (demo), the docs/architecture.md changes spec section 8 lists; A16 passes |
| 3 | t_A19's /proc/$q/cmdline fallback read in tests/build/repository-build-nativeaot.acceptance.sh can print one stray stderr line (gates-declared register row 5, folded in by decision 11) | docs/dforge/plans/2026-11-27-network-test-bench.md | A30 | done | - |
| 4 | Push probe/bench-ci and run its CI probe on both doment-linux machines (Task 1; the auto run performs no push) | docs/dforge/plans/2026-11-27-network-test-bench.md | - | deferred | auto run: push never performed; branch kept locally at af339e4 |
| 5 | A17: Doment.Bench.Tests finishes in under 120 seconds on this host | - | - | deferred | holds for the bench's own 116 tests (63 s); with the acceptance class QA placed in the project it is 139 tests in 3 min 10 s (research note lines 121-125); gate 5's 2009 s figure predates the acceptance class; owner to choose: raise the budget, or move or filter the acceptance class out of check.sh test |
| 6 | A receiver reaped between NoticeExits and Release is still written and traced delivered | - | - | deferred | window of microseconds (RunLoop.cs:90-91); A28 holds with its 100 ms margin; a check-then-write gap always remains |
| 7 | tools/Doment.Bench/Launch.cs: an uncreatable --out combined with a missing prerequisite exits 4, not 2 (Task 9) | - | - | open | - |
| 8 | tools/Doment.Bench/Prerequisites.cs: .GetAwaiter().GetResult() on the redirected-stream reads has no time limit (Task 9) | - | - | open | - |
| 9 | tools/Doment.Bench/Launch.cs: the timeout path ignores the return values of kill and waitpid and always reports a timeout kill (Task 9) | - | - | open | - |
| 10 | tools/Doment.Bench/Nodes.cs: a namespace step failure drops the real error output (Task 10) | - | - | open | - |
| 11 | tools/Doment.Bench/Nodes.cs: a host booted with ipv6.disable=1 fails every run with exit 5 (Task 10) | - | - | open | - |
| 12 | tools/Doment.Bench/Nodes.cs: sync over async in Run, and two tasks left unawaited on the timeout path (Task 10) | - | - | open | - |
| 13 | tools/Doment.Bench/Nodes.cs: a failed waitpid still marks the node reaped (Status null) (Task 10) | - | - | open | - |
| 14 | tools/Doment.Bench/Nodes.cs: LinkTarget ?? string.Empty for the bench's own namespace hides a failed readlink (Task 10) | - | - | open | - |
| 15 | tools/Doment.Bench/Nodes.cs: Node._reaped is never disposed (Task 10) | - | - | open | - |
| 16 | tools/Doment.Bench/Tun.cs: Tun.Read and Tun.Write have no direct unit test; covered only through end-to-end packet tests (Task 10) | - | - | open | - |
| 17 | tools/Doment.Bench/Launch.cs: the interim run loop exit 3 on stop was never asked for by the brief; check it still matches the spec (Task 10) | - | - | open | - |
| 18 | tools/Doment.Bench/Native.cs: Capture blocks on the output reads after a timeout kill; a grandchild holding the pipe hangs it (Task 11) | - | - | open | - |
| 19 | tools/Doment.Bench/Native.cs: a failing second pipe2 in Capture leaks the first pipe's descriptors (Task 11) | - | - | open | - |
| 20 | tools/Doment.Bench/RunLoop.cs: a counters failure drops the command's stderr and code, null counters break the Contracts rule, and the caught Win32Exception is discarded (Task 11) | - | - | open | - |
| 21 | tools/Doment.Bench/RunLoop.cs: the drained state is not re-checked during the 100 ms settle, so a node exiting then can leave queued packets without a fate line (Task 11) | - | - | open | - |
| 22 | tests/Doment.Bench.Tests/BenchRun.cs: parsed JsonDocument instances are never disposed (Task 11) | - | - | open | - |
| 23 | tests/Doment.Bench.Tests/NodeTests.cs: unused output local in ProbeCommandRuns and unused using System.Text (Task 11) | - | - | open | - |
| 24 | tools/Doment.Bench/RunLoop.cs: a reader that fails returns, and the run continues (Task 11) | - | - | open | - |
| 25 | tools/Doment.Bench/RunLoop.cs: the wake event can lose a read's signal (Task 11) | - | - | open | - |
| 26 | tools/Doment.Bench/RunLoop.cs: a node with a null status is counted as failed, which contradicts the report (Task 11) | - | - | open | - |
| 27 | tools/Doment.Bench/RunLoop.cs: the comment "a reaped node's reads are never run-ended" is wrong since 0c88385 (Task 13) | - | - | open | - |
| 28 | tools/Doment.Bench/RunLoop.cs: on the stop, timeout and device-failure breaks, _loopEnded and MarkRunEnd are set only after the loop, so a read between the break and that lock is routed and never released (Task 13) | - | - | open | - |
| 29 | An unnamed Doment.Bench.Tests test fails intermittently inside tests/build/repository-build.acceptance.sh's check.sh runs; name it with TESTINGPLATFORM_DIAGNOSTIC on its next failure (Task 13) | - | - | open | - |
| 30 | A7, A8 and A27 are proved by router unit tests, not end-to-end probe reflect runs (Task 7, parked) | - | - | deferred | ruling: defensible reading; router unit tests cover mapping, filtering and chaining, RepliesRepeat covers checksums and port naming through real kernels; A7's filtering half cannot be tested end to end |
| 31 | dotnet run as a setpriv-dropped user needs XDG_RUNTIME_DIR unset when the caller is root (Task 1 discovery) | - | - | done | recorded in docs/dforge/research/2026-11-27-bench-ci-probe.md |
| 32 | Build-suite stand-ins copied every tracked file under tools/ (Task 3 discovery) | - | - | done | fixed by amendment A12 |
| 33 | System.Text.Json already reports an unknown property at its own JSON path (Task 4 discovery) | - | - | done | no code needed |
| 34 | The interim non-hang inner path from Task 9 had to be replaced by Task 10 (Task 9 discovery) | - | - | done | replaced in Task 10 |
| 35 | CleanPathDeliversEverything lost packets to sender TUN queue overflow under host load (Task 11 discovery) | - | - | done | fixed with txqueuelen 10000 per node TUN device |
