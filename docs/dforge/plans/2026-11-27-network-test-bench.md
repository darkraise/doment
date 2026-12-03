# Network test bench Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: dforge:executing-plans. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Build `doment-bench`, a build-only tool under `tools/` that runs processes in isolated network namespaces behind a seeded user-space router with delay, jitter, loss, rate limits and the RFC 4787 NAT model, and run its tests in gate 2 on this host and both CI machines.

**Architecture:** An outer bench launches an inner bench as PID 1 of an unprivileged user, network, PID and mount namespace (`setpriv --pdeathsig KILL -- unshare ...`). The inner bench starts each node in a network namespace of its own with a TUN device, and routes every IPv4/UDP packet through pure, clock-driven units: Scenario, Packet, Fate, Queue, Nat, Router and Trace. Only Launch, Nodes and the run loop touch the operating system.

**Tech Stack:** C# on .NET 10 (SDK 10.0.404), `System.Text.Json` source generation, P/Invoke to libc (TUN `ioctl`, `posix_spawn`, `waitpid`), util-linux (`unshare`, `nsenter`, `setpriv`), iproute2 (`ip`), xUnit v3 on Microsoft Testing Platform, bash.

**Spec:** docs/dforge/specs/2026-11-27-network-test-bench-design.md

**Execution:** inline — `claude --model opus --effort high` — the highest task total is 8 (Tasks 9, 10, 11, risk 3), and the floor row for 6 to 8 is opus/high

**Parallelism:** sequential — inline execution

**Task check:** none — full suite every 3 tasks

**Integration check:** `bash build/check.sh && bash build/ci.sh acceptance`

**CI:** `.github/workflows/ci.yml` — platforms: self-hosted doment-linux — local: `bash build/ci.sh check`; `bash build/ci.sh acceptance` — uncovered: none

**Worktree setup:** `bash tools/framework.sh sync && dotnet tool restore`

**Plan review:** 2026-11-27 — dforge:judge-opus — executability 13 / coherence 12 / coverage 17 / assumptions 14 (round 2)

## Global Constraints

- Both projects target `net10.0`, inherit `build/Doment.Conventions.props` (warnings as errors, `latest-recommended` analysis, code style in the build), and pass the CSharpier 1.2.6 format check every build runs (`dotnet csharpier format <files>` before committing).
- `Doment.Bench` references no project and no package. `Doment.Bench.Tests` uses only `xunit.v3` and `Microsoft.Testing.Extensions.TrxReport` at `$(XunitV3Version)` and `$(TestingPlatformVersion)`, like `tests/Doment.Core.Tests`. No new row in `docs/third-party-exceptions.md`.
- `Doment.Bench` does not set `PublishAot`; both projects are `linux` in `build/Doment.Platform.targets`.
- IPv4 and UDP only; every other packet is `unsupported` (spec section 1).
- The fate generator is SplitMix64 written in the bench; never `System.Random` or `HashCode` (spec section 6).
- End-to-end tests never skip: a missing prerequisite fails them with the bench's exit-4 message (spec section 8).
- End-to-end tests live in one xUnit collection, `EndToEnd`, defined with `DisableParallelization = true`.
- Every text file LF. Bash scripts start `#!/usr/bin/env bash` and `set -uo pipefail`, as `tests/build` scripts do; every `tests/build/*.acceptance.sh` keeps its `unset` line naming `DOMENT_GATE_PIN_ON_MASTER`.
- Every test, build and network command run during execution has an explicit timeout.

## Contracts

**Command line** (spec sections 5 and 7):

- `doment-bench run <scenario.json> --out <dir> [--seed <n>]`; `doment-bench probe send|recv|echo|reflect ...`; `doment-bench --help` prints usage to standard output and exits 0; any other argument list prints usage to standard error and exits 2. The usage text's first line is `usage: doment-bench run <scenario.json> --out <dir> [--seed <n>]`.
- `doment-bench inner ...` is the internal entry of the inner bench; it is not in the usage text.
- Exit codes, in precedence order: 2 usage or scenario error (including an existing or uncreatable `--out`), 4 missing prerequisite (both before any node starts); 5 node setup failed; 3 stopped or timed out; 1 a node exited non-zero; 0 otherwise; 6 from the outer bench when the inner bench ended by a signal, with a code outside 0 to 5, or was killed `timeoutSeconds` + 10 s after the launch. The outer bench prints one of `inner bench ended by signal <n>`, `inner bench exited <code>`, `inner bench killed after timeout`.
- `bash tools/bench.sh <arguments>` works from any directory (it resolves paths from the script's own location, `$(dirname "$0")/..`); it runs `timeout 600 dotnet build tools/Doment.Bench/Doment.Bench.csproj -c Debug -nologo -v q` with its standard output and error both sent to the script's standard error (exit 1 with the build's output when it fails), then `exec dotnet tools/Doment.Bench/bin/Debug/net10.0/doment-bench.dll "$@"`. The script's standard output is the bench's alone.
- The bench re-executes itself as `Environment.ProcessPath`, followed by the entry assembly's path when the process path is the `dotnet` host.
- A node command whose first word is `probe` is rewritten to the bench's own path (as above) followed by `probe` and the remaining words. Every node runs with the inner bench's environment plus the node's scenario `env`, `env` winning on a clash.

**Stopping nodes:** to stop a node, the inner bench sends SIGTERM to its process, waits up to 2 s for the reap, then sends SIGKILL. A node stopped this way has state `stopped` whatever its exit status, except that a node still running when `timeoutSeconds` passed has state `running-at-timeout`; a stopped node's exit status never makes the run exit 1. The inner bench stops nodes at the end of a run (after the drain, plus a 100 ms settle so datagrams already written to a device reach their socket), on `stop`, at `timeoutSeconds`, and after a setup failure. When the inner bench exits, the kernel ends whatever is left in its PID namespace.

**Environment variables:** `DOMENT_BENCH_TUN` (TUN device path, tests only; default `/dev/net/tun`); `DOMENT_BENCH_NODE` (the node's name, set by the inner bench in each node's environment; the probe's tag); `DOMENT_BENCH_TEST_INNER` (tests only: `hang` makes the inner bench start no node and never end on its own, ignoring `timeoutSeconds`, while still handling `stop` by writing `report.json` and exiting 3; `crash` makes it kill itself with SIGKILL); `DOMENT_CI_TUN` (the device `build/ci.sh verify` opens; default `/dev/net/tun`).

**Output files** under `--out <dir>`: `trace.jsonl`, `report.json`, `nodes/<name>.log`, and each node's working directory `nodes/<name>/`. Fates are exactly `delivered`, `loss`, `queue`, `filtered`, `hairpin`, `no-route`, `unsupported`, `node-exited`, `run-ended`.

- `trace.jsonl` packet line: spec section 7's object, keys in this order: `t`, `queue`, `node`, `id`, `flow`, `seq`, `bytes`, `fate`, `delayUs`. Router drops carry `"queue":"router"` and no `delayUs`; a packet without ports has `flow` `<src>><dst>` (addresses only) and no `seq`; `loss` and `queue` lines carry no `delayUs`. Mapping line: `{"t":<µs>,"nat":"<name>","mapping":"created|expired","inside":"<addr:port>","outside":"<addr:port>","destination":"<addr:port>|<addr>|*"}`, the destination at the mapping type's precision (`*` for endpoint-independent); `t` of an expiry is the expiry time (last outbound packet plus the timeout), not the time it was noticed.
- `report.json`: `{"seed":<n>,"scenarioSha256":"<64 lowercase hex>","exitCode":<n>,"setupFailure":null|{"node","step","command","stderr"},"nodes":[...],"queues":[...]}`. Each `nodes` entry, in scenario order: `{"name","state":"exited|stopped|running-at-timeout","exitCode":<n>|null,"startUs","endUs"|null,"counters":{"tunTxDropped","rcvbufErrors","sndbufErrors","inCsumErrors","noPorts"}|null}` (`exitCode` is set only for `exited`; `counters` is null only when the node never got a namespace; amended 2026-12-03 (owner, bench register row 20): or when its counters could not be read, with the cause on standard error). Each `queues` entry, ordered by name with ordinal comparison and `router` last: `{"queue":"<attachment>/<up|down>"|"router","fates":{"<fate>":{"packets":<n>,"bytes":<n>}},"delayUs":{"p50","p99"}|null,"latenessUs":{"p50","p99"}|null}`; `fates` lists only fates that occurred; the router entry's percentiles are null, as are a queue's with no released packet.
- Percentiles are nearest-rank: for n sorted values, pX is the value at 1-based rank ⌈X·n/100⌉.

**Probe formats** (spec section 7):

- Payload, big-endian: bytes 0-3 ASCII `DBP1`; byte 4 kind (0 data, 1 reflect reply); bytes 5-12 sequence (int64); bytes 13-20 send time in µs (int64, `Stopwatch` ticks converted, taken just before the send call); byte 21 tag length L; then L UTF-8 bytes of the sender's node name (from `DOMENT_BENCH_NODE`, which the inner bench sets for each node, else the host name); for kind 1, then 4 bytes IPv4 address and 2 bytes port of the source the reflector saw. Zero padding up to `--size` UDP payload bytes (default 64; a `--size` below the header length is exit 2). `echo` returns the datagram unchanged; `reflect` returns kind 1 with the request's sequence, send time and tag, from the port the request arrived on.
- Output files are tab-separated, one line per datagram, `\n` endings. `send` writes `sent<TAB><seq><TAB><sendUs><TAB><to addr:port>` for each packet sent and `recv<TAB><seq><TAB><sendUs><TAB><recvUs><TAB><from addr:port><TAB><reported addr:port or ->` for each datagram received. `recv` writes `<from addr:port><TAB><tag><TAB><seq><TAB><sendUs><TAB><recvUs>`. A datagram without the `DBP1` header is recorded with `-` for each field it lacks. `echo` and `reflect` write no file.
- `recv` runs until SIGTERM; on SIGTERM it reads what is already queued on its socket, flushes its file and exits 0. `send` exits 0 after its last packet plus `--listen-ms`; on SIGTERM it flushes and exits 0. `echo` and `reflect` exit 0 on SIGTERM.

**Scenario JSON:** spec section 4, verbatim (properties `seed`, `timeoutSeconds` (default 60), `networks[]{name,subnet}`, `nats[]{name,inside,outside,address,type|mapping+filtering,ports,mappingTimeoutSeconds,insideUp,insideDown,outsideUp,outsideDown}`, `nodes[]{name,network,address,command,env,wait,up,down}`, profiles `{delayMs,jitterMs,lossPercent,rateKbps,queueBytes}`). Node and NAT names share one namespace and are unique across both; network names are unique among networks.

**Internal C# API** (namespace `Doment.Bench`, `internal`, with `InternalsVisibleTo("Doment.Bench.Tests")`):

- `interface IBenchClock { long NowMicroseconds { get; } }`; `MonotonicClock : IBenchClock` (Stopwatch based); tests use their own manual clock.
- `static class ScenarioLoader { static ScenarioResult Load(string json); }` where `ScenarioResult` is either `Scenario` (immutable records `Scenario`, `NetworkSpec`, `NatSpec`, `NodeSpec`, `QueueProfile`) or `ScenarioError(string JsonPath, string Message)`. `NatSpec` exposes resolved `Mapping` and `Filtering` of enum `NatBehaviour { EndpointIndependent, AddressDependent, AddressAndPortDependent }` and `PortPolicy { Preserve, Random }`.
- `readonly record struct PacketIdentity(string Node, string SourceName, string DestinationName, long Sequence)`.
- `static class Fate { ulong Draw(ulong seed, string queue, PacketIdentity id, int draw); ulong PortDraw(ulong seed, string nat, string key, int attempt); }`.
- `static class Packet { PacketView Parse(ReadOnlySpan<byte> ip); void RewriteSource(Span<byte> ip, IPEndPoint to); void RewriteDestination(Span<byte> ip, IPEndPoint to); }` — `PacketView` gives `IsUdp`, `IsFragment`, `Source`, `Destination` (`IPEndPoint`, port 0 when absent), `Length`; rewrites update the IPv4 and UDP checksums.
- `sealed class BenchQueue(string name, QueueProfile profile, ulong seed)` with `QueueOutcome Offer(PacketIdentity id, int bytes, long nowUs)`; `QueueOutcome` is `Lost`, `Overflowed`, or `Scheduled(long releaseUs, long delayUs)`.
- `sealed class NatTable(NatSpec spec, ulong seed)` with `NatOutbound? Outbound(IPEndPoint inside, IPEndPoint destination, string portKey, long nowUs)` (`readonly record struct NatOutbound(IPEndPoint Outside, MappingRecord? Created)`; it creates or refreshes the mapping), `IPEndPoint? Inbound(IPEndPoint source, int outsidePort, long nowUs)` (null means `filtered`; it does not refresh), `IPEndPoint? TryFindMapping(int outsidePort)` (the inside endpoint of a live mapping holding that port, with no filtering and no refresh; for destination naming), `IReadOnlyList<MappingRecord> Expire(long nowUs)` (removes and returns every mapping whose last outbound packet is `mappingTimeoutSeconds` or more before `nowUs`). When no outside port is free (Task 6), `Outbound` returns `null` and the router drops the packet as `no-route`.
- `sealed record MappingRecord(long TimeUs, string Nat, string Event, IPEndPoint Inside, IPEndPoint Outside, string Destination)`; `Event` is `created` or `expired`; `Destination` is the mapping line's `destination` string.
- `sealed record TraceRecord(long TimeUs, string Queue, string Node, string Id, string Flow, long? Seq, int Bytes, string Fate, long? DelayUs)`.
- `interface ITraceSink { void Packet(TraceRecord r); void Mapping(MappingRecord r); void Lateness(string queue, long latenessUs); }`; `TraceWriter : ITraceSink` writes `trace.jsonl` and ignores `Lateness`; `ReportBuilder : ITraceSink` accumulates fate counts, bytes, delays and lateness, takes `AddNode(NodeReport n)` (`sealed record NodeReport(string Name, string State, int? ExitCode, long StartUs, long? EndUs, NodeCounters? Counters)`, `sealed record NodeCounters(long TunTxDropped, long RcvbufErrors, long SndbufErrors, long InCsumErrors, long NoPorts)`) and `SetupFailure(string node, string step, string command, string stderr)`, and writes `report.json` with `Write(string path, ulong seed, string scenarioSha256, int exitCode)`; `TeeSink(params ITraceSink[] sinks)` forwards every call to each.
- `readonly record struct PortRange(int Low, int High)`; the default is `new(32768, 60999)`.
- `sealed class Router(Scenario s, ulong seed, IBenchClock clock, ITraceSink sink, IReadOnlyDictionary<string, PortRange> ephemeral)` (`ephemeral` maps each node name to the range read in its namespace) with `void Read(string node, byte[] packet)`, `IReadOnlyList<Delivery> Release()` (`Delivery(string Node, byte[] Packet)`), `long? NextDeadlineMicroseconds`, `void NodeExited(string node)`, `void MarkRunEnd()`, and `bool Drained`. `Read` and `Release` each first call `Expire(clock.NowMicroseconds)` on every `NatTable` and pass the records to `sink.Mapping`. `Release` calls `sink.Lateness` for each packet a queue releases.

## Assumptions (evidence)

- Unprivileged user, network, PID and mount namespaces, TUN creation and the move into a child namespace, nsenter, and namespace teardown on SIGKILL work on this host: spec section 2, probes run 2026-11-27 as `nobody`.
- A held descriptor on `/proc/<pid>/ns/net` keeps the namespace and its TUN device readable after the node exits, and `ip link set <dev> netns <path>` works: probe 2026-11-27 as `nobody` (spec section 8, task 1 list).
- `posix_spawn` with `POSIX_SPAWN_SETSIGDEF` (all signals) and an empty `POSIX_SPAWN_SETSIGMASK`, from a .NET 10.0.404 process run under a shell that ignores SIGINT and SIGQUIT, gives a child `SigIgn` and `SigBlk` of 0, and `waitpid` on that pid returns its exit code even while the runtime starts and reaps other `Process` children: `timeout 300 sh -c 'trap "" INT QUIT; exec dotnet run probe.cs'`, 2026-11-27, printed the shell's `SigIgn: 0000000000000006`, then the child's `SigIgn: 0000000000000000` and `SigBlk: 0000000000000000`, `spawn rc=0` and `waitpid ok exit=7`. The source is kept at `.dforge/sdd/2026-11-27-network-test-bench/spawn-probe.cs`; Task 1 copies it, with that output, into its research note.
- A .NET process started under a shell that ignores SIGINT and SIGQUIT, through `setpriv --pdeathsig KILL -- unshare --user --map-root-user --net --pid --fork --mount --mount-proc --kill-child --`, keeps them ignored (the runtime does not replace them with handlers): `timeout 300 sh -c 'trap "" INT QUIT; exec setpriv ... -- dotnet run p.cs'` with `p.cs` printing its own `/proc/self/status`, 2026-11-27, printed `SigIgn:	0000000000001006` (SIGINT, SIGQUIT, SIGPIPE). Task 10's A22 test relies on it.
- The CI machines allow the same: unverified — Task 1 verifies it.
- `dotnet test --solution` prints one overall block after its module lines: a line `Test run summary: Passed!` (or `Failed!`), then two-space-indented lines `total: <n>`, `failed: <n>`, `succeeded: <n>`, `skipped: <n>`, `duration: <time>`: `timeout 600 dotnet test --solution doment.slnx -c Release -nologo`, 2026-11-27 (one module, `total: 5`). That a second module adds to the same block, not a second one, is inference — Task 12's Step 4 run shows it with both modules.
- `dotnet test --solution` accepts `--max-parallel-test-modules 1` under Microsoft Testing Platform without breaking its handshake: unverified — Task 12 verifies it and keeps the flag only if it does.
- A test project referencing an executable project gets `doment-bench.dll` and its `.runtimeconfig.json` in its output: unverified — Task 2's test starts the bench from there and fails if not.
- A new network namespace starts with `net.ipv4.ip_local_port_range` at the kernel default 32768 60999, so the scenario loader can check `probe` ports against that default: inference from the per-namespace sysctl (Linux `Documentation/networking/ip-sysctl.rst`); Task 10's node setup reads the real value, and Task 10's test asserts it.
- `dotnet test --solution` builds every project before it starts any test module, so the Debug build `tools/bench.sh` runs inside Task 13's test does not race another build: inference from `build/check.sh` running build and test as one `dotnet test --solution` call; Task 13's Step 4 Integration check shows it.

- Plan review round 2 scored executability 13 and coherence 12, both borderline: every Important and Minor finding of that round is fixed in this text, and the Claude plan cap of 2 rounds allows no third, so the plan proceeds.

## Task index

1. Probe both CI machines
2. Bench projects in the build
3. Pin the bench in the build suites
4. Scenario file and validation
5. Packets, fates and queues
6. NAT table
7. Router, identity and trace
8. Probe commands
9. Launch and prerequisites
10. Node startup
11. Run loop
12. Runner checks and test summary
13. Bench command and architecture record

---

### Task 1: Probe both CI machines

**Files:**
- Create: `docs/dforge/research/2026-11-27-bench-ci-probe.md`
- Create on the throwaway branch `probe/bench-ci` only: `.github/workflows/ci.yml` (replaced by one `probe` job) and `probe.sh`

**Interfaces:**
- Consumes: none
- Produces: the research note; its verdict gates Tasks 2 to 13.

**Items:** 1

**Depends on:** none

**Evaluation:** files 1 - spec 2 - coupling 0 - risk 1 = 4

- [ ] **Step 1: No new test, because the task produces an environment probe and a research note, not code that stays in the tree; its evidence is the job log**

- [ ] **Step 2: Write the probe**

Create the throwaway branch from the epic branch: `git switch -c probe/bench-ci`. `probe.sh` prints, one labelled line each, everything spec section 8's "Plan task 1" lists: kernel and distribution versions; `unshare`, `setpriv` and util-linux versions; the three sysctls; whether `ip` is present; `systemctl show` of the runner unit (from `/proc/self/cgroup`) for `RestrictNamespaces`, `PrivateDevices`, `PrivateUsers`, `ProtectProc`. It then runs, each printing `ok <name>` or `FAIL <name>: <stderr>`: the prerequisite launch line with a check that opens `/dev/net/tun` inside; the TUN move into a child namespace; SIGTERM ignored by the `unshare --fork` parent; SIGKILL of the `setpriv` parent leaving no process; the held-descriptor probe; the signal-reset probe, which runs the section 5 mechanism itself: `probe.cs` on the branch is a copy of `.dforge/sdd/2026-11-27-network-test-bench/spawn-probe.cs`, run as `timeout 300 sh -c 'trap "" INT QUIT; exec dotnet run probe.cs'`. Pass rules, each check a `FAIL` otherwise: the launch line exits 0 and its inner check opened the device; the TUN move's `ip link show` inside the child lists the device; after SIGTERM the `unshare` parent is still alive 1 s later; after SIGKILL of the `setpriv` parent no process carrying the probe's marker variable is alive 2 s later; the held-descriptor read lists the device after its holder's child exited; the signal-reset output holds `SigIgn:	0000000000000000`, `SigBlk:	0000000000000000`, `spawn rc=0` and `waitpid ok exit=7`. The workflow job runs on `[self-hosted, doment-linux]`, `permissions: contents: read`, `timeout-minutes: 10`; it checks out the branch, sets up the SDK with the same pinned `actions/setup-dotnet` step and `global-json-file` as ci.yml's `check` job, and runs `bash probe.sh`.

- [ ] **Step 3: Ask before pushing**

Ask the owner with the multiple-choice prompt: "Push the throwaway branch `probe/bench-ci` and run its probe job on the doment-linux pool (re-run until both machines have run it)?" Options: **Push and run (Recommended)**, **Don't push**. On **Don't push**, stop the plan with `BLOCKED: CI probe not pushed`.

- [ ] **Step 4: Run it on both machines**

`git push -u origin probe/bench-ci` (`timeout 120`), then watch with `gh run list --branch probe/bench-ci` and `gh run view <id> --log` (`timeout 60` each). Re-run (`gh run rerun <id>`) until the logs' `Machine name` lines show both `primary` and `secondary-25-10-2028`; after five re-runs that miss one, stop with `BLOCKED: second CI machine not reached` and ask the owner to route a job to it.

- [ ] **Step 5: Record and clean up**

Switch back to the epic branch `auto/network-test-bench` (the branch the execution session works on; Task 1 created `probe/bench-ci` from it) and write the research note there: run URLs, machine per run, every printed line, a verdict per machine, and the `spawn-probe.cs` source with this host's output from the plan's Assumptions. Delete the remote and local throwaway branch (`git push origin --delete probe/bench-ci`). If any check printed `FAIL` on either machine, stop with `BLOCKED: <machine> fails <check>` for the owner's ruling.

- [ ] **Step 6: Commit**

```bash
git add docs/dforge/research/2026-11-27-bench-ci-probe.md
git commit -m "docs(research): probe CI for the network test bench"
```

### Task 2: Bench projects in the build

**Files:**
- Create: `tools/Doment.Bench/Doment.Bench.csproj`, `tests/Doment.Bench.Tests/Doment.Bench.Tests.csproj`
- Create: `tools/Doment.Bench/Program.cs`
- Create: `tests/Doment.Bench.Tests/CliTests.cs`
- Create: `tests/Doment.Bench.Tests/BenchProcess.cs`
- Modify: `doment.slnx`, `build/Doment.Platform.targets`

**Interfaces:**
- Consumes: none
- Produces: Contracts "Command line" (`--help`, usage, exit 2); the two projects every later task adds to; `BenchProcess`, the test helper that starts `dotnet <test output>/doment-bench.dll` with arguments, environment and a timeout, and returns exit code, standard output and standard error.

**Items:** 2

**Depends on:** Task 1

**Evaluation:** files 2 - spec 1 - coupling 2 - risk 1 = 6

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Bench.Tests/CliTests.cs::HelpPrintsUsageAndExitsZero` (integration): given `doment-bench --help` started through `BenchProcess`, asserts exit 0 and a first standard-output line `usage: doment-bench run <scenario.json> --out <dir> [--seed <n>]`; fails today because no project exists.
- `tests/Doment.Bench.Tests/CliTests.cs::UnknownArgumentsExitTwo` (integration, theory rows: no arguments, `bogus`, `run` without `--out`): asserts exit 2, empty standard output, and the usage line on standard error.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Bench.Tests`
Expected: FAIL (project does not exist)

- [ ] **Step 3: Implement**

1. `Doment.Bench.csproj`: `Microsoft.NET.Sdk`, `net10.0`, `OutputType` `Exe`, `AssemblyName` `doment-bench`, `AllowUnsafeBlocks` `true`, an `InternalsVisibleTo` item for `Doment.Bench.Tests`; no `PublishAot`, no references.
2. `Doment.Bench.Tests.csproj`: copy `tests/Doment.Core.Tests/Doment.Core.Tests.csproj`, replacing the project reference with `../../tools/Doment.Bench/Doment.Bench.csproj`.
3. `doment.slnx`: a `/tools/` folder with `tools/Doment.Bench/Doment.Bench.csproj`, and `tests/Doment.Bench.Tests/Doment.Bench.Tests.csproj` in `/tests/`.
4. `build/Doment.Platform.targets`: add `Doment.Bench` and `Doment.Bench.Tests` to the `linux` condition.
5. `Program.cs`: dispatch on the first argument; `--help` and the usage/exit-2 rule from Contracts; `run`, `probe` and `inner` dispatch to stubs that print usage and exit 2 until their tasks land.
6. `BenchProcess.cs`: as Interfaces says; kills the process tree on its timeout and fails the test with the captured output.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 600 dotnet test --project tests/Doment.Bench.Tests` and `timeout 1800 bash build/check.sh build portable test`
Expected: PASS; `check: 3 steps run, 0 failed`, and no `check: portable Doment.Bench` line in the output.

- [ ] **Step 5: Commit**

```bash
git add tools/Doment.Bench tests/Doment.Bench.Tests doment.slnx build/Doment.Platform.targets
git commit -m "feat(bench): add the doment-bench projects"
```

### Task 3: Pin the bench in the build suites

**Files:**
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
git commit -m "test(build): pin the bench projects in the build suites"
```

### Task 4: Scenario file and validation

**Files:**
- Create: `tools/Doment.Bench/Scenario.cs`, `tools/Doment.Bench/ScenarioLoader.cs`
- Test: `tests/Doment.Bench.Tests/ScenarioTests.cs`

**Interfaces:**
- Consumes: none
- Produces: Contracts "Scenario JSON" and `ScenarioLoader.Load`, `Scenario` records.

**Items:** 1

**Depends on:** Task 2

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 0 = 5

- [ ] **Step 1: Write the failing test**

- `ScenarioTests.cs::ExampleLoads` (unit): given spec section 4's example JSON, asserts `Scenario` with seed 42, two networks, NAT `home-nat` resolved to `EndpointIndependent` mapping and `AddressAndPortDependent` filtering with `Preserve` ports, the client's `up` profile values, `timeoutSeconds` 30, and default `timeoutSeconds` 60 when the property is removed.
- `ScenarioTests.cs::PresetsResolve` (unit, rows for `full-cone`, `restricted-cone`, `port-restricted-cone`, `symmetric`): asserts spec section 4's mapping and filtering pairs.
- `ScenarioTests.cs::InvalidScenariosNameTheirPath` (unit, one row each; each row edits spec section 4's example, and asserts `ScenarioError` with exactly this `JsonPath`): a third network `{"name":"inner","subnet":"192.168.0.0/16"}` inside a NAT whose outside is `home` (`$.networks[2].subnet`); the client's address `10.0.0.2` (`$.nodes[1].address`); a second node at `203.0.113.20` on `internet` (`$.nodes[2].address`); a second node named `client` (`$.nodes[2].name`); the reflector's network `nowhere` (`$.nodes[0].network`); a second NAT with inside `home` (`$.nats[1].inside`); a network `back` (`10.9.0.0/24`) and, after `home-nat`, NATs `n1` (inside `internet`, outside `back`, address `10.9.0.1`) and `n2` (inside `back`, outside `internet`, address `203.0.113.11`), which form a cycle (`$.nats[2].outside`); the client's `up.jitterMs` 30 with `delayMs` 20 (`$.nodes[1].up.jitterMs`); `up.lossPercent` 101 (`$.nodes[1].up.lossPercent`); an unknown property `colour` on the reflector (`$.nodes[0].colour`); `wait` removed from the client (`$.nodes`); the reflector's command `["probe","reflect","--port","40000"]` (`$.nodes[0].command`, message naming `32768-60999`); `--bind 40000` added to the client's command (`$.nodes[1].command`).
- `ScenarioTests.cs::OverlapAcrossChainsLoads` (unit): two homes `192.168.1.0/24` behind two different NATs on `internet`, each with a node at `192.168.1.2`, load as a `Scenario`.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Bench.Tests -- --filter-class '*ScenarioTests'`
Expected: FAIL (types not defined)

- [ ] **Step 3: Implement**

1. Immutable records as Contracts; addresses as `IPAddress`, subnets as a prefix pair.
2. Read with a source-generated `JsonSerializerContext` and `UnmappedMemberHandling.Disallow`; map JSON errors to `ScenarioError` with the path the reader reports.
3. Validation in spec section 4's order, first error wins; "one chain" is the walk from a network out through its NATs' outside networks, and a walk that reaches a network twice is the cycle error, reported before any check that walks chains. A `probe` command's `--port` and `--bind` values are checked against the default `PortRange` (Contracts), since a new namespace starts with it.
4. If `System.Text.Json` reports an unmapped member's path as its parent object, append the member name so the path is the one the test expects.

- [ ] **Step 4: Run test to verify it passes**

Run: the Step 2 command. Expected: PASS

- [ ] **Step 5: Commit**

```bash
git add tools/Doment.Bench/Scenario.cs tools/Doment.Bench/ScenarioLoader.cs tests/Doment.Bench.Tests/ScenarioTests.cs
git commit -m "feat(bench): load and validate scenario files"
```

### Task 5: Packets, fates and queues

**Files:**
- Create: `tools/Doment.Bench/Packet.cs`, `tools/Doment.Bench/Fate.cs`, `tools/Doment.Bench/BenchQueue.cs`, `tools/Doment.Bench/Clock.cs`
- Test: `tests/Doment.Bench.Tests/PacketTests.cs`, `tests/Doment.Bench.Tests/FateTests.cs`, `tests/Doment.Bench.Tests/QueueTests.cs`

**Interfaces:**
- Consumes: Task 4's `QueueProfile`.
- Produces: Contracts `Packet`, `PacketIdentity`, `Fate`, `BenchQueue`, `IBenchClock`.

**Items:** 1

**Depends on:** Task 4

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 0 = 5

- [ ] **Step 1: Write the failing test**

- `PacketTests.cs::ParsesUdpAndRejectsOthers` (unit, rows: a UDP datagram, a TCP segment, an ICMP echo, a first fragment, a later fragment): asserts `IsUdp`, `IsFragment`, endpoints (port 0 without ports).
- `PacketTests.cs::RewriteKeepsChecksumsValid` (unit): rewriting source then destination of a UDP datagram gives IPv4 and UDP checksums that verify (sum to 0xFFFF) and the new endpoints.
- `FateTests.cs::DrawIsAPureFunction` (unit): the same inputs give the same value; changing any one input (seed, queue, each identity field, draw) changes it; a pinned vector `Draw(42, "client/up", new("client","p0","203.0.113.20:4000",0), 0)` equals the value computed once and written into the test, so a later change to the mixing is caught.
- `QueueTests.cs::LossMatchesPercentAndSeed` (unit): 20,000 identities through a 5% queue lose between 4.5% and 5.5%; the same seed gives the same lost set, another seed a different one.
- `QueueTests.cs::DelayWithinJitterBounds` (unit): `delayMs` 40, `jitterMs` 10 gives every `delayUs` in [30000, 50000] and `releaseUs` = `nowUs` + `delayUs`.
- `QueueTests.cs::RateLimitSerialisesAndOverflows` (unit, manual clock): a queue with `rateKbps` 10000, `queueBytes` 65536 and no delay, offered 2,000 packets of 1,250 bytes at `nowUs` = 500·i (i = 0 to 1,999, 20 Mbit/s for 1 s), returns exactly 1,051 `Scheduled` and 949 `Overflowed`; the k-th `Scheduled` (k from 0) has `releaseUs` 1000·(k+1) and `delayUs` 0. The backlog at an offer is the bytes of scheduled packets whose serialisation has not ended at `nowUs` (one ending exactly at `nowUs` has ended); a packet is refused when backlog plus its bytes exceeds `queueBytes`; serialisation starts at the later of `nowUs` and the previous end, and lasts bytes·8000/`rateKbps` µs. These counts were computed with that rule on 2026-11-27.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Bench.Tests -- --filter-class '*PacketTests' --filter-class '*FateTests' --filter-class '*QueueTests'`
Expected: FAIL (types not defined)

- [ ] **Step 3: Implement**

1. `Packet` per Contracts; incremental or full checksum recomputation (RFC 1071); a UDP checksum of 0 stays 0.
2. `Fate`: combine inputs with FNV-1a 64 over their UTF-8 bytes and the integers, then SplitMix64; the loss draw compares `value / 2^64` with `lossPercent / 100`; the jitter draw maps to a uniform integer in [−jitter, +jitter] µs.
3. `BenchQueue`: loss, then FIFO rate serialisation with the backlog rule as the rate test states it, then delay added to the serialisation end (`releaseUs` = end + `delayUs`; with no rate, end = `nowUs`); spec section 6 order.
4. `MonotonicClock` from `Stopwatch.GetTimestamp`.

- [ ] **Step 4: Run test to verify it passes**

Run: the Step 2 command. Expected: PASS

- [ ] **Step 5: Commit**

```bash
git add tools/Doment.Bench/Packet.cs tools/Doment.Bench/Fate.cs tools/Doment.Bench/BenchQueue.cs tools/Doment.Bench/Clock.cs tests/Doment.Bench.Tests/PacketTests.cs tests/Doment.Bench.Tests/FateTests.cs tests/Doment.Bench.Tests/QueueTests.cs
git commit -m "feat(bench): add packets, seeded fates and queues"
```

### Task 6: NAT table

**Files:**
- Create: `tools/Doment.Bench/NatTable.cs`
- Test: `tests/Doment.Bench.Tests/NatTests.cs`

**Interfaces:**
- Consumes: Task 4's `NatSpec`, Task 5's `Fate.PortDraw`.
- Produces: Contracts `NatTable`.

**Items:** 1

**Depends on:** Task 5

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 0 = 5

- [ ] **Step 1: Write the failing test**

- `NatTests.cs::MappingBehaviour` (unit, rows for the three mappings): from one inside endpoint to R1:p1, R1:p2, R2:p1, asserts the outside ports are all equal (independent), equal per address (address-dependent), or all different (address-and-port-dependent).
- `NatTests.cs::FilteringBehaviour` (unit, rows for the three filterings): after an outbound packet to R1:p1, inbound from R1:p1, R1:p2 and R2:p1 to the mapped port returns the inside endpoint or null exactly as RFC 4787 section 5 defines.
- `NatTests.cs::PortsPreserveAndRandom` (unit): `Preserve` keeps inside port 5000 when free and takes 5001 when another mapping holds 5000 for any destination, and an inside port 65535 held by another mapping gives 1024; `Random` gives the same port for the same key and seed, a different one for another seed, a port in [1024, 65535], and never a port another mapping holds.
- `NatTests.cs::OutboundReportsCreation` (unit): the first `Outbound` for an inside endpoint and destination returns `Created` with `Event` `created`, the NAT's name, both endpoints and the destination string at the mapping's precision (`*`, `203.0.113.20`, or `203.0.113.20:4000`); a second `Outbound` on that mapping returns `Created` null; `TryFindMapping` on the outside port returns the inside endpoint, and null for a port no mapping holds.
- `NatTests.cs::ExhaustedNatReturnsNull` (unit): a `symmetric` NAT with `Preserve` ports, filled through `Outbound` from one inside endpoint to 64,512 different destinations, holds every port in [1024, 65535] and returns null for one more destination.
- `NatTests.cs::MappingsExpire` (unit, manual clock): with `mappingTimeoutSeconds` 2, outbound packets at 0 s and 1 s and an inbound one at 2.5 s keep the mapping; `Expire` at 2.999999 s returns nothing, `Expire` at 3 s returns one record with `Event` `expired` and `TimeUs` 3,000,000; after it, `Inbound` and `TryFindMapping` return null.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Bench.Tests -- --filter-class '*NatTests'`
Expected: FAIL (type not defined)

- [ ] **Step 3: Implement**

1. A mapping table keyed by inside endpoint plus the destination at the mapping type's precision; reverse index by outside port.
2. Filtering keeps the set of destinations each mapping has sent to, at the filtering type's precision.
3. Port choice per spec section 4 and section 6's `ports: random` key (the `portKey` argument carries the key the router builds). `Preserve` tries the inside port, then each next port, wrapping from 65535 to 1024. `Random` tries 1024 + `Fate.PortDraw(seed, nat, portKey, attempt)` mod 64,512 for attempt 0, 1, 2, … and takes the first free one. `Preserve` gives up after 64,512 tries; `Random`, when 64,512 draws find no free port, scans upward from the last drawn port, wrapping, before giving up. Giving up returns null, which the router turns into a `no-route` drop.

- [ ] **Step 4: Run test to verify it passes**

Run: the Step 2 command. Expected: PASS

- [ ] **Step 5: Commit**

```bash
git add tools/Doment.Bench/NatTable.cs tests/Doment.Bench.Tests/NatTests.cs
git commit -m "feat(bench): add the RFC 4787 NAT table"
```

### Task 7: Router, identity and trace

**Files:**
- Create: `tools/Doment.Bench/Router.cs`, `tools/Doment.Bench/PortNames.cs`, `tools/Doment.Bench/Trace.cs`, `tools/Doment.Bench/Report.cs`
- Test: `tests/Doment.Bench.Tests/RouterTests.cs`, `tests/Doment.Bench.Tests/TraceTests.cs`

**Interfaces:**
- Consumes: Tasks 4 to 6 (Contracts `Scenario`, `Packet`, `Fate`, `BenchQueue`, `NatTable`).
- Produces: Contracts `Router`, `ITraceSink`, `TraceWriter`, `ReportBuilder`, the output file fields.

**Items:** 1

**Depends on:** Task 6

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 1 = 6

- [ ] **Step 1: Write the failing test**

All with a manual clock and an in-memory sink:

- `RouterTests.cs::SameNetworkDelivery` (unit): a packet from `a` to `b` on one network passes `a/up` then `b/down` and is released to `b` at the summed delays.
- `RouterTests.cs::ThroughChainedNats` (unit, A8, rows: a double NAT of two `192.168.x.0/24` networks; a carrier-grade NAT, home NAT inside a `100.64.0.0/10` network inside a second NAT): an inside node reaches an internet node with the outer NAT's address as source; the reply returns translated inward twice and is delivered to the inside node's port.
- `RouterTests.cs::DropFates` (unit, rows): no owner and no NAT → `no-route`; to own NAT's outside address → `hairpin` (A20); unsolicited inbound under port-restricted filtering → `filtered`; a TCP segment → `unsupported` with a `flow` carrying both ports and a `seq`; an ICMP echo and a later fragment → `unsupported` with a `flow` of addresses only and no `seq`; after `NodeExited("b")` a released packet → `node-exited`; after `MarkRunEnd()` a packet read from a running node → `run-ended`. Each is one trace line with `"queue":"router"` and no `delayUs`, and the router entry of the built report counts it under its fate (for the `unsupported` rows together: 3 packets).
- `RouterTests.cs::NatBehaviourMatrix` (unit, A7, nine rows: each mapping with each filtering): two phases, each on a fresh router. Mapping phase: an inside node `c` behind the NAT sends from port 5000 to reflectors `r1` and `r2` (addresses `203.0.113.20` and `.21`, ports 4000 and 4001 each), in the order r1:4000, r1:4001, r2:4000; the outside source ports seen at the reflectors are all equal (endpoint-independent), equal per address (address-dependent) or all different (address-and-port-dependent). Filtering phase: `c` sends from port 5000 to r1:4000 only, then packets to that mapping's outside port arrive from r1:4001, r2:4000 and r2:4001, none of which `c` sent to; they reach `c` or are `filtered` as RFC 4787 section 5 defines: endpoint-independent filtering passes all three, address-dependent passes only r1:4001, address-and-port-dependent passes none. A reply from r1:4000 reaches `c` in every row.
- `RouterTests.cs::MappingExpiryInTrace` (unit, A9): with `mappingTimeoutSeconds` 2, `c` sends once to r1:4000 at 0 s; a packet from r1:4000 at 1 s is delivered; at 3 s the sink holds a mapping line with `"mapping":"expired"` and `t` 2,000,000, and a packet from r1:4000 at 3 s is a `filtered` router line.
- `RouterTests.cs::NatExhaustionIsNoRoute` (unit): behind a `symmetric` NAT with `Preserve` ports, `c` sends from port 5000 to reflector `r1` on ports 1 to 64,513 in turn; the first 64,512 are released to `r1` and the last is a `no-route` router line.
- `RouterTests.cs::IdentityIgnoresEphemeralNumbers` (unit): two runs in which node `a` uses ephemeral source port 40000 and 51000 respectively (and the reply goes to that port) give identical `(id, seq)` pairs and identical draws on every queue, both directions, on one network and behind a `preserve` NAT; a port outside 32768-60999 keeps its number in the name.
- `RouterTests.cs::OverlappingSubnetsOnDifferentChains` (unit): two `192.168.1.0/24` homes behind two NATs, each with `192.168.1.2`, both reach one internet node, which sees the two NATs' addresses.
- `RouterTests.cs::DrainsAfterRunEnd` (unit): `Drained` stays false while a packet read before `MarkRunEnd()` is queued and becomes true once it is released.
- `TraceTests.cs::LinesMatchContracts` (unit): a delivered packet, a `loss` line, a router drop and a mapping line serialise to JSON objects with exactly the keys, in the order, that Contracts' `trace.jsonl` entry gives, one object per line.
- `TraceTests.cs::ReportCountsAndPercentiles` (unit): `ReportBuilder` fed, on queue `a/up`, 100 `delivered` packets of 100 bytes with `delayUs` 1, 2, …, 100 and lateness 10, 20, 30, 40 for the first four releases and 0 for the rest, plus 3 `loss` packets of 50 bytes, and 2 router `no-route` packets of 60 bytes, writes a `report.json` whose `a/up` entry has `delivered` 100 packets and 10,000 bytes, `loss` 3 and 150, `delayUs` p50 50 and p99 99, `latenessUs` p50 0 and p99 30 (the sorted values are 96 zeros, then 10, 20, 30, 40; rank 99 is 30); whose `router` entry has `no-route` 2 and 120 with null percentiles; and whose keys match Contracts' `report.json` entry. A second set, four values 10, 20, 30, 40, gives p50 20 and p99 40.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Bench.Tests -- --filter-class '*RouterTests' --filter-class '*TraceTests'`
Expected: FAIL (types not defined)

- [ ] **Step 3: Implement**

1. `PortNames`: per node, its `PortRange` from the router's `ephemeral` argument, ordinals by first use as a source port; destination naming per spec section 6, following NAT mappings inward through `NatTable.TryFindMapping`, NAT by NAT.
2. `Router.Read` parses, assigns identity, routes per spec section 5 with one `BenchQueue` per attachment direction and one `NatTable` per NAT, writes each created mapping's record to the sink, and schedules releases in a priority queue; `Release` returns deliveries due at `clock.NowMicroseconds` and calls `sink.Lateness` for each queue release. Both call `Expire` first, as Contracts says.
3. `TraceWriter` writes one JSON line per record with a source-generated context; `ReportBuilder` and `TeeSink` per Contracts (node entries added by the run loop in Task 11).

- [ ] **Step 4: Run test to verify it passes**

Run: the Step 2 command. Expected: PASS

- [ ] **Step 5: Commit**

```bash
git add tools/Doment.Bench/Router.cs tools/Doment.Bench/PortNames.cs tools/Doment.Bench/Trace.cs tools/Doment.Bench/Report.cs tests/Doment.Bench.Tests/RouterTests.cs tests/Doment.Bench.Tests/TraceTests.cs
git commit -m "feat(bench): route packets through queues and NATs"
```

### Task 8: Probe commands

**Files:**
- Create: `tools/Doment.Bench/Probe.cs`
- Modify: `tools/Doment.Bench/Program.cs` (dispatch `probe`)
- Test: `tests/Doment.Bench.Tests/ProbeTests.cs`

**Interfaces:**
- Consumes: Task 2's `Program` dispatch and `BenchProcess`.
- Produces: spec section 7's probe commands, with Contracts' "Probe formats".

**Items:** 1

**Depends on:** Task 2

**Evaluation:** files 1 - spec 2 - coupling 1 - risk 0 = 4

- [ ] **Step 1: Write the failing test**

On `127.0.0.1`, without namespaces:

- `ProbeTests.cs::SendToRecv` (integration): with `DOMENT_BENCH_NODE=n1`, `probe recv --port 4100 --out r.tsv` and `probe send --to 127.0.0.1:4100 --count 500 --interval-us 200 --out s.tsv`; once `send` has exited 0, the test sends SIGTERM to `recv`, which exits 0. `s.tsv` has 500 `sent` lines with sequence numbers 0-499 and destination `127.0.0.1:4100`; `r.tsv` has 500 lines with tag `n1`, sequence numbers 0-499, and every receive time at least its send time; both files' columns are Contracts' "Probe formats".
- `ProbeTests.cs::PayloadLayout` (unit): a payload the probe builds for sequence 7, send time 123, tag `n1` and `--size` 64 is 64 bytes and decodes, byte by byte, to Contracts' layout; a `--size` of 10 exits 2.
- `ProbeTests.cs::ReflectReportsSource` (integration): `probe reflect --port 4101 --port 4102`, and a sender with `--bind 20000 --to 127.0.0.1:4101 --to 127.0.0.1:4102 --count 2 --listen-ms 300`, records two replies, each reporting `127.0.0.1:20000`, one from each reflector port.
- `ProbeTests.cs::EchoReturnsPayload` (integration): a sender to `probe echo --port 4103` with `--count 10 --listen-ms 300` records each of its 10 packets back with the same sequence number.
- `ProbeTests.cs::EphemeralPortsRefused` (integration, rows `--bind 40000`, `--port 40000`): exit 2 naming the ephemeral range.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Bench.Tests -- --filter-class '*ProbeTests'`
Expected: FAIL (`probe` exits 2 with usage)

- [ ] **Step 3: Implement**

1. Each command per spec section 7, with Contracts' payload layout, output columns and SIGTERM rule (`PosixSignalRegistration` for SIGTERM, cancelling the receive loop; the file writer is flushed before exit).
2. `recv` sets `SocketOptionName.ReceiveBuffer` to 4 MiB; the ephemeral range is read from `/proc/sys/net/ipv4/ip_local_port_range`.
3. `send` stops after `--count` packets, then listens for `--listen-ms`, then exits 0; `--start-after-ms` delays the first send.

- [ ] **Step 4: Run test to verify it passes**

Run: the Step 2 command. Expected: PASS

- [ ] **Step 5: Commit**

```bash
git add tools/Doment.Bench/Probe.cs tools/Doment.Bench/Program.cs tests/Doment.Bench.Tests/ProbeTests.cs
git commit -m "feat(bench): add the probe node commands"
```

### Task 9: Launch and prerequisites

**Files:**
- Create: `tools/Doment.Bench/Launch.cs`, `tools/Doment.Bench/Prerequisites.cs`, `tools/Doment.Bench/Native.cs`
- Modify: `tools/Doment.Bench/Program.cs` (dispatch `run` and `inner`)
- Test: `tests/Doment.Bench.Tests/LaunchTests.cs`

**Interfaces:**
- Consumes: Task 4's `ScenarioLoader`, Task 2's `BenchProcess`, Task 7's `ReportBuilder` (the `report.json` written on `stop`).
- Produces: Contracts exit codes 2, 4, 6, `DOMENT_BENCH_TUN`, `DOMENT_BENCH_TEST_INNER`; the inner-bench entry Task 10 and Task 11 extend; `Native` (libc P/Invoke) used by Tasks 10 and 11.

**Items:** 1

**Depends on:** Task 4, Task 7

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 3 = 8

**Lenses:** lang-csharp, silent-failures

- [ ] **Step 1: Write the failing test**

All in collection `EndToEnd`:

- `LaunchTests.cs::MissingPrerequisitesExitFour` (e2e, rows: `PATH` holding only a directory without `unshare`; `DOMENT_BENCH_TUN=/nonexistent/tun`): exit 4, standard error names `unshare` or carries the failing command line and its error, and `<out>/nodes` does not exist.
- `LaunchTests.cs::UsageErrorsExitTwo` (e2e, A11's `run` rows): an existing `--out` directory, and an `--out` path under a regular file (`<tmpfile>/out`, which fails for root too), each exit 2 with standard error naming `--out`; a scenario with an unknown property `colour` on node 0 exits 2 naming `$.nodes[0].colour`; a scenario whose node command is `probe recv --port 40000 --out r.tsv` exits 2 naming `$.nodes[0].command`. No row creates `<out>/nodes`.
- `LaunchTests.cs::InnerCrashExitsSix` (e2e): `DOMENT_BENCH_TEST_INNER=crash` gives exit 6 and `inner bench ended by signal 9`.
- `LaunchTests.cs::HungInnerIsKilled` (e2e): `timeoutSeconds` 3 and `DOMENT_BENCH_TEST_INNER=hang` give exit 6 and `inner bench killed after timeout` within 13 s of the start.
- `LaunchTests.cs::SignalsTearDown` (e2e, rows: SIGTERM to the outer bench, SIGKILL to the outer bench, both with `hang`, each sent 1 s after the start): within 5 s no process whose `/proc/<pid>/environ` holds the test's unique marker variable is alive, and `ip -o link` in the test's namespace lists the same interfaces as before. The SIGTERM row exits 3 and has written a `report.json` whose `exitCode` is 3.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Bench.Tests -- --filter-class '*LaunchTests'`
Expected: FAIL (`run` exits 2 with usage)

- [ ] **Step 3: Implement**

1. `Prerequisites`: the `PATH` lookups, then the whole launch line with `inner --check` in place of the inner run, which opens the TUN path read-write and exits 0.
2. `Launch` (outer): validate arguments and scenario (exit 2), check prerequisites (exit 4), create `--out`, start the launch line from the main thread with a stdin pipe, forward INT/TERM as a `stop` line, enforce `timeoutSeconds` + 10 s, map the inner result to Contracts' exit codes and messages.
3. `inner`: a thread reads standard input and treats a `stop` line (or end of input) as `stop`; honour `DOMENT_BENCH_TEST_INNER` as Contracts defines it; on `stop` write `report.json` through `ReportBuilder` with `exitCode` 3 and exit 3. Tasks 10 and 11 add nodes and the run loop.
4. `Native`: `LibraryImport` declarations for `ioctl`, `posix_spawn` and its attribute and file-action calls, `waitpid`, `kill`, `sigfillset`, `sigemptyset`.

- [ ] **Step 4: Run test to verify it passes**

Run: the Step 2 command. Expected: PASS

- [ ] **Step 5: Commit**

```bash
git add tools/Doment.Bench/Launch.cs tools/Doment.Bench/Prerequisites.cs tools/Doment.Bench/Native.cs tools/Doment.Bench/Program.cs tests/Doment.Bench.Tests/LaunchTests.cs
git commit -m "feat(bench): launch the bench in its own namespaces"
```

### Task 10: Node startup

**Files:**
- Create: `tools/Doment.Bench/Nodes.cs`, `tools/Doment.Bench/Tun.cs`
- Modify: `tools/Doment.Bench/Launch.cs` (inner bench starts nodes)
- Modify: `tests/Doment.Bench.Tests/BenchProcess.cs` (the ignored-signals start option)
- Test: `tests/Doment.Bench.Tests/NodeTests.cs`

**Interfaces:**
- Consumes: Task 9's inner entry and `Native`.
- Produces: per node, the TUN file handle, the held namespace descriptor path, the reaped exit status, and the `PortRange`, for Task 11; exit code 5; an interim end of run (exit 0) that Task 11 replaces.

**Items:** 1

**Depends on:** Task 9

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 3 = 8

**Lenses:** lang-csharp, silent-failures

- [ ] **Step 1: Write the failing test**

In collection `EndToEnd`:

- `NodeTests.cs::TwentyNodesStartWithNetworkUp` (e2e, A22): the bench is started through `sh -c 'trap "" INT QUIT; exec "$0" "$@"' dotnet <doment-bench.dll> run ...` (a `BenchProcess` option), so it inherits ignored SIGINT and SIGQUIT as it does under `build/check.sh`; twenty `wait` nodes on one network, each with `env` `{"MARK":"<node name>"}` and running `sh -c 'ip -o addr show; ip -o link show lo; grep ^Sig /proc/self/status; grep ^SigIgn /proc/$PPID/status; cat /proc/sys/net/ipv4/ip_local_port_range; echo "mark=$MARK node=$DOMENT_BENCH_NODE"'`. Every node log lists its own address on its TUN device, `lo` with `UP`, `SigIgn:	0000000000000000`, `SigBlk:	0000000000000000`, the range `32768	60999`, and `mark=<name> node=<name>`; exit 0. Each node also prints `grep ^SigIgn /proc/$PPID/status` (its parent is the inner bench), and the test asserts that value (the log's last `SigIgn` line) has the SIGINT and SIGQUIT bits set (`value & 0x6` is `0x6`): the bench really ran with them ignored, so the nodes' zero shows the reset worked.
- `NodeTests.cs::ProbeCommandRuns` (e2e): a waited node with command `["probe","send","--to","10.0.0.9:4000","--count","1","--out","s.tsv"]` exits 0 and `nodes/<name>/s.tsv` has one `sent` line, so the `probe` rewrite reaches the bench's own probe. (Once Task 11 adds the router, the packet is a `no-route` line, and this run's provoked set is `{no-route}`.)
- `NodeTests.cs::SetupFailureExitsFive` (e2e): a stand-in `ip` first on `PATH` that fails on `addr add` gives exit 5; standard error and `report.json` name the node, the step, the command and its error output; no marked process is left.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Bench.Tests -- --filter-class '*NodeTests'`
Expected: FAIL (the inner bench starts no nodes)

- [ ] **Step 3: Implement**

1. `Nodes`: `posix_spawn` of the spec section 5 wrapper with `SETSIGDEF` (all signals), an empty `SETSIGMASK`, stdin from a pipe, and stdout and stderr to `nodes/<name>.log`, in working directory `nodes/<name>/`, with the command rewritten and the environment built as Contracts' "Command line" says, plus `DOMENT_BENCH_NODE=<name>`. Then section 5's steps 1 to 4, with the held descriptor path `/proc/<inner pid>/fd/<n>`, a 5-second wait and an `ip link show` check, and `lo` up. It reads `net.ipv4.ip_local_port_range` through `nsenter`, and reaps with `waitpid` on a dedicated thread.
2. `Tun`: open the TUN path, `TUNSETIFF` with `IFF_TUN | IFF_NO_PI`, and blocking read and write on the handle.
3. Any failing step: stop the nodes started so far, record the failure with `ReportBuilder.SetupFailure`, write `report.json` with exit code 5, print the same details to standard error, and exit 5.
4. Until Task 11's run loop replaces it, the inner bench waits until every waited node is reaped, stops the rest with Contracts' "Stopping nodes" sequence, writes `report.json` (no node entries yet) and exits 0. Task 11 adds node entries, exit codes 1 and 3, and the router.

- [ ] **Step 4: Run test to verify it passes**

Run: the Step 2 command. Expected: PASS

- [ ] **Step 5: Commit**

```bash
git add tools/Doment.Bench/Nodes.cs tools/Doment.Bench/Tun.cs tools/Doment.Bench/Launch.cs tests/Doment.Bench.Tests/BenchProcess.cs tests/Doment.Bench.Tests/NodeTests.cs
git commit -m "feat(bench): start nodes in their own network namespaces"
```

### Task 11: Run loop

**Files:**
- Create: `tools/Doment.Bench/RunLoop.cs`
- Modify: `tools/Doment.Bench/Launch.cs` (inner bench runs the loop and writes the report)
- Create: `tests/Doment.Bench.Tests/BenchRun.cs`
- Modify: `tests/Doment.Bench.Tests/NodeTests.cs` (its runs go through `BenchRun`)
- Test: `tests/Doment.Bench.Tests/RunTests.cs`

**Interfaces:**
- Consumes: Task 7's `Router`, `TraceWriter`, `ReportBuilder`, `TeeSink`; Task 8's probe commands and formats; Task 10's nodes (TUN handle, held descriptor path, reaped status, `PortRange`).
- Produces: the complete `run` (exit codes 0, 1, 3), `trace.jsonl`, `report.json`; `BenchRun`, the test helper that writes a scenario, runs the bench through `BenchProcess`, parses `trace.jsonl`, `report.json` and the probe files, and applies the A24 check.

**Items:** 1

**Depends on:** Task 7, Task 8, Task 10

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 3 = 8

**Lenses:** lang-csharp, silent-failures

- [ ] **Step 1: Write the failing test**

In collection `EndToEnd`, with probe nodes, every run through `BenchRun`. `BenchRun` takes the set of fates the test provokes and, for every run that wrote `trace.jsonl`, asserts that no packet line has a fate outside `delivered`, `node-exited`, `run-ended` and that set (A24); after each run it asserts that no process carrying the run's marker variable is alive and that `ip -o link` in the test's namespace lists the same interfaces as before the run (A13). Senders send to the receiver's port 4000 unless a row says otherwise; "receiver" is `probe recv --port 4000 --out r.tsv` without `wait`, "sender" is a waited `probe send` without `--bind`.

- `RunTests.cs::CleanPathDeliversEverything` (e2e, A1): one network, no impairment, a sender with `--count 10000 --interval-us 100`; `r.tsv` has 10,000 lines holding sequence numbers 0-9,999 once each; the trace has 10,000 `delivered` lines on `sender/up` and on `receiver/down`; in the report both nodes' `tunTxDropped` and `rcvbufErrors` are 0, the sender is `exited` with code 0 and the receiver `stopped`; exit 0. Provoked: none.
- `RunTests.cs::SeededLossCountsMatch` (e2e, A2): `lossPercent` 5 on `sender/up`, seed 42, `--count 20000 --interval-us 100`; the sequence numbers missing from `r.tsv` number between 900 and 1,100 and are exactly the `seq` values of the `loss` lines on `sender/up`; both nodes' `tunTxDropped` and `rcvbufErrors` are 0. Provoked: `loss`.
- `RunTests.cs::SeededLossRepeats` (e2e, A3): `jitterMs` 10 (with `delayMs` 10) on `sender/up`, `lossPercent` 5 on `receiver/down`, `--count 2000 --interval-us 200`; three runs with seed 42 give the same set of missing sequence numbers and the same `delayUs` per `(queue, id, seq)`; a run with seed 43 gives a different missing set. Provoked: `loss`.
- `RunTests.cs::RepliesRepeat` (e2e, A29, rows: one network; the sender behind a `preserve` NAT): a sender with `--count 1000 --interval-us 200 --listen-ms 500` to `probe echo --port 4000`, `jitterMs` 10 (with `delayMs` 10) on `echo/up` and `lossPercent` 5 on `sender/down`, nothing on the request direction; three runs with seed 42 give the same set of reply sequence numbers missing from the sender's `recv` lines and the same `delayUs` per `(queue, id, seq)` for every reply line. Provoked: `loss`.
- `RunTests.cs::DelaysWithinBounds` (e2e, A4 and A5): `delayMs` 40 and `jitterMs` 10 on `sender/up`, `--count 2000 --interval-us 1000`; every `delayUs` on `sender/up` is in [30,000, 50,000]; every measured one-way delay (`recvUs` − `sendUs` in `r.tsv`) is at least 30,000 µs; the mean measured delay is within 2,000 µs of the mean `delayUs`; the report's `sender/up` `latenessUs.p99` is at most 5,000. Provoked: none.
- `RunTests.cs::RateLimitHolds` (e2e, A6): `rateKbps` 10000 on `sender/up`, a sender with `--size 1222` (1,250 IPv4 bytes) `--interval-us 500 --count 10000` (20 Mbit/s for 5 s); the received rate, 1,250·8·(lines − 1) bits over (last `recvUs` − first `recvUs`), is between 9.5 and 10.5 Mbit/s; `sender/up` has at least one `queue` line, and its `delivered` plus `queue` lines number 10,000. Provoked: `queue`.
- `RunTests.cs::NoRouteOutsideScenario` (e2e, A10): the test binds a UDP socket on the host's first up, non-loopback IPv4 address (failing if there is none) and picks two subnets that do not contain it; networks `a` and `b` with no NAT, node `b1` a receiver, and a sender in `a` with `--to <b1>:4000 --to <host address>:<socket port> --count 20 --interval-us 1000`; all 20 packets are `no-route` router lines, `b1`'s `r.tsv` is empty, and the host socket receives nothing for 1 s after the run. Provoked: `no-route`.
- `RunTests.cs::LateDeliveriesToExitedNode` (e2e, A28): the first node, without `wait`, runs `["sh","-c","sleep 0.1"]` at the receiver's address; a sender listed after it with `--start-after-ms 200 --count 50 --interval-us 1000` and `delayMs` 300 on `sender/up`; all 50 packets have a `delivered` line on `sender/up` and then a `node-exited` router line, each `node-exited` line's `t` is at least the receiver's `endUs` plus 100,000, and the receiver's report entry is `exited` with code 0 and non-null `counters`. Provoked: none.
- `RunTests.cs::FailingNodeExitsOne` (e2e, A14, rows: a waited node `sh -c 'echo hi; exit 3'`, a node without `wait` that exits 3 while a waited node sleeps 1 s): exit 1, the report names the node and code 3, and `nodes/<name>.log` holds `hi` in the first row.
- `RunTests.cs::TimeoutExitsThree` (e2e, A13): a waited node `sleep 30` and `timeoutSeconds` 2; exit 3 within 10 s, the node's state is `running-at-timeout`, and `report.json`'s `exitCode` is 3.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 1200 dotnet test --project tests/Doment.Bench.Tests -- --filter-class '*RunTests'`
Expected: FAIL (no trace or report is written)

- [ ] **Step 3: Implement**

1. One reader thread per TUN handle calls `Router.Read` under a lock. One scheduler thread waits until about 200 µs before `NextDeadlineMicroseconds` and spins the rest, then writes each `Release` delivery to its node's TUN handle. Reaped nodes call `NodeExited`. The router gets `TeeSink(TraceWriter, ReportBuilder)` and the per-node `PortRange`s Task 10 read.
2. End of run per spec section 5: `MarkRunEnd` when the last waited node exits; then wait until the exited nodes' devices are read empty and `Drained` is true; then stop the other nodes with Contracts' "Stopping nodes" sequence, read each node's counters (`ip -s link`, `/proc/net/snmp` through the held descriptor), add each node's entry with `ReportBuilder.AddNode`, and write `report.json`. On `stop` or `timeoutSeconds` the same stop sequence runs and the exit code is 3; nodes still running at `timeoutSeconds` are `running-at-timeout`.
3. The exit code follows the Contracts precedence.
4. `NodeTests`' runs move to `BenchRun`, with no provoked fates except `ProbeCommandRuns`, whose set is `{no-route}`.

- [ ] **Step 4: Run test to verify it passes**

Run: the Step 2 command, then `timeout 1200 dotnet test --project tests/Doment.Bench.Tests`. Expected: PASS, and the whole project finishes in under 120 s (A17).

- [ ] **Step 5: Commit**

```bash
git add tools/Doment.Bench/RunLoop.cs tools/Doment.Bench/Launch.cs tests/Doment.Bench.Tests/BenchRun.cs tests/Doment.Bench.Tests/NodeTests.cs tests/Doment.Bench.Tests/RunTests.cs
git commit -m "feat(bench): run scenarios end to end"
```

### Task 12: Runner checks and test summary

**Files:**
- Modify: `build/ci.sh` (`verify`), `build/check.sh` (`step_test`)
- Modify: `tests/build/ci-pushed-branches.acceptance.sh`, `tests/build/ci-pushed-branches.qa.acceptance.sh`, `tests/build/repository-build-nativeaot.acceptance.sh` (`t_A17`, its `check.sh test` case)

**Interfaces:**
- Consumes: none
- Produces: `DOMENT_CI_TUN`; the indented test summary lines after `check: test ok`.

**Items:** 1

**Depends on:** Task 3

**Evaluation:** files 1 - spec 2 - coupling 0 - risk 2 = 5

- [ ] **Step 1: Extend the test `tests/build/ci-pushed-branches.acceptance.sh` verify cases**

- verify cases (integration, a row each for a stand-in tree lacking `ip`, `unshare`, `nsenter`, `setpriv`): `build/ci.sh verify` exits non-zero with `::error::iproute2 is missing on the runner; ...` or `::error::util-linux is missing on the runner; ...`; a row with `DOMENT_CI_TUN=/nonexistent/tun`: an annotation naming `/nonexistent/tun`. Fails today because `verify` checks none of them. `DOMENT_CI_TUN` joins the suite's `unset` line, and the qa suite's stand-in `PATH` gains the four tool stubs.
- `tests/build/repository-build-nativeaot.acceptance.sh::t_A17` (integration, its `check.sh test` case): `build/check.sh test` on the real checkout prints, right after `check: test ok`, the four lines `^    total: [0-9]+$`, `^    failed: 0$`, `^    succeeded: [0-9]+$` and `^    skipped: 0$`, in that order, with succeeded equal to total. Fails today because the step prints nothing on success.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 bash tests/build/ci-pushed-branches.acceptance.sh` and `timeout 3600 bash tests/build/repository-build-nativeaot.acceptance.sh '^A17$'`
Expected: FAIL

- [ ] **Step 3: Implement**

1. `verify`: add `ip:iproute2 unshare:util-linux nsenter:util-linux setpriv:util-linux` to its tool loop, and an open-read-write check of `${DOMENT_CI_TUN:-/dev/net/tun}` with its own annotation.
2. `step_test`: on success, take from the captured output (`$OUTPUT`) the lines after the last `Test run summary:` line that match `^  (total|failed|succeeded|skipped): [0-9]+$` (Assumptions), and print each re-indented to four spaces after `check: test ok`; when the four are not all found, the step fails with `test summary not found in the dotnet test output` as its cause. Step 4's run shows whether two modules give one block.
3. Probe `--max-parallel-test-modules 1` on `dotnet test --solution` (`timeout 900`); keep it in `step_test` only if the run passes and reports the same totals; record the outcome as a `Task 12: note: --max-parallel-test-modules <kept|dropped>: <reason>` line in the plan's ledger (`.dforge/sdd/2026-11-27-network-test-bench/progress.md`) and, in Task 13, in `docs/architecture.md`'s `build/check.sh` paragraph.

- [ ] **Step 4: Run test to verify it passes**

Run: the Step 2 commands, and `timeout 1800 bash build/check.sh test`. Expected: PASS; the summary lines show `skipped: 0`.

- [ ] **Step 5: Commit**

```bash
git add build/ci.sh build/check.sh tests/build/ci-pushed-branches.acceptance.sh tests/build/ci-pushed-branches.qa.acceptance.sh tests/build/repository-build-nativeaot.acceptance.sh
git commit -m "feat(ci): check bench prerequisites and print test totals"
```

### Task 13: Bench command and architecture record

**Files:**
- Create: `tools/bench.sh`
- Modify: `docs/architecture.md` (new "Network test bench" section; Solution paragraph; "Linux-bound code lives in ..." line; `DomentPlatform` row; Runners list; `verify` bullet; `build/check.sh` paragraph; "Rules handed to later epics", Windows build and CI; Gates section durations)
- Modify: `docs/dforge/gates.md` (gate 5 durations, prose and `Why`)
- Modify: `docs/dforge/research/2026-11-27-bench-ci-probe.md` (sections for A25 and A18)
- Modify, on **Don't push** only: `docs/dforge/registers/2026-11-27-network-test-bench.md` (row 1's note)
- Test: `tests/Doment.Bench.Tests/CliTests.cs`

**Interfaces:**
- Consumes: the finished bench (Tasks 2 to 12).
- Produces: Contracts `bash tools/bench.sh`.

**Items:** 1, 2

**Depends on:** Task 11, Task 12

**Evaluation:** files 1 - spec 2 - coupling 1 - risk 0 = 4

- [ ] **Step 1: Extend the test `tests/Doment.Bench.Tests/CliTests.cs::HelpPrintsUsageAndExitsZero`**

- A row that runs `timeout 600 bash tools/bench.sh --help` from the repository root (found by walking up to `doment.slnx`) asserts exit 0 and that standard output is exactly the usage text `doment-bench --help` prints (the build's output went to standard error); fails today because `tools/bench.sh` does not exist.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Bench.Tests -- --filter-class '*CliTests'`
Expected: FAIL

- [ ] **Step 3: Implement**

1. `tools/bench.sh` per Contracts.
2. `docs/architecture.md`: every change spec section 8 lists (A19), including the limits from spec section 1 and the prerequisites.
3. Measure gate 5 on this host (`timeout 5400 bash build/ci.sh acceptance`, in the background) and write its duration into `docs/dforge/gates.md` and the architecture record's Gates section.
4. The `--max-parallel-test-modules` outcome from Task 12's ledger note goes into the `build/check.sh` paragraph.

- [ ] **Step 4: Run test to verify it passes**

Run: the Step 2 command, then the Integration check `timeout 1800 bash build/check.sh && timeout 5400 bash build/ci.sh acceptance`. Expected: PASS; every `ci: suite` line has `exit=0`.

- [ ] **Step 5: Demonstrate the idle-host lateness (A25)**

With nothing else running that this session started, write a scenario to the session scratchpad: one network, a waited sender `probe send --to <receiver>:4000 --count 2000 --interval-us 1000 --out s.tsv`, a receiver, and `delayMs` 20 on `sender/up`. Run `timeout 120 bash tools/bench.sh run <scenario> --out <scratch dir>`. Pass: exit 0 and `report.json`'s `sender/up` `latenessUs.p99` at most 1,000. Record the scenario, the p50 and p99 and the date in a section "Idle-host lateness (A25)" of `docs/dforge/research/2026-11-27-bench-ci-probe.md`. A p99 above 1,000 is recorded as is and reported to the owner at the end of the run; it does not block the plan (A25 is a demonstration).

- [ ] **Step 6: Commit**

```bash
git add tools/bench.sh docs/architecture.md docs/dforge/gates.md docs/dforge/research/2026-11-27-bench-ci-probe.md tests/Doment.Bench.Tests/CliTests.cs
git commit -m "docs(architecture): record the network test bench"
```

- [ ] **Step 7: Run CI on the epic branch (A18)**

Ask the owner with the multiple-choice prompt: "Push the epic branch `auto/network-test-bench` and run CI on the doment-linux pool (re-run the `check` job until both machines have run it)?" Options: **Push and run (Recommended)**, **Don't push**. On **Push and run**: `timeout 120 git push -u origin auto/network-test-bench`, watch with `gh run list --branch auto/network-test-bench` and `gh run view <id> --log` (`timeout 60` each), and re-run (`gh run rerun <id>`) until the `check` job's `Machine name` lines show both `primary` and `secondary-25-10-2028`, with the same five-re-run limit and `BLOCKED: second CI machine not reached` as Task 1. Pass: each machine's `check` job ends `success` with summary lines showing the total Step 4 printed and `skipped: 0`, and the `acceptance` job ends `success`. Record the run URLs, machines, summary lines and the `acceptance` job's duration in a section "Epic branch CI (A18)" of the research note, and the CI gate 5 figure in `docs/dforge/gates.md` and the Gates section. A failing job is a bug: fix it on the branch through dforge:systematic-debugging, and push again only after asking again. On **Don't push**: leave A18 owed, set the register note of row 1 of `docs/dforge/registers/2026-11-27-network-test-bench.md` to say so (`scripts/register set`), commit it (`git commit -m "docs(registers): note A18 owed for the network test bench"`), and continue.

On **Push and run**, commit the record:

```bash
git add docs/dforge/research/2026-11-27-bench-ci-probe.md docs/dforge/gates.md docs/architecture.md
git commit -m "docs(research): record CI for the network test bench"
```
