# Review record: 2026-11-27-network-test-bench

Plan: docs/dforge/plans/2026-11-27-network-test-bench.md
Retained: 2026-11-27

Review depth: full (spec,task-risk:9)
Acceptance QA: complete — 23 pass, 3 fail, 0 flaky, 0 cannot-test, 4 demo
final review lens security — 0 Critical, 0 Important, 0 Minor; fixed 0, rejected 0
final review lens silent-failures — 0 Critical, 1 Important, 0 Minor; fixed 1, rejected 0
final review lens test-quality — 0 Critical, 6 Important, 0 Minor; fixed 5, rejected 1
final review lens code-quality — 0 Critical, 0 Important, 0 Minor; fixed 0, rejected 0; parts lang-bash=0,lang-csharp=0,type-design=0,docs-comments=0
Test ratio: 4372 test / 3955 code lines (4765fdf..c12eee9)
Final review: clean (commits 4765fdf..c12eee9)

## Amendments

## A1 — Task 13
Reason: the **Don't push** commit stages nothing, and the register does not record an owed Task 1 probe.
Cost if wrong: the commit also picks up register edits made before the run, which can be undone.
### Old
````text
Ask the owner with the multiple-choice prompt: "Push the epic branch `auto/network-test-bench` and run CI on the doment-linux pool (re-run the `check` job until both machines have run it)?" Options: **Push and run (Recommended)**, **Don't push**. On **Push and run**: `timeout 120 git push -u origin auto/network-test-bench`, watch with `gh run list --branch auto/network-test-bench` and `gh run view <id> --log` (`timeout 60` each), and re-run (`gh run rerun <id>`) until the `check` job's `Machine name` lines show both `primary` and `secondary-25-10-2028`, with the same five-re-run limit and `BLOCKED: second CI machine not reached` as Task 1. Pass: each machine's `check` job ends `success` with summary lines showing the total Step 4 printed and `skipped: 0`, and the `acceptance` job ends `success`. Record the run URLs, machines, summary lines and the `acceptance` job's duration in a section "Epic branch CI (A18)" of the research note, and the CI gate 5 figure in `docs/dforge/gates.md` and the Gates section. A failing job is a bug: fix it on the branch through dforge:systematic-debugging, and push again only after asking again. On **Don't push**: leave A18 owed, set the register note of row 1 of `docs/dforge/registers/2026-11-27-network-test-bench.md` to say so (`scripts/register set`), commit it (`git commit -m "docs(registers): note A18 owed for the network test bench"`), and continue.
````
### New
````text
Ask the owner with the multiple-choice prompt: "Push the epic branch `auto/network-test-bench` and run CI on the doment-linux pool (re-run the `check` job until both machines have run it)?" Options: **Push and run (Recommended)**, **Don't push**. On **Push and run**: `timeout 120 git push -u origin auto/network-test-bench`, watch with `gh run list --branch auto/network-test-bench` and `gh run view <id> --log` (`timeout 60` each), and re-run (`gh run rerun <id>`) until the `check` job's `Machine name` lines show both `primary` and `secondary-25-10-2028`, with the same five-re-run limit and `BLOCKED: second CI machine not reached` as Task 1. Pass: each machine's `check` job ends `success` with summary lines showing the total Step 4 printed and `skipped: 0`, and the `acceptance` job ends `success`. Record the run URLs, machines, summary lines and the `acceptance` job's duration in a section "Epic branch CI (A18)" of the research note, and the CI gate 5 figure in `docs/dforge/gates.md` and the Gates section. A failing job is a bug: fix it on the branch through dforge:systematic-debugging, and push again only after asking again. On **Don't push** (also the path an unattended run without push consent takes): leave A18 owed, set the register note of row 1 of `docs/dforge/registers/2026-11-27-network-test-bench.md` to say so, and also that the Task 1 CI probe is owed when the ledger holds `Task 1: note: CI probe owed: not pushed` (`scripts/register set`), stage it (`git add docs/dforge/registers/2026-11-27-network-test-bench.md`), commit it (`git commit -m "docs(registers): note A18 owed for the network test bench"`), and continue.
````

## A2 — Task 2
Reason: Tasks 8, 9 and 11 must signal a running bench, and the blocking `BenchProcess` cannot.
Cost if wrong: a small unused helper surface.
### Old
````text
- Produces: Contracts "Command line" (`--help`, usage, exit 2); the two projects every later task adds to; `BenchProcess`, the test helper that starts `dotnet <test output>/doment-bench.dll` with arguments, environment and a timeout, and returns exit code, standard output and standard error.
````
### New
````text
- Produces: Contracts "Command line" (`--help`, usage, exit 2); the two projects every later task adds to; `BenchProcess`, the test helper that starts `dotnet <test output>/doment-bench.dll` with arguments, environment and a timeout, and returns exit code, standard output and standard error; and its background form, which starts the same command and returns a handle with the process's PID, a `Signal(string name)` that runs `kill -<name> <pid>` (the test project has no P/Invoke), and a wait that returns the same result, killing the tree on the timeout as the blocking form does. Task 8 uses the background form for `recv`, and Tasks 9 and 11 use it to signal the outer bench.
````

## A3 — Task 13
Reason: the row's Debug build would otherwise run at the same time as the end-to-end timing tests.
Cost if wrong: the `CliTests` seconds run one at a time with the end-to-end tests.
### Old
````text
- A row that runs `timeout 600 bash tools/bench.sh --help` from the repository root (found by walking up to `doment.slnx`) asserts exit 0 and that standard output is exactly the usage text `doment-bench --help` prints (the build's output went to standard error); fails today because `tools/bench.sh` does not exist.
````
### New
````text
- A row that runs `timeout 600 bash tools/bench.sh --help` from the repository root (found by walking up to `doment.slnx`) asserts exit 0 and that standard output is exactly the usage text `doment-bench --help` prints (the build's output went to standard error); fails today because `tools/bench.sh` does not exist. The `CliTests` class joins collection `EndToEnd`, so the Debug build this row runs never overlaps a timing test.
````

## A4 — Task 4
Reason: `PortRange` is used from Task 4 on, but no task produces it.
Cost if wrong: none.
### Old
````text
- Produces: Contracts "Scenario JSON" and `ScenarioLoader.Load`, `Scenario` records.
````
### New
````text
- Produces: Contracts "Scenario JSON" and `ScenarioLoader.Load`, `Scenario` records, and Contracts' `PortRange` with its default (defined in `Scenario.cs`; Task 7's `PortNames` and `Router` use this type and define no other).
````

## A5 — Task 11
Reason: A13's SIGTERM and SIGKILL teardown is never tested with live nodes.
Cost if wrong: about 2 s of the A17 budget.
### Old
````text
- `RunTests.cs::TimeoutExitsThree` (e2e, A13): a waited node `sleep 30` and `timeoutSeconds` 2; exit 3 within 10 s, the node's state is `running-at-timeout`, and `report.json`'s `exitCode` is 3.
````
### New
````text
- `RunTests.cs::TimeoutExitsThree` (e2e, A13): a waited node `sleep 30` and `timeoutSeconds` 2; exit 3 within 10 s, the node's state is `running-at-timeout`, and `report.json`'s `exitCode` is 3.
- `RunTests.cs::SignalsStopNodes` (e2e, A13, rows: SIGTERM to the outer bench, SIGKILL to the outer bench): a waited node `sleep 30` and a receiver; `BenchRun` starts the bench through `BenchProcess`'s background form and, once a process carrying the run's marker variable has the command line `sleep 30` (polling up to 10 s), sends the row's signal to the outer bench; `BenchRun`'s after-run checks (no marked process alive, the same interfaces) hold within 5 s of the signal. The SIGTERM row exits 3, and its `report.json` has `exitCode` 3 and the `sleep 30` node `stopped`. Provoked: none.
````

## A6 — Task 10
Reason: IPv6 turned off after the link is up lets the kernel emit packets that the router traces as `unsupported`, which breaks A24.
Cost if wrong: three sysctl writes per node.
### Old
````text
1. `Nodes`: `posix_spawn` of the spec section 5 wrapper with `SETSIGDEF` (all signals), an empty `SETSIGMASK`, stdin from a pipe, and stdout and stderr to `nodes/<name>.log`, in working directory `nodes/<name>/`, with the command rewritten and the environment built as Contracts' "Command line" says, plus `DOMENT_BENCH_NODE=<name>`. Then section 5's steps 1 to 4, with the held descriptor path `/proc/<inner pid>/fd/<n>`, a 5-second wait and an `ip link show` check, and `lo` up. It reads `net.ipv4.ip_local_port_range` through `nsenter`, and reaps with `waitpid` on a dedicated thread.
````
### New
````text
1. `Nodes`: `posix_spawn` of the spec section 5 wrapper with `SETSIGDEF` (all signals), an empty `SETSIGMASK`, stdin from a pipe, and stdout and stderr to `nodes/<name>.log`, in working directory `nodes/<name>/`, with the command rewritten and the environment built as Contracts' "Command line" says, plus `DOMENT_BENCH_NODE=<name>`. Then section 5's steps 1 to 4, with the held descriptor path `/proc/<inner pid>/fd/<n>`, a 5-second wait and an `ip link show` check, and `lo` up. Step 3 starts by setting `net.ipv6.conf.all.disable_ipv6`, `net.ipv6.conf.default.disable_ipv6` and `net.ipv6.conf.<dev>.disable_ipv6` to 1 in the node's namespace (through `nsenter`) while the moved device is still down, so it never sends a router solicitation, neighbour discovery or MLD packet that the router would trace as `unsupported`; then the address, the MTU, link up, the default route and `lo` up, in that order (the device route needs the link up). It reads `net.ipv4.ip_local_port_range` through `nsenter`, and reaps with `waitpid` on a dedicated thread.
````

## A7 — Task 1
Reason: the push would carry no probe, no local branch is deleted, and **Don't push** stops the unattended run although the spec stops only on a failed check.
Cost if wrong: a CI incapacity surfaces after the bench is built; only the CI story needs rework.
### Old
````text
Ask the owner with the multiple-choice prompt: "Push the throwaway branch `probe/bench-ci` and run its probe job on the doment-linux pool (re-run until both machines have run it)?" Options: **Push and run (Recommended)**, **Don't push**. On **Don't push**, stop the plan with `BLOCKED: CI probe not pushed`.

- [ ] **Step 4: Run it on both machines**

`git push -u origin probe/bench-ci` (`timeout 120`), then watch with `gh run list --branch probe/bench-ci` and `gh run view <id> --log` (`timeout 60` each). Re-run (`gh run rerun <id>`) until the logs' `Machine name` lines show both `primary` and `secondary-25-10-2028`; after five re-runs that miss one, stop with `BLOCKED: second CI machine not reached` and ask the owner to route a job to it.

- [ ] **Step 5: Record and clean up**

Switch back to the epic branch `auto/network-test-bench` (the branch the execution session works on; Task 1 created `probe/bench-ci` from it) and write the research note there: run URLs, machine per run, every printed line, a verdict per machine, and the `spawn-probe.cs` source with this host's output from the plan's Assumptions. Delete the remote and local throwaway branch (`git push origin --delete probe/bench-ci`). If any check printed `FAIL` on either machine, stop with `BLOCKED: <machine> fails <check>` for the owner's ruling.
````
### New
````text
First commit the probe on the throwaway branch: `git add .github/workflows/ci.yml probe.sh probe.cs && git commit -m "chore(ci): probe runners for the test bench"`. Then ask the owner with the multiple-choice prompt: "Push the throwaway branch `probe/bench-ci` and run its probe job on the doment-linux pool (re-run until both machines have run it)?" Options: **Push and run (Recommended)**, **Don't push**. On **Don't push** (also the path an unattended run without push consent takes): keep the local branch `probe/bench-ci` for the owner to push later; switch back to `auto/network-test-bench`; write the research note there with the `probe.sh` and workflow sources, the `spawn-probe.cs` source with this host's output from the plan's Assumptions, and the verdict `not run: not pushed` for each CI machine; add the line `Task 1: note: CI probe owed: not pushed` to the plan's ledger (`.dforge/sdd/2026-11-27-network-test-bench/progress.md`); skip Steps 4 and 5, do Step 6, and continue with Task 2.

- [ ] **Step 4: Run it on both machines**

`git push -u origin probe/bench-ci` (`timeout 120`), then watch with `gh run list --branch probe/bench-ci` and `gh run view <id> --log` (`timeout 60` each). Re-run (`gh run rerun <id>`) until the logs' `Machine name` lines show both `primary` and `secondary-25-10-2028`; after five re-runs that miss one, stop with `BLOCKED: second CI machine not reached` and ask the owner to route a job to it.

- [ ] **Step 5: Record and clean up**

Switch back to the epic branch `auto/network-test-bench` (the branch the execution session works on; Task 1 created `probe/bench-ci` from it) and write the research note there: run URLs, machine per run, every printed line, a verdict per machine, and the `spawn-probe.cs` source with this host's output from the plan's Assumptions. Delete the remote and local throwaway branch (`timeout 120 git push origin --delete probe/bench-ci`, then `git branch -D probe/bench-ci`). If any check printed `FAIL` on either machine, stop with `BLOCKED: <machine> fails <check>` for the owner's ruling.
````

## A8 — Task 5
Reason: concatenated raw UTF-8 makes distinct identities feed FNV-1a the same bytes.
Cost if wrong: none.
### Old
````text
2. `Fate`: combine inputs with FNV-1a 64 over their UTF-8 bytes and the integers, then SplitMix64; the loss draw compares `value / 2^64` with `lossPercent / 100`; the jitter draw maps to a uniform integer in [−jitter, +jitter] µs.
````
### New
````text
2. `Fate`: combine inputs with FNV-1a 64 over each string's UTF-8 bytes preceded by its byte length as a 4-byte little-endian integer, and each integer as 8 little-endian bytes, so no two different input lists feed the same bytes (`("ab","c")` and `("a","bc")` would otherwise collide), then SplitMix64; the loss draw compares `value / 2^64` with `lossPercent / 100`; the jitter draw maps to a uniform integer in [−jitter, +jitter] µs.
````

## A9 — Task 9
Reason: the crash test cannot pass for a PID 1, the 13 s bound always fails, the 1 s signal timing races the prerequisite check, and the `--out` rows pass against Task 2's stub.
Cost if wrong: a looser upper bound and a polling wait of up to 10 s.
### Old
````text
- `LaunchTests.cs::UsageErrorsExitTwo` (e2e, A11's `run` rows): an existing `--out` directory, and an `--out` path under a regular file (`<tmpfile>/out`, which fails for root too), each exit 2 with standard error naming `--out`; a scenario with an unknown property `colour` on node 0 exits 2 naming `$.nodes[0].colour`; a scenario whose node command is `probe recv --port 40000 --out r.tsv` exits 2 naming `$.nodes[0].command`. No row creates `<out>/nodes`.
- `LaunchTests.cs::InnerCrashExitsSix` (e2e): `DOMENT_BENCH_TEST_INNER=crash` gives exit 6 and `inner bench ended by signal 9`.
- `LaunchTests.cs::HungInnerIsKilled` (e2e): `timeoutSeconds` 3 and `DOMENT_BENCH_TEST_INNER=hang` give exit 6 and `inner bench killed after timeout` within 13 s of the start.
- `LaunchTests.cs::SignalsTearDown` (e2e, rows: SIGTERM to the outer bench, SIGKILL to the outer bench, both with `hang`, each sent 1 s after the start): within 5 s no process whose `/proc/<pid>/environ` holds the test's unique marker variable is alive, and `ip -o link` in the test's namespace lists the same interfaces as before. The SIGTERM row exits 3 and has written a `report.json` whose `exitCode` is 3.
````
### New
````text
- `LaunchTests.cs::UsageErrorsExitTwo` (e2e, A11's `run` rows): an existing `--out` directory, and an `--out` path under a regular file (`<tmpfile>/out`, which fails for root too), each exit 2 with standard error naming `--out` and the given path (the usage line names only `--out`, so Task 2's stub fails these rows); a scenario with an unknown property `colour` on node 0 exits 2 naming `$.nodes[0].colour`; a scenario whose node command is `probe recv --port 40000 --out r.tsv` exits 2 naming `$.nodes[0].command`. No row creates `<out>/nodes`.
- `LaunchTests.cs::InnerCrashExitsSix` (e2e): with `DOMENT_BENCH_TEST_INNER=hang`, started through `BenchProcess`'s background form, the test waits up to 10 s for the inner bench (a process whose `/proc/<pid>/environ` holds the test's unique marker variable and whose `/proc/<pid>/cmdline` holds the word `inner` and not `--check`) and sends it SIGKILL from the test's own namespace (`kill -KILL <pid>`; a signal from inside the inner bench's namespace cannot kill its PID 1); exit 6 and `inner bench ended by signal 9`.
- `LaunchTests.cs::HungInnerIsKilled` (e2e): `timeoutSeconds` 3 and `DOMENT_BENCH_TEST_INNER=hang` give exit 6 and `inner bench killed after timeout`, the outer bench exiting no earlier than 13 s and no later than 18 s after the test started it (the kill falls 13 s after the launch, which follows the prerequisite check).
- `LaunchTests.cs::SignalsTearDown` (e2e, rows: SIGTERM to the outer bench, SIGKILL to the outer bench, both with `hang`, each sent through `BenchProcess`'s background form once the inner bench is running, found as in `InnerCrashExitsSix`): within 5 s no process whose `/proc/<pid>/environ` holds the test's unique marker variable is alive, and `ip -o link` in the test's namespace lists the same interfaces as before. The SIGTERM row exits 3 and has written a `report.json` whose `exitCode` is 3.
````

## A10 — Task 12
Reason: spec section 8 requires `DOMENT_CI_TUN` in the qa suite's stand-in `PATH` setup, and the plan omits it.
Cost if wrong: one exported variable and a temporary file.
### Old
````text
- verify cases (integration, a row each for a stand-in tree lacking `ip`, `unshare`, `nsenter`, `setpriv`): `build/ci.sh verify` exits non-zero with `::error::iproute2 is missing on the runner; ...` or `::error::util-linux is missing on the runner; ...`; a row with `DOMENT_CI_TUN=/nonexistent/tun`: an annotation naming `/nonexistent/tun`. Fails today because `verify` checks none of them. `DOMENT_CI_TUN` joins the suite's `unset` line, and the qa suite's stand-in `PATH` gains the four tool stubs.
````
### New
````text
- verify cases (integration, a row each for a stand-in tree lacking `ip`, `unshare`, `nsenter`, `setpriv`): `build/ci.sh verify` exits non-zero with `::error::iproute2 is missing on the runner; ...` or `::error::util-linux is missing on the runner; ...`; a row with `DOMENT_CI_TUN=/nonexistent/tun`: an annotation naming `/nonexistent/tun`. Fails today because `verify` checks none of them. `DOMENT_CI_TUN` joins the suite's `unset` line, and the qa suite's stand-in `PATH` setup gains the four tool stubs and sets `DOMENT_CI_TUN` to a stand-in file it creates, which opens read-write (spec section 8), so the qa suite's `verify` runs never depend on the host's `/dev/net/tun`.
````

## A11 — Header
Reason: a PID 1 cannot kill itself with SIGKILL from inside its own PID namespace, so `crash` cannot work.
Cost if wrong: one test hook fewer.
### Old
````text
**Environment variables:** `DOMENT_BENCH_TUN` (TUN device path, tests only; default `/dev/net/tun`); `DOMENT_BENCH_NODE` (the node's name, set by the inner bench in each node's environment; the probe's tag); `DOMENT_BENCH_TEST_INNER` (tests only: `hang` makes the inner bench start no node and never end on its own, ignoring `timeoutSeconds`, while still handling `stop` by writing `report.json` and exiting 3; `crash` makes it kill itself with SIGKILL); `DOMENT_CI_TUN` (the device `build/ci.sh verify` opens; default `/dev/net/tun`).
````
### New
````text
**Environment variables:** `DOMENT_BENCH_TUN` (TUN device path, tests only; default `/dev/net/tun`); `DOMENT_BENCH_NODE` (the node's name, set by the inner bench in each node's environment; the probe's tag); `DOMENT_BENCH_TEST_INNER` (tests only: `hang` makes the inner bench start no node and never end on its own, ignoring `timeoutSeconds`, while still handling `stop` by writing `report.json` and exiting 3; it has no other value: the inner bench is PID 1 of its namespace, and the kernel ignores a SIGKILL sent to it from inside that namespace, so A26's signal case kills it from the test); `DOMENT_CI_TUN` (the device `build/ci.sh verify` opens; default `/dev/net/tun`).
````

## A12 — Task 3
Reason: Task 2's tracked `tools/Doment.Bench/` enters every stand-in that copies `tools`, and that breaks A25, which Step 4 must pass.
Cost if wrong: a later stand-in case that needs a file in a `tools/` subdirectory fails visibly and gets one more pathspec.
### Old
````text
- Modify: `tests/build/repository-build.acceptance.sh` (`A3_ROWS`, the test-project exemption and linux assertion in its module map case, `A19_NAMES`, its portable case)
- Modify: `tests/build/repository-build-nativeaot.acceptance.sh` (`proj_path`, `projects_all`, the project count and "ten projects" descriptions, the linux-project count, its portable case, t_A19's `/proc/$q/cmdline` read)
- Modify: `docs/architecture.md` (Module map row for `Doment.Bench`, Kind `Linux-bound`)

**Interfaces:**
- Consumes: Task 2's two projects.
- Produces: none

**Items:** 3

**Depends on:** Task 2

**Evaluation:** files 1 - spec 2 - coupling 1 - risk 1 = 5

- [ ] **Step 1: Write the failing test**

Task 2 added two projects, so the build suites' pinned values are already wrong: their unedited cases are this task's red state, and Step 3 updates them. The one new check:

- `tests/build/repository-build-nativeaot.acceptance.sh::t_A19` (integration, A30): a new check starts `sleep 0`, waits for it, then calls `proc_cmdline <that pid>` with standard error captured to a file, and asserts the file is empty and the call printed nothing; fails today because `proc_cmdline` does not exist (bash prints `proc_cmdline: command not found`), and with the read inlined as today it prints `No such file or directory`.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 3600 bash tests/build/repository-build.acceptance.sh '^A3$'` and `timeout 3600 bash tests/build/repository-build-nativeaot.acceptance.sh '^A(2|19)$'`
Expected: FAIL — `t_A3` on the project list (12 projects listed, rows for `Doment.Bench` missing) and the linux-project assertion; `t_A2` on the project count (12, expected 10); `t_A19`'s new check on its standard-error line.

- [ ] **Step 3: Implement**

1. `tests/build/repository-build.acceptance.sh`: `A3_ROWS` gain `tools/Doment.Bench/Doment.Bench.csproj|` and `tests/Doment.Bench.Tests/Doment.Bench.Tests.csproj|Doment.Bench.csproj`; the module map case's test-project exemption maps `Doment.Bench.Tests` to `linux` beside `Doment.Core.Tests` as `portable`, and its linux-project assertion becomes `Doment.Agent Doment.Bench Doment.Bench.Tests`; `A19_NAMES` gains `Doment\.Bench\.Tests` and `doment-bench`; the portable case gains `hasnt '^check: portable Doment\.Bench'`.
2. `tests/build/repository-build-nativeaot.acceptance.sh`: the project count 10 becomes 12 and each "ten projects" description says twelve; the linux-project count 1 becomes 3, naming `Doment.Agent`, `Doment.Bench`, `Doment.Bench.Tests`; `proj_path` resolves `Bench` to `tools/Doment.Bench/Doment.Bench.csproj` and `Bench.Tests` to `tests/Doment.Bench.Tests/Doment.Bench.Tests.csproj`, and `projects_all` lists both; t_A3's `want` map gains `[Bench]="" [Bench.Tests]="Doment.Bench"`; the linux-count loop's note exemption `[[ $p != Agent ]]` becomes `[[ $p != Agent && $p != Bench && $p != Bench.Tests ]]`; the "DomentPlatform equals the module map's Kind" loop resolves a name under `tools/` as well as `src/` (the anchor line `[[ -f $REPO_ROOT/src/$name/$name.csproj ]] || continue`), so the new row is checked; the portable case gains the same `hasnt` line.
3. Add a function `proc_cmdline <pid>` beside `qa_procs` that prints the process's command line with NULs as spaces and sends bash's own redirection error to `/dev/null`: `{ tr '\0' ' ' < "/proc/$1/cmdline"; } 2>/dev/null`. t_A19's read (the anchor line `[[ -n $cs ]] || cs=$(qa_procs "$mark" | while read -r q; do tr ...`) calls `proc_cmdline "$q"` instead.
4. Add the Module map row after the last `src/` row, in the table's columns (Project, Holds, References, Kind, First built): ``| `Doment.Bench` | The network test bench `doment-bench`, a build-only tool: scenario runner, seeded router, NAT model and probe commands | - | Linux-bound | M1 |``.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 3600 bash tests/build/repository-build.acceptance.sh` and `timeout 3600 bash tests/build/repository-build-nativeaot.acceptance.sh`
Expected: PASS, every case; the NativeAOT suite's output holds no line containing `/cmdline`.

- [ ] **Step 5: Commit**

```bash
git add tests/build/repository-build.acceptance.sh tests/build/repository-build-nativeaot.acceptance.sh docs/architecture.md
````
### New
````text
- Modify: `tests/build/repository-build.acceptance.sh` (`A3_ROWS`, the test-project exemption and linux assertion in its module map case, `A19_NAMES`, its portable case)
- Modify: `tests/build/repository-build-nativeaot.acceptance.sh` (`proj_path`, `projects_all`, the project count and "ten projects" descriptions, the linux-project count, its portable case, t_A19's `/proc/$q/cmdline` read)
- Modify: `docs/architecture.md` (Module map row for `Doment.Bench`, Kind `Linux-bound`)
- Modify: `tests/build/run.sh` (`new_doment_repo`'s stand-in copy pathspec)
- Modify: `tests/build/architecture-decisions.acceptance.sh` (`mk_doment`'s stand-in copy pathspec)

**Interfaces:**
- Consumes: Task 2's two projects.
- Produces: none

**Items:** 3

**Depends on:** Task 2

**Evaluation:** files 1 - spec 2 - coupling 1 - risk 1 = 5

- [ ] **Step 1: Write the failing test**

Task 2 added two projects, so the build suites' pinned values are already wrong: their unedited cases are this task's red state, and Step 3 updates them. This includes the stand-in repositories that `tests/build/run.sh` and `tests/build/architecture-decisions.acceptance.sh` build by copying `tools`, which now carry `tools/Doment.Bench/` and so count one project too many (the NativeAOT suite's A25 runs both scripts). The one new check:

- `tests/build/repository-build-nativeaot.acceptance.sh::t_A19` (integration, A30): a new check starts `sleep 0`, waits for it, then calls `proc_cmdline <that pid>` with standard error captured to a file, and asserts the file is empty and the call printed nothing; fails today because `proc_cmdline` does not exist (bash prints `proc_cmdline: command not found`), and with the read inlined as today it prints `No such file or directory`.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 3600 bash tests/build/repository-build.acceptance.sh '^A3$'` and `timeout 3600 bash tests/build/repository-build-nativeaot.acceptance.sh '^A(2|19)$'`
Expected: FAIL — `t_A3` on the project list (12 projects listed, rows for `Doment.Bench` missing) and the linux-project assertion; `t_A2` on the project count (12, expected 10); `t_A19`'s new check on its standard-error line.

- [ ] **Step 3: Implement**

1. `tests/build/repository-build.acceptance.sh`: `A3_ROWS` gain `tools/Doment.Bench/Doment.Bench.csproj|` and `tests/Doment.Bench.Tests/Doment.Bench.Tests.csproj|Doment.Bench.csproj`; the module map case's test-project exemption maps `Doment.Bench.Tests` to `linux` beside `Doment.Core.Tests` as `portable`, and its linux-project assertion becomes `Doment.Agent Doment.Bench Doment.Bench.Tests`; `A19_NAMES` gains `Doment\.Bench\.Tests` and `doment-bench`; the portable case gains `hasnt '^check: portable Doment\.Bench'`.
2. `tests/build/repository-build-nativeaot.acceptance.sh`: the project count 10 becomes 12 and each "ten projects" description says twelve; the linux-project count 1 becomes 3, naming `Doment.Agent`, `Doment.Bench`, `Doment.Bench.Tests`; `proj_path` resolves `Bench` to `tools/Doment.Bench/Doment.Bench.csproj` and `Bench.Tests` to `tests/Doment.Bench.Tests/Doment.Bench.Tests.csproj`, and `projects_all` lists both; t_A3's `want` map gains `[Bench]="" [Bench.Tests]="Doment.Bench"`; the linux-count loop's note exemption `[[ $p != Agent ]]` becomes `[[ $p != Agent && $p != Bench && $p != Bench.Tests ]]`; the "DomentPlatform equals the module map's Kind" loop resolves a name under `tools/` as well as `src/` (the anchor line `[[ -f $REPO_ROOT/src/$name/$name.csproj ]] || continue`), so the new row is checked; the portable case gains the same `hasnt` line.
3. Add a function `proc_cmdline <pid>` beside `qa_procs` that prints the process's command line with NULs as spaces and sends bash's own redirection error to `/dev/null`: `{ tr '\0' ' ' < "/proc/$1/cmdline"; } 2>/dev/null`. t_A19's read (the anchor line `[[ -n $cs ]] || cs=$(qa_procs "$mark" | while read -r q; do tr ...`) calls `proc_cmdline "$q"` instead.
4. Add the Module map row after the last `src/` row, in the table's columns (Project, Holds, References, Kind, First built): ``| `Doment.Bench` | The network test bench `doment-bench`, a build-only tool: scenario runner, seeded router, NAT model and probe commands | - | Linux-bound | M1 |``.
5. In `tests/build/run.sh` (`new_doment_repo`, the `git -C "$REPO_ROOT" ls-files --cached --others --exclude-standard -- build external tools` line) and `tests/build/architecture-decisions.acceptance.sh` (`mk_doment`, the `git -C "$REPO_ROOT" ls-files -- Directory.Build.props ... build external tools docs/third-party-exceptions.md` line), replace the pathspec `tools` with `':(glob)tools/*'`, so a stand-in gets only the files directly under `tools/` (it needs `tools/framework.sh`) and no project under `tools/`.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 3600 bash tests/build/repository-build.acceptance.sh` and `timeout 3600 bash tests/build/repository-build-nativeaot.acceptance.sh`
Expected: PASS, every case (the NativeAOT suite's A25 runs `tests/build/run.sh` and `tests/build/architecture-decisions.acceptance.sh`, so it covers item 5); the NativeAOT suite's output holds no line containing `/cmdline`.

- [ ] **Step 5: Commit**

```bash
git add tests/build/repository-build.acceptance.sh tests/build/repository-build-nativeaot.acceptance.sh docs/architecture.md tests/build/run.sh tests/build/architecture-decisions.acceptance.sh
````

## A13 — Acceptance A24
Reason: a receiver's socket closes before the bench reaps its process, so packets released in that window count as `delivered` (spec section 5) and the node's kernel answers each with an ICMP port-unreachable, which the router traces as a port-less `unsupported` line that A24 forbade. Owner ruling 2026-11-29.
Cost if wrong: an unprovoked ICMP or later fragment no longer fails an end-to-end test; a15 still asserts the provoked ones.
### Old
````text
A24. [test, neg, high] With `lossPercent` 0 and no rate limit, no packet in any end-to-end test's trace has a fate other than `delivered`, `node-exited` or `run-ended`, or a fate the test provokes on purpose (`no-route`, `hairpin`, `unsupported`, `filtered`).
````
### New
````text
A24. [test, neg, high] With `lossPercent` 0 and no rate limit, no packet in any end-to-end test's trace has a fate other than `delivered`, `node-exited` or `run-ended`, an `unsupported` line without ports (ICMP or a later fragment), or a fate the test provokes on purpose (`no-route`, `hairpin`, `unsupported`, `filtered`).
````

## A14 — Spec section 8 and A18
Reason: both CI machines refuse unprivileged user namespaces (`kernel.apparmor_restrict_unprivileged_userns` 1, CI run 46281786086), and the owner keeps that setting rather than loosen it. Owner ruling 2026-11-30: skip the bench-starting tests on CI, under a variable only `build/ci.sh` sets, with a warning.
Cost if wrong: CI no longer exercises the bench on those machines; a bench regression shows only in gate 2 and gate 5 on this host.
### Old
````text
When a prerequisite is missing, an end-to-end test fails with the bench's exit-4 message; it is never skipped, so CI
cannot pass while the bench is unexercised.

A18. [demo, high] ... On each, its log's test summary lines show the expected total and `skipped: 0`. The `acceptance` job ends `success`.
````
### New
````text
When a prerequisite is missing, an end-to-end test fails with the bench's exit-4 message, except under
`DOMENT_BENCH_SKIP_UNAVAILABLE=1`, which only `build/ci.sh` sets: there, one probe run per test process decides, and
every test that starts the bench is skipped with the probe's exit-4 message, and the `check` job prints a
`::warning::` with the skipped count. On this host nothing sets the variable, so gate 2 and gate 5 cannot pass while
the bench is unexercised.

A18. [demo, high] ... On each, its log's test summary lines show the expected total and `skipped: 0`, or, on a machine that refuses the bench's namespaces, the bench-starting tests as skipped with the skip warning in the log. The `acceptance` job ends `success`.
````
