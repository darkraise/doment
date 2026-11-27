# Network test bench — design

**Execution strategy:** sequential — inline execution
**Depth:** full — new-subsystem

## Decisions

1. **Process.** Asked: the full dforge flow, fast mode, or fast mode for the session. Answer: **"Full dforge flow
   (Recommended)"**.
2. **What "repeatable results" means.** Asked: exact (the same scenario and seed drop and delay exactly the same
   packets on every run), statistical (measured values within a tolerance, verdicts stable), or both. Answer:
   **"Exact, seeded (Recommended)"**.
3. **NAT scope in M1.** Asked: the full RFC 4787 mapping and filtering model with chaining now, one NAT type now, or no
   NAT in M1. Answer: **"Full model now (Recommended)"**.
4. **Settling CI capability.** Asked: probe the CI VM as the plan's first task (with the owner's OK before the push),
   the owner checks the host, or assume it works. Answer: **"Probe as plan task 1 (Recommended)"**.
5. **Which processes R10's acceptance runs.** Asked: the bench's own probe processes, wait for the walking skeleton,
   or add UDP to `doment-agent` and `doment` now. Answer: **"Bench probe processes (Recommended)"**.
6. **Approach.** Asked: (A) a doment-owned C# router holding a TUN device in each node's network namespace, with
   seeded fates and a user-space NAT model; (B) kernel veth, `netem` and nftables scripted in bash; (C) a loopback UDP
   proxy without namespaces. Answer: **"A: user-space router (Recommended)"**.

Approaches weighed: B was the do-less option, and decision 2 rules it out because `netem` draws from an unseeded
kernel random source; nftables also cannot express endpoint-independent or address-dependent filtering without
hand-written state. C fails "isolated networks" and would show nodes the proxy's address instead of a mapped one.

## 1. Goal and scope

R10: A scripted test bench runs two or more doment processes on isolated networks with configurable delay, jitter,
loss, rate limit and NAT behaviour, gives repeatable results, and runs in CI on this Linux machine.

Per decision 5, this epic proves R10 with the bench's own probe processes. The walking skeleton (R11) is the first
epic to run `doment-agent` and `doment` through it. "Runs in CI on this Linux machine" is read as this development
container plus both machines of the `doment-linux` pool, `primary` and `secondary-25-10-2028`, where a `check` job can
land (`docs/dforge/research/2026-11-25-ci-pool-probe.md`, "The pool has two machines").

The epic also carries the rule `docs/architecture.md` states in "Module map": the test bench is a build-only tool
under `tools/`.

In scope: IPv4 and UDP; per-direction delay, jitter, loss and rate limit; the RFC 4787 mapping and filtering behaviours
with NATs chained in series; a seeded, replayable run; a machine-readable trace and report; the probe node program;
tests in gate 2; the runner checks in `build/ci.sh verify`.

Out of scope, each recorded as a limit in `docs/architecture.md`: IPv6, TCP, ICMP and IP fragments (dropped and
counted as `unsupported`); NAT hairpinning (dropped as `hairpin`, section 5; M3's case of two peers behind one
carrier-grade NAT needs it added as a NAT option); UPnP, NAT-PMP and PCP; burst-loss models, duplication and
corruption; running the bench on Windows or macOS.

## 2. Where it stands (checked 2026-11-27)

- `tools/` holds only `framework.sh`. `doment.slnx` lists nine projects under `src/` and `tests/Doment.Core.Tests`.
- `build/Doment.Platform.targets` makes every project `portable` unless its name is listed as `linux` or `windows`;
  `build/check.sh portable` builds every portable project for linux-x64 and win-x64, and `aot` publishes every project
  with `PublishAot`.
- The build acceptance suites pin the project set. `tests/build/repository-build.acceptance.sh` pins the solution's
  projects and references (`A3_ROWS`), requires a Module map row (Kind `portable`, `Linux-bound` or `Windows-bound`)
  for every project except `Doment.Core.Tests`, and asserts `Doment.Agent` is the only linux project.
  `tests/build/repository-build-nativeaot.acceptance.sh` pins the project count at 10 ("ten projects" in its case
  descriptions), the portable step at nine projects, and one linux project.
- `build/ci.sh verify` checks `clang`, `jq`, `file`, `ps`, `pgrep`, `flock` and `zlib.h`.
- Probes on this host, 2026-11-27, as `nobody` (uid 65534) under `unshare --user --map-root-user --net`: creating a
  veth pair, `netem`, `tbf` and an nftables masquerade rule all succeed. A TUN device created through `/dev/net/tun`
  (mode 0666), moved into a child's network namespace with `ip link set <dev> netns <pid>`, still delivers that
  namespace's packets to the creating process. Under `unshare --user --map-root-user --net --pid --fork --mount
  --mount-proc --kill-child`, `nsenter -t <pid> -n` works. When the namespace's PID 1 exits, the kernel kills every
  process in the namespace, and nothing is left behind. `kernel.apparmor_restrict_unprivileged_userns` is 0 and
  `user.max_user_namespaces` is 2147483647.
- util-linux 2.41 here: the `unshare --fork` parent ignores a SIGTERM sent to it and does not forward it (the run kept
  going). A parent started as `setpriv --pdeathsig KILL -- unshare ... --kill-child`, when its own parent was killed
  with SIGKILL, took every process of the namespace with it.
- Neither CI machine has been probed for any of this.

## 3. Shape

Two projects join `doment.slnx`. Both are named as `linux` in `build/Doment.Platform.targets`:

- `tools/Doment.Bench/Doment.Bench.csproj`: the executable `doment-bench`. It targets `net10.0`, does not set
  `PublishAot` (it never ships), and references no project, so it depends on neither `Doment.Core` nor the framework.
  It handles `--help` and exits 2 with usage on bad arguments, as the doment executables do.
- `tests/Doment.Bench.Tests/Doment.Bench.Tests.csproj`: xUnit v3 under Microsoft Testing Platform, like
  `Doment.Core.Tests`. It references `Doment.Bench`.

`docs/architecture.md`'s Module map gains a `Doment.Bench` row with Kind `Linux-bound`. The suites' test-project
exemption, which today covers only `Doment.Core.Tests` as `portable`, gains `Doment.Bench.Tests` as `linux`.

`bash tools/bench.sh <arguments>` builds the bench in Debug and runs it, so later epics have one command.

Inside `Doment.Bench`, each unit has one job, and only the last two touch the operating system:

| Unit | Job |
|---|---|
| Scenario | Parse and validate the scenario file into an immutable model |
| Packet | Read and rewrite IPv4 and UDP headers, with checksums |
| Fate | The seeded generator: a pure function from (seed, queue, packet identity, draw) to a 64-bit value |
| Queue | One direction of one attachment: loss, then the rate limit, then delay and jitter |
| Nat | The mapping table, filtering and port assignment for one NAT |
| Router | Tags each packet with its identity and moves it through networks, NATs and queues |
| Trace | The packet trace and the report |
| Namespaces | The prerequisite check, the namespace launch, TUN devices, starting and configuring nodes |
| Probe | The `probe` commands, the node program the tests run |

Everything above Namespaces runs against a clock interface and in-memory packet sources and sinks, so its tests need
no namespaces.

## 4. The scenario file

JSON, read with a source-generated `System.Text.Json` context; any unknown property is an error.

```json
{
  "seed": 42,
  "timeoutSeconds": 30,
  "networks": [
    { "name": "internet", "subnet": "203.0.113.0/24" },
    { "name": "home", "subnet": "192.168.1.0/24" }
  ],
  "nats": [
    { "name": "home-nat", "inside": "home", "outside": "internet", "address": "203.0.113.10",
      "type": "port-restricted-cone", "ports": "preserve", "mappingTimeoutSeconds": 120 }
  ],
  "nodes": [
    { "name": "reflector", "network": "internet", "address": "203.0.113.20",
      "command": ["probe", "reflect", "--port", "4000"] },
    { "name": "client", "network": "home", "address": "192.168.1.2", "wait": true,
      "command": ["probe", "send", "--to", "203.0.113.20:4000", "--count", "1000", "--interval-us", "500"],
      "up": { "delayMs": 20, "jitterMs": 5, "lossPercent": 1, "rateKbps": 10000, "queueBytes": 65536 } }
  ]
}
```

- **Networks** have a name and an IPv4 subnet; subnets may not overlap.
- **Attachments** are every node and both sides of every NAT. Each has an optional `up` profile (traffic leaving it
  into its network) and `down` profile (traffic arriving from its network). A NAT's two sides are written
  `insideUp`, `insideDown`, `outsideUp` and `outsideDown`, and are the attachments `<nat>.inside` and `<nat>.outside`.
  A profile's fields are all optional and default to no impairment: `delayMs` (0 or more), `jitterMs` (0 to
  `delayMs`), `lossPercent` (0 to 100), `rateKbps` (unlimited when absent) and `queueBytes` (default 65536, used only
  with a rate).
- **NATs** connect an inside network to an outside network at one outside address. `type` is a preset, or `mapping`
  and `filtering` are given explicitly, each `endpoint-independent`, `address-dependent` or
  `address-and-port-dependent`. The presets are `full-cone` (independent, independent), `restricted-cone`
  (independent, address), `port-restricted-cone` (independent, address-and-port) and `symmetric`
  (address-and-port, address-and-port). `ports` is `preserve` (keep the inside port when it is free on the outside
  address, else take the next free port above it) or `random` (seeded). `mappingTimeoutSeconds` defaults to 120 and
  is refreshed by outbound packets only. A network is the inside of at most one NAT, so NATs form a tree, and chaining
  them gives double NAT and carrier-grade NAT (a `100.64.0.0/10` network between two NATs).
- **Nodes** have a network, an address in its subnet, a `command` and optional `env`. A command whose first word is
  `probe` runs the bench's own probe; any other command runs as given, so the walking skeleton can name
  `doment-agent`. Nodes with `"wait": true` (at least one) must exit; the run ends when they all have, and every
  other node is then stopped.

Validation names the JSON path of the first error: overlapping subnets, an address outside its subnet or used twice,
duplicate names, an unknown network, a network that is the inside of two NATs, a NAT cycle, a value out of range, an
unknown property.

## 5. Running a scenario

```
doment-bench run <scenario.json> --out <dir> [--seed <n>]
doment-bench probe <send|echo|reflect|recv> ...
```

`--seed` overrides the file's seed.

**Prerequisites.** `run` first checks that `unshare`, `nsenter`, `setpriv` and `ip` are on `PATH`. It then runs
`unshare` with exactly the flags of the run below, executing a check that opens `/dev/net/tun` read-write inside the
namespace. A failure exits 4 with a message naming the missing command, or the `unshare` flag or device that was
refused. `DOMENT_BENCH_TUN` overrides the device path, for tests only.

**Launch.** The bench the caller started (the outer bench) stays the parent for the whole run. From its main thread
(a parent-death signal fires when the thread that started the child exits, so it must not be a pool thread), it starts
`setpriv --pdeathsig KILL -- unshare --user --map-root-user --net --pid --fork --mount --mount-proc --kill-child --
<bench> inner ...`, with a pipe on the inner bench's standard input. The inner bench is PID 1 of a namespace that holds
only loopback and the bench's TUN devices, with no path to the host's networks. On INT or TERM, the outer bench writes
`stop` to the pipe; the inner bench stops every node, writes the report, and exits 3; the outer bench exits with the
inner bench's code. A SIGKILL on the outer bench fires the parent-death signal on `setpriv`'s process, now
`unshare`. `--kill-child` then kills the inner bench, and the kernel ends every process in the namespace.

**Nodes.** For each node the inner bench starts `unshare --net -- sh -c 'read _; exec "$@"' sh <command>`, with a pipe
on standard input. Each node starts with default signal dispositions and an empty signal mask. The bench:

1. waits, for up to 5 seconds, until `/proc/<pid>/ns/net` differs from its own, so that the node has entered its new
   namespace;
2. creates a TUN device, moves it into that namespace, and checks through `nsenter` that it is there;
3. through `nsenter`, gives it the node's address, a 1500-byte MTU and a default route, and turns IPv6 off;
4. writes one line to the pipe, so the node's command starts with its network already up.

The node's standard output and error go to `<dir>/nodes/<name>.log`. When any step fails, the run ends with exit 5.
The bench writes the node, the step, the command line and that command's standard error to its own standard error and
to `report.json`, then stops every node it started.

**Routing.** The router reads every TUN device. Each IPv4 packet read from a node gets its identity (section 6). The
router finds the sender's network, then delivers to the attachment that owns the destination address on that
network. When none does, and the network is the inside of a NAT, it translates outward and repeats on the outside
network. A packet addressed to the outside address of a NAT the packet has already been translated by is dropped as
`hairpin`. Any other packet with no owner is dropped as `no-route`. A packet to a NAT's outside address passes that
NAT's filter (or is dropped as `filtered`), is translated inward and is delivered on the inside network. On each hop,
the packet passes the sender's `up` queue, then the receiver's `down` queue.

**Exit codes:** 0 when every waited node exited 0; 1 when one exited non-zero (the report names each); 2 for a usage
or scenario error; 3 when `timeoutSeconds` passed or the run was stopped; 4 when a prerequisite is missing; 5 when
setting up a node failed.

## 6. Fates, queues and repeatability

When the router reads a packet from a node's TUN device, it tags the packet with its identity: the sending node, the
packet's source and destination address and port as sent (before any NAT), and its sequence number in that flow from
that node, starting at 0. A single socket's packets reach the TUN device in the order the node sent them, so the
identity depends only on what the node sent, not on timing. Translation does not change it.

A queue processes each packet in three steps:

1. **Loss.** The packet is dropped as `loss` when its loss draw falls below `lossPercent`.
2. **Rate limit.** First in, first out, at `rateKbps`, counting IPv4 packet bytes (header and payload). A packet
   whose bytes would take the backlog above `queueBytes` is dropped as `queue`.
3. **Delay.** The packet leaves after `delayMs` plus its jitter draw, uniform in [−`jitterMs`, +`jitterMs`]. Packets can
   overtake each other, as with `netem`.

Each draw is `Fate(seed, queue, identity, draw)`: SplitMix64 applied to a fixed combination of its inputs. `queue` is
the attachment name and direction, and `draw` is 0 for loss and 1 for jitter. NAT port assignment with
`ports: random` uses the same function, with the NAT's name as the queue, the inside endpoint (and for dependent
mappings the destination) in place of the identity, and the attempt number as the draw. Not `System.Random`, whose
algorithm .NET does not promise to keep, and not `HashCode`, which is seeded per process.

So a packet meets the same loss and jitter draws at every queue on every run with the same seed, however packets are
reordered by jitter, dropped by a full queue, or encrypted with keys that change between runs. The condition is that
each node sends the same packets of each flow in the same order. Two things depend on real time and are not
repeatable: which packets a full rate-limited queue drops, and when a mapping expires. Neither changes the draws of any
other packet, and the trace keeps them apart by fate.

The scheduler holds delayed packets in a priority queue on a monotonic clock. It waits until about 200 µs before the
next deadline and spins the rest of the way. For each packet it records its lateness, the time it was written to the
TUN device minus its scheduled time.

## 7. Trace and report

- `<dir>/trace.jsonl`: one JSON object per packet per queue, in the order decided:
  `{"t":<µs since start>,"queue":"<attachment>/<up|down>","node":"<sender>","flow":"<src>:<port>><dst>:<port>",
  "seq":<sequence>,"bytes":<size>,"fate":"<delivered|loss|queue|filtered|hairpin|no-route|unsupported>",
  "delayUs":<assigned delay>}`, where `flow` and `seq` are the identity's; plus one object per NAT mapping created or
  expired.
- `<dir>/report.json`: the seed, the SHA-256 of the scenario file, the exit code, and a setup failure's details. Per
  node: its state (an exit code, `stopped`, or `running-at-timeout`), start and end times in µs, its TUN device's
  transmit drops (from `ip -s link` through `nsenter`), and its UDP receive-buffer errors (`RcvbufErrors` from its
  namespace's `/proc/net/snmp`). Per queue: the packet and byte counts for each fate, the p50 and p99 of the assigned
  delay, and the p50 and p99 of the lateness.
- The probe's own files: `probe send --out <file>` paces at `--interval-us` (default 100) and `probe recv --out
  <file>` asks for a 4 MiB receive buffer. Each writes one line per packet with its sequence number and its send or
  receive time. All processes read one monotonic clock (`CLOCK_MONOTONIC`, which `Stopwatch` uses on Linux), so
  one-way delay is measured directly. `probe reflect` answers every datagram with the source address and port it saw.

## 8. Tests, gates and CI

`Doment.Bench.Tests` runs in gate 2 (`bash build/check.sh test`), on this host and in CI's `check` job. Its unit tests
cover Scenario, Packet, Fate, Queue and Nat against a virtual clock. Its end-to-end tests start `doment-bench run` as
a child process on generated scenarios, all in one test collection that runs one test at a time. Assertions on
values the seed fixes (the assigned delays, the loss sets, NAT behaviour) are exact. Assertions on measured time have
bounds meant for a loaded shared host. The tighter idle-host precision is a demonstration (A25).

When a prerequisite is missing, an end-to-end test fails with the bench's exit-4 message; it is never skipped, so CI
cannot pass while the bench is unexercised.

The pinned values the epic changes, all build files, so gate 5 applies to the branch:

- `build/Doment.Platform.targets`: `Doment.Bench` and `Doment.Bench.Tests` in the `linux` name list.
- `tests/build/repository-build.acceptance.sh`: two `A3_ROWS` rows (`Doment.Bench` with no reference,
  `Doment.Bench.Tests` referencing `Doment.Bench.csproj`); the test-project exemption extended as section 3 says; the
  linux-project assertion becoming `Doment.Agent Doment.Bench Doment.Bench.Tests`.
- `tests/build/repository-build-nativeaot.acceptance.sh`: the project count 10 to 12 and its "ten projects"
  descriptions; the linux-project count 1 to 3, naming the three. The portable count stays at nine.
- `build/ci.sh verify`: `ip` (`iproute2`), `unshare`, `nsenter` and `setpriv` (`util-linux`) join its tool list, and it
  fails with an annotation when `/dev/net/tun` cannot be opened read-write (`DOMENT_CI_TUN` overrides the path for
  the suite's stand-ins). `tests/build/ci-pushed-branches.acceptance.sh` gains a stand-in case for each.

`docs/architecture.md` gains a "Network test bench" section covering the command, the scenario fields, the exit codes,
the fate rules, the limits from section 1 and the prerequisites. The Module map row, the Solution paragraph and the
Runners package list (`iproute2`) change with it, and so does the `verify` bullet.

**Plan task 1** is the CI probe (decision 4). A throwaway branch carries one job on `[self-hosted, doment-linux]`. It
prints the `unshare`, `setpriv` and util-linux versions, runs section 5's prerequisite check as a shell script, and
moves a TUN device into a child namespace (section 2). It also prints what systemd shows of the runner unit's
`RestrictNamespaces`, `PrivateDevices`, `PrivateUsers` and `ProtectProc`. The branch is pushed only after the owner's
OK in that session. The job is re-run until each of the two machines has run it, telling them apart by the log
header's `Machine name`. Both results are recorded in `docs/dforge/research/`. If any check fails on either machine,
the plan stops for the owner's ruling before the rest is built.

## Acceptance

A1. [test, high] A scenario with two nodes on one network and no impairment delivers all 10,000 probe packets from sender to receiver; the trace counts 10,000 `delivered` on each queue, and the report shows 0 TUN transmit drops and 0 receive-buffer errors for both nodes.
A2. [test, high] With `lossPercent` 5 on the sender's `up` queue and seed 42, 20,000 probe packets lose between 4.5% and 5.5%; the trace's `loss` count equals the count of sequence numbers missing at the receiver, and the report's kernel drop counters are 0.
A3. [test, high] With `jitterMs` 10 on the sender's `up` queue and `lossPercent` 5 on the receiver's `down` queue, three runs with the same seed give the same set of lost probe sequence numbers and the same `delayUs` for each sequence number at each queue; a run with a different seed gives a different set.
A4. [test, high] With `delayMs` 40 and `jitterMs` 10, every assigned delay in the trace is between 30 ms and 50 ms; every measured one-way delay is at least 30 ms, and the measured mean is within 2 ms of the assigned mean.
A5. [test, medium] Over 2,000 delayed packets, the report's p99 lateness is at most 5 ms. Q: is 5 ms the right bound for gate 2 on the shared CI machines, given that A25 demonstrates 1 ms on an idle host?
A6. [test, high] With `rateKbps` 10000, a sender offering 20 Mbit/s for 5 seconds is received at between 9.5 and 10.5 Mbit/s of IPv4 bytes, and the excess appears in the trace as `queue` drops.
A7. [test, high] For each of the nine mapping and filtering combinations, an RFC 5780-style check from an inside node against two reflectors, on two addresses with two ports each, observes the configured mapping (same or different outside port per destination) and filtering (which unsolicited senders get through).
A8. [test, high] Through a double NAT, and through a carrier-grade NAT (home NAT inside a `100.64.0.0/10` network inside a second NAT), a reflector sees the outermost NAT's outside address, and its replies reach the inside node.
A9. [test, high] A mapping idle for longer than `mappingTimeoutSeconds` (2 in the test) expires: the trace records the expiry, and an inbound packet to it is dropped as `filtered`.
A10. [test, neg, high] A node cannot reach another network's private address when no NAT path leads there, or any address on the host's own networks: each such packet is dropped as `no-route`, and a UDP listener the test opens on a host address receives nothing.
A11. [test, high] Each invalid scenario in a table (overlapping subnets, an address outside its subnet, a duplicate name, an unknown network, two NATs with one inside network, a NAT cycle, `jitterMs` above `delayMs`, an unknown property) makes `run` exit 2 with a message naming the JSON path.
A12. [test, high] With a prerequisite missing (`PATH` without `unshare`; `DOMENT_BENCH_TUN` naming a path that cannot be opened), `run` exits 4, names the missing item, and starts no node.
A13. [test, neg, high] After a normal run, a timed-out run, a run whose outer bench gets SIGTERM (exit 3, with `report.json` written), and a run whose outer bench is killed with SIGKILL, no process the run started is alive, and the host namespace shows no new network interface.
A14. [test, high] `run` exits 1 when a waited node exits non-zero, with that node's name and code in the report, and its output is in `<dir>/nodes/<name>.log`.
A15. [test, neg, high] An IPv4 TCP packet, an ICMP echo, and an IPv4 fragment are not forwarded; each is counted as `unsupported`.
A16. [test, high] Gates 1 to 4 pass with `Doment.Bench` and `Doment.Bench.Tests` in `doment.slnx`, both `linux`; the portable step still builds nine projects, and `aot` publishes no bench.
A17. [test, medium] `Doment.Bench.Tests` finishes in under 120 seconds on this host. Q: is 120 seconds an acceptable addition to gate 2 on every change?
A18. [demo, high] On the pushed epic branch, the CI `check` job ends `success` on each of the two machines (re-run until both have run it), with `Doment.Bench.Tests` passed and its end-to-end tests run, not skipped; the `acceptance` job ends `success`.
A19. [demo, high] `docs/architecture.md` holds the "Network test bench" section, the `Doment.Bench` Module map row with Kind `Linux-bound`, the Solution paragraph naming both projects, `iproute2` in the Runners list, and the `verify` bullet naming the new checks.
A20. [test, neg, high] A packet from an inside node to its own NAT's outside address is not delivered and is counted as `hairpin`.
A21. [test, high] When a node setup step fails (a stand-in `ip` first on `PATH` that fails on `addr add`), `run` exits 5; standard error and `report.json` name the node, the step, the command and its error output, and no process the run started is left alive.
A22. [test, high] Twenty nodes started at once each see their own address on their TUN device in the first command they run, and each node's `/proc/<pid>/status` shows `SigIgn` and `SigBlk` of 0.
A23. [test, high] `build/ci.sh verify` fails with an annotation naming the package when a stand-in tree lacks `ip`, `unshare`, `nsenter` or `setpriv`, and naming the device when `DOMENT_CI_TUN` cannot be opened read-write.
A24. [test, neg, high] With `lossPercent` 0 and no rate limit, no packet in any end-to-end test's trace has a fate other than `delivered`, except those the test sends on purpose to unreachable, hairpin or unsupported destinations.
A25. [demo, high] On this host, idle, a run of 2,000 packets with `delayMs` 20 reports a p99 lateness of at most 1 ms.

## Riskiest assumption

That both CI machines let `ghrunner`, inside its ghr systemd service, create an unprivileged user namespace with
network, PID and mount namespaces and a fresh `/proc`, open `/dev/net/tun`, and run `ip`, `nsenter` and `setpriv`. A
systemd unit's `RestrictNamespaces=`, `PrivateDevices=`, `PrivateUsers=` or `ProtectProc=` would block part of it, and
the two machines have differed before (`file`, research note). This host passes all of it (section 2, 2026-11-27).
Unverified — the plan's first task verifies it on both machines.

## Critic findings

From `dforge:judge-opus`, 2026-11-27: 1 Blocker, 4 High, 6 Medium, 2 Nit; all fixed in this revision.

- [Blocker, fixed] Fates keyed on arrival order are not repeatable once jitter reorders or a full queue drops packets.
  The critic proposed hashing packet bytes. That fails for encrypted doment traffic, whose bytes change every run, so
  the fix instead tags each packet at the sender's TUN read with (node, flow as sent, sequence) and keys every draw on
  that (section 6). A3 now runs jitter upstream of loss and compares lost sequence numbers.
- [High, fixed] The TUN device could be moved before the node entered its namespace: section 5 step 1 waits on
  `/proc/<pid>/ns/net`, step 2 checks the move, and A22 starts twenty nodes at once.
- [High, fixed] The CI pool has two machines: section 1, plan task 1 and A18 cover both.
- [High, fixed] Timing assertions too tight for shared CI: the end-to-end tests run one at a time, the assertions on
  seeded values are exact, measured bounds are loosened (A4, A5, A6), and the idle-host precision is the demo A25.
  Task 1 does not measure timer precision, because A5 and A18 on both machines show it with the bench's own code.
- [High, fixed] The suites' pinned linux-project assertions, Module map Kind and "ten projects" wording: section 8
  lists each.
- [Medium, fixed] No outcome for a setup failure: exit 5 and A21.
- [Medium, fixed] The prerequisite check used fewer flags than the run: it now runs the run's exact flags and opens
  the device inside.
- [Medium, fixed] SIGTERM is not forwarded by `unshare --fork`: confirmed on util-linux 2.41 (section 2). The outer
  bench now stays the parent, forwards a stop through a pipe, and relies on `setpriv --pdeathsig KILL` for SIGKILL.
  Nodes start with default signal dispositions (A22), and A13 adds SIGTERM.
- [Medium, fixed] Kernel drops outside the router were invisible: the probe paces and asks for a large receive
  buffer, and the report carries TUN transmit drops and `RcvbufErrors` (A1, A2).
- [Medium, fixed] Hairpin had an unstated outcome: fate `hairpin` (section 5, A20), and the limit names M3's need.
- [Medium, fixed] `build/ci.sh verify` did not check the new requirements: section 8 and A23.
- [Nit, fixed] The report did not say which nodes were running at a timeout: per-node state and times (section 7).
- [Nit, fixed] `Doment.Core` was referenced for one type: the bench references no project (section 3).
