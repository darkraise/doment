# Network test bench — design

**Execution strategy:** sequential — inline execution
**Depth:** full — new-subsystem

## Decisions

1. **Process.** Asked: the full dforge flow, fast mode, or fast mode for the session. Answer: **"Full dforge flow
   (Recommended)"**.
2. **What "repeatable results" means.** Asked: exact (the same scenario and seed drop and delay exactly the same
   packets on every run), statistical (measured values within a tolerance, verdicts stable), or both. Answer:
   **"Exact, seeded (Recommended)"**. Its consequence under approach A: exact means the k-th packet a node sends on a
   flow meets the same loss and jitter draws at every queue on every run. Four things are not exact, because they
   depend on real time: which packets a full rate-limited queue drops; when a mapping expires; which of two inside
   endpoints gets a contended outside port; and, once jitter reorders requests, which request the k-th reply of a
   reflecting node answers. Exactness also assumes each node first uses its unbound sockets in the same order on
   every run (section 6).
3. **NAT scope in M1.** Asked: the full RFC 4787 mapping and filtering model with chaining now, one NAT type now, or no
   NAT in M1. Answer: **"Full model now (Recommended)"**.
4. **Settling CI capability.** Asked: probe the CI VM as the plan's first task (with the owner's OK before the push),
   the owner checks the host, or assume it works. Answer: **"Probe as plan task 1 (Recommended)"**.
5. **Which processes R10's acceptance runs.** Asked: the bench's own probe processes, wait for the walking skeleton,
   or add UDP to `doment-agent` and `doment` now. Answer: **"Bench probe processes (Recommended)"**.
6. **Approach.** Asked: (A) a doment-owned C# router holding a TUN device in each node's network namespace, with
   seeded fates and a user-space NAT model; (B) kernel veth, `netem` and nftables scripted in bash; (C) a loopback UDP
   proxy without namespaces. Answer: **"A: user-space router (Recommended)"**.

7. **A5's bound.** Asked at the spec review whether 5 ms p99 lateness is the right gate-2 bound for the shared CI
   machines. Answer: **"Right"**.
8. **A17's budget.** Asked at the spec review whether 120 seconds for `Doment.Bench.Tests` is acceptable, given gate
   5's six further runs. Answer: **"Right"**.
9. **Hairpinning.** Asked at the spec review (Fable left it undecided) whether hairpinning stays out of M1, dropped as
   `hairpin`. Answer: **"Keep out of M1 (Recommended)"**.
10. **Gate 5 cost.** Asked at the spec review (Fable left it undecided) whether to accept the bench tests' cost in gate
    5, share one test-step run between suite cases, or add a switch that skips them. Answer: **"Accept it
    (Recommended)"**: the recorded gate 5 durations are updated (section 8).
11. **Adjacent finding.** Asked at the spec review whether to fold in row 5 of
    `docs/dforge/registers/2026-11-27-gates-declared.md`: a stray standard-error line from t_A19's
    `/proc/$q/cmdline` read in `tests/build/repository-build-nativeaot.acceptance.sh`, a file this epic edits. Answer:
    **"Fold it in (Recommended)"** (section 8, A30).

Finish: merge

Worktree: in-place

Approaches weighed: B was the do-less option, and decision 2 rules it out because `netem` draws from an unseeded
kernel random source; nftables also cannot express endpoint-independent or address-dependent filtering without
hand-written state. C fails "isolated networks" and would show nodes the proxy's address instead of a mapped one.

## 1. Goal and scope

R10: A scripted test bench runs two or more doment processes on isolated networks with configurable delay, jitter,
loss, rate limit and NAT behaviour, gives repeatable results, and runs in CI on this Linux machine.

Per decision 5, this epic proves R10 with the bench's own probe processes. The walking skeleton (R11) is the first
epic to run `doment-agent` and `doment` through it. "Runs in CI on this Linux machine" is read as this development
container plus both machines of the `doment-linux` pool, `primary` and `secondary-25-10-2028`, where a `check` job can
land (`docs/dforge/research/2026-11-25-ci-pool-probe.md`, "The pool has two machines"). Amended 2026-11-30 (owner, amendment A14): on those two machines the bench's tests are skipped with a CI warning while they refuse unprivileged user namespaces; this host runs them.

The epic also carries the rule `docs/architecture.md` states in "Module map": the test bench is a build-only tool
under `tools/`.

In scope: IPv4 and UDP; per-direction delay, jitter, loss and rate limit; the RFC 4787 mapping and filtering behaviours
with NATs chained in series; a seeded, replayable run; a machine-readable trace and report; the probe node program;
tests in gate 2; the runner checks in `build/ci.sh verify`.

Out of scope, each recorded as a limit in `docs/architecture.md`: IPv6, TCP, ICMP and IP fragments (dropped and
counted as `unsupported`); NAT hairpinning (dropped as `hairpin`, section 5; M3's case of two peers behind one
carrier-grade NAT needs it added as a NAT option); UPnP, NAT-PMP and PCP; burst-loss models, duplication and
corruption; running the bench on Windows or macOS; and exactness for the four time-dependent outcomes decision 2
names. Three limits come from naming ports (section 6):

- A node that binds a fixed port must pick one outside the kernel's ephemeral range; the probe's `--bind` and `--port`
  refuse a port inside it.
- A node whose first sends from two unbound sockets race does not get the same port ordinals on every run.
- A packet can be addressed to an ephemeral port before its owner has sent from it, or to a mapping of such a port
  that does not exist when the packet is read (expired, or guessed ahead). It is keyed by the raw number, and its
  draws are not repeatable.

## 2. Where it stands (checked 2026-11-27)

- `tools/` holds only `framework.sh`. `doment.slnx` lists nine projects under `src/` and `tests/Doment.Core.Tests`.
- `build/Doment.Platform.targets` makes every project `portable` unless its name is listed as `linux` or `windows`;
  `build/check.sh portable` builds every portable project for linux-x64 and win-x64, and `aot` publishes every project
  with `PublishAot`. `build/check.sh test` runs `dotnet test --solution doment.slnx` and, on success, prints only
  `check: test ok`.
- The build acceptance suites pin the project set. `tests/build/repository-build.acceptance.sh` pins the solution's
  projects and references (`A3_ROWS`), requires a Module map row (Kind `portable`, `Linux-bound` or `Windows-bound`)
  for every project except `Doment.Core.Tests`, asserts `Doment.Agent` is the only linux project, and lists the
  expected output names (`A19_NAMES`). `tests/build/repository-build-nativeaot.acceptance.sh` pins the project count
  at 10 ("ten projects" in its case descriptions), the portable step at nine projects, and one linux project, and
  builds project paths from `src/` names (`proj_path`, `projects_all`). Gate 5 runs `build/check.sh`'s test step six
  times across these suites.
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
  It handles `--help` and exits 2 with usage on bad arguments, as the doment executables do. Wherever it starts
  itself (`<bench>` below), it uses its own process path.
- `tests/Doment.Bench.Tests/Doment.Bench.Tests.csproj`: xUnit v3 under Microsoft Testing Platform, like
  `Doment.Core.Tests`. It references `Doment.Bench` and starts the bench from that project's output in the same
  configuration as the tests (Release under `build/check.sh`).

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
      "command": ["probe", "send", "--to", "203.0.113.20:4000", "--count", "1000", "--interval-us", "500",
                  "--out", "client.tsv"],
      "up": { "delayMs": 20, "jitterMs": 5, "lossPercent": 1, "rateKbps": 10000, "queueBytes": 65536 } }
  ]
}
```

- **Networks** have a name and an IPv4 subnet. Subnets on one chain, from a network out to its outermost NAT, may
  not overlap; networks on different chains may (two homes on `192.168.1.0/24` behind different NATs). An address is
  unique within its network.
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
  (address-and-port, address-and-port). `ports` is `preserve` or `random` (seeded). With `preserve`, a new mapping
  keeps the inside port when it is free, else takes the next free port above it. A port is free when no mapping of
  that NAT uses it, whatever the mapping's destination, so a `symmetric` NAT gives each destination a different port.
  `mappingTimeoutSeconds` defaults to 120 and is refreshed by outbound packets only. A network is the inside of at
  most one NAT, so NATs form a tree, and chaining them gives double NAT and carrier-grade NAT (a `100.64.0.0/10`
  network between two NATs).
- **Nodes** have a network, an address in its subnet, a `command` and optional `env`. A command whose first word is
  `probe` runs the bench's own probe; any other command runs as given, so the walking skeleton can name
  `doment-agent`. A node runs as the mapped root of the user namespace, in `<dir>/nodes/<name>/` as its working
  directory, with the bench's environment plus `env`. Nodes with `"wait": true` (at least one) must exit; the run ends
  when they all have, and every other node is then stopped.
- **`timeoutSeconds`** defaults to 60.

Validation names the JSON path of the first error: overlapping subnets on one chain, an address outside its subnet
or used twice in one network, duplicate names, an unknown network, a network that is the inside of two NATs, a NAT
cycle, a value out of range, an unknown property. An `--out` directory that already exists, or cannot be created, is
also exit 2.

## 5. Running a scenario

```
doment-bench run <scenario.json> --out <dir> [--seed <n>]
doment-bench probe <send|echo|reflect|recv> ...
```

`--seed` overrides the file's seed.

**Prerequisites.** `run` first checks that `unshare`, `nsenter`, `setpriv` and `ip` are on `PATH`. It then runs the
whole launch line below, `setpriv --pdeathsig KILL --` included, with a check in place of the inner bench that opens
`/dev/net/tun` read-write inside the namespace. A failure exits 4. The message names a missing command, or carries the
failing command line and its standard error. `DOMENT_BENCH_TUN` overrides the device path, for tests only.

**Launch.** The bench the caller started (the outer bench) stays the parent for the whole run. From its main thread
(a parent-death signal fires when the thread that started the child exits, so it must not be a pool thread), it starts
`setpriv --pdeathsig KILL -- unshare --user --map-root-user --net --pid --fork --mount --mount-proc --kill-child --
<bench> inner ...`, with a pipe on the inner bench's standard input. The inner bench is PID 1 of a namespace that holds
only loopback and the bench's TUN devices, with no path to the host's networks.

- On INT or TERM, the outer bench writes `stop` to the pipe; the inner bench stops every node, writes the report, and
  exits 3.
- When the inner bench has not ended `timeoutSeconds` plus 10 seconds after the launch, the outer bench kills the
  launch.
- A SIGKILL on the outer bench fires the parent-death signal on `setpriv`'s process, now `unshare`. `--kill-child`
  then kills the inner bench, and the kernel ends every process in the namespace.

**Nodes.** The inner bench starts each node through `posix_spawn`, with `POSIX_SPAWN_SETSIGDEF` covering every signal
and `POSIX_SPAWN_SETSIGMASK` set to the empty mask, so a node starts with default dispositions and nothing blocked
even when the bench inherited ignored signals (as under `build/check.sh`, whose calls run as background jobs of a
non-interactive shell). The spawned command is `unshare --net -- sh -c 'read _; exec "$@"' sh <command>`, with a pipe
on standard input. The bench then:

1. waits, for up to 5 seconds, until `/proc/<pid>/ns/net` differs from its own, so that the node has entered its new
   namespace; it then opens that file and holds the descriptor until `report.json` is written, so the namespace and
   its device outlive the node's process; every later step reaches the namespace through that descriptor
   (`nsenter --net=/proc/<inner bench pid>/fd/<n>` and `ip link set <dev> netns <that path>`), not through the PID,
   because .NET opens files close-on-exec and a child cannot use its own `/proc/self/fd`;
2. creates a TUN device, moves it into that namespace, and checks that it is there;
3. gives it the node's address, a 1500-byte MTU and a default route, brings `lo` up, and turns IPv6 off;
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
the packet passes the sender's `up` queue, then the receiver's `down` queue. A packet released for a node whose
process has exited is not written to its device and is counted as `node-exited`. A node counts as exited from the
moment the bench has reaped its process; a packet released before that moment is written and counts as `delivered`.
A node is its started process, so a command that leaves a child behind and exits is treated as exited.

**End of run.** When the last waited node exits, the router marks that time. It keeps running until the device of
every exited node has been read empty, and every packet read before the mark, or read from an exited node, has met
its fate. A packet read after the mark from a node that is still running is dropped as `run-ended`. The bench then
stops the other nodes, reads each node's counters through its held descriptor, and writes the report.

**Exit codes,** checked in this order:

1. 2 for a usage or scenario error, and 4 for a missing prerequisite, both before any node starts.
2. 5 when setting up a node failed.
3. 3 when the run was stopped or `timeoutSeconds` passed, whatever the nodes exited with.
4. 1 when any node exited non-zero before the run ended, waited or not; the report names each.
5. 0 otherwise.
6. 6 from the outer bench when the inner bench ended by a signal, ended with a code outside 0 to 5, exited 1 without
   a report, or was killed after `timeoutSeconds` plus 10 seconds. The outer bench prints which of the four happened.
   The third is a signal too, or a launch that failed: the `unshare` of util-linux 2.39 (Ubuntu 24.04) exits 1 when
   SIGKILL ends its child (amended 2026-12-22).

## 6. Fates, queues and repeatability

When the router reads a packet from a node's TUN device, it tags the packet with its identity. The kernel picks an
unbound socket's port at random on every run, so the identity names ports rather than using their numbers.

**Port names.** At setup the bench reads `net.ipv4.ip_local_port_range` in each node's namespace (32768 to 60999 by
default). A port outside that range is named by its number. A port inside it, on a node's address, is named by its
ordinal among that node's ports in the range, in order of first use as a source port. Until the node has sent from
it, the port keeps its number.

**The identity holds:**

- the sending node;
- the source port's name;
- the destination's name;
- the sequence number among that node's packets with the same source and destination names, starting at 0.

**The destination's name** is fixed when the packet is read:

- For a node's address, it is the address and the port's name on that node.
- For a NAT's outside address and a port that a mapping holds at that moment, it can follow the mapping's inside
  source inward through chained NATs to a node's port that is named by ordinal. In that case it is the NAT's address,
  that node and that ordinal.
- In every other case, it is the address and port as sent.

The owner of a destination address is found from the scenario alone (the sender's network, then outward), so naming
adds no dependence on timing beyond the limits in section 1. A single socket's packets reach the TUN device in the
order the node sent them. So the identity depends only on what the node sent and in what order, not on timing.
Translation does not change it, and the trace still prints the real addresses and ports. A simpler rule, the ordinal
of the destination among one socket's destinations in order of first use, was rejected: two clients that first
contact one server at about the same time would swap the draws of the server's two reply flows.

A queue processes each packet in three steps:

1. **Loss.** The packet is dropped as `loss` when its loss draw falls below `lossPercent`.
2. **Rate limit.** First in, first out, at `rateKbps`, counting IPv4 packet bytes (header and payload). A packet
   whose bytes would take the backlog above `queueBytes` is dropped as `queue`.
3. **Delay.** The packet leaves after `delayMs` plus its jitter draw, uniform in [−`jitterMs`, +`jitterMs`]. Packets can
   overtake each other, as with `netem`.

Each draw is `Fate(seed, queue, identity, draw)`: SplitMix64 applied to a fixed combination of its inputs. `queue` is
the attachment name and direction, and `draw` is 0 for loss and 1 for jitter. NAT port assignment with
`ports: random` uses the same function, and the attempt number is the draw. The key is made of:

- the NAT's name;
- the identity's sending node and source-port name;
- the destination's name, to the precision (address, or address and port) of the most specific mapping type among
  this NAT and the NATs inside it on the packet's chain.

So a NAT outside a `symmetric` NAT tells apart the two outer mappings one inside socket needs.
The generator is not `System.Random`, whose algorithm .NET does not promise to keep, and not `HashCode`, which is
seeded per process.

So a packet meets the same loss and jitter draws at every queue on every run with the same seed, however packets are
reordered by jitter, dropped by a full queue, or encrypted with keys that change between runs. The condition is that
each node sends the same packets of each flow in the same order, and first uses its unbound sockets in the same
order. The four outcomes decision 2 names depend on real
time and are not exact. None of them changes the draws of any other packet, and the trace keeps them apart by fate.

The scheduler holds delayed packets in a priority queue on a monotonic clock. It waits until about 200 µs before the
next deadline and spins the rest of the way. At every queue's release it records the packet's lateness: the release
time minus the scheduled time.

## 7. Trace, report and probe

- `<dir>/trace.jsonl` holds one JSON object per packet per queue, in the order decided:
  `{"t":<µs since start>,"queue":"<attachment>/<up|down>","node":"<sender>","id":"<source name>><destination name>",
  "flow":"<src>:<port>><dst>:<port>","seq":<sequence>,"bytes":<size>,"fate":"<delivered|loss|queue>",
  "delayUs":<assigned delay>}`.
  - `id` and `seq` are the identity's, so two runs compare line by line. `flow` is the real addresses and ports at
    that queue, which differ between runs for an unbound socket.
  - `delayUs` is `delayMs` plus the jitter draw; time spent in the rate queue is not included.
  - Drops the router makes outside any queue (`no-route`, `hairpin`, `filtered`, `unsupported`, `node-exited`,
    `run-ended`) are
    lines with `"queue":"router"`. A packet without ports (ICMP, a later fragment) has a `flow` of addresses only and
    no `seq`.
  - The trace also holds one object for each NAT mapping created or expired.
- `<dir>/report.json` holds the seed, the SHA-256 of the scenario file, the exit code, and a setup failure's details.
  - Per node: its state (an exit code, `stopped`, or `running-at-timeout`), its start and end times in µs, and its
    kernel counters, read through the held namespace descriptor: the TUN device's transmit drops (`ip -s link`) and
    the `Udp:` line's `RcvbufErrors`, `SndbufErrors`, `InCsumErrors` and `NoPorts` (`/proc/net/snmp`). Amended
    2026-12-03 (owner, M1 audit ruling on bench register row 20): a node whose counters cannot be read has null
    counters, and the inner bench prints the node, command, exit status and first error line on standard error.
  - Per queue, and for the router: the packet and byte counts for each fate.
  - Per queue: the p50 and p99 of the assigned delay and of the lateness.
- **Probe.** All probe commands read one monotonic clock (`CLOCK_MONOTONIC`, which `Stopwatch` uses on Linux), so
  one-way delay is measured directly. Each probe packet carries the sender's identity tag (its node name), a sequence
  number and the send time, taken just before the send call. Output files are tab-separated, one line per datagram.
  - `probe send --to <addr:port> [--to ...] [--bind <port>] [--count <n>] [--size <bytes>] [--interval-us <µs>]
    [--start-after-ms <ms>] [--listen-ms <ms>] --out <file>` sends `--count` packets (default 1000, 64 bytes, every 100
    µs), taking the destinations in turn, from one socket. That socket is unbound unless `--bind` gives its port.
    `--bind` and `--port` refuse a port inside the ephemeral range (exit 2). It then keeps its socket open for
    `--listen-ms` (default 0). It records
    every packet it sent, and every datagram it received with that datagram's source address and port and its
    payload's reported address, if any.
  - `probe recv --port <p> --out <file>` asks for a 4 MiB receive buffer and records every datagram with its source,
    sequence number, send time and receive time.
  - `probe echo --port <p>` answers each datagram with its payload unchanged.
  - `probe reflect --port <p> [--port <p2>]` binds each port and answers each datagram, from the port it arrived on,
    with the source address and port it saw.

## 8. Tests, gates and CI

`Doment.Bench.Tests` runs in gate 2 (`bash build/check.sh test`), on this host and in CI's `check` job. Its unit tests
cover Scenario, Packet, Fate, Queue and Nat against a virtual clock. Its end-to-end tests start `doment-bench run` as
a child process on generated scenarios, all in one test collection that runs one test at a time. `dotnet test
--solution` runs test modules in parallel, so that collection isolates the timing tests only within
`Doment.Bench.Tests`. The plan probes `--max-parallel-test-modules 1` for `build/check.sh`'s test step, and adopts it
if Microsoft Testing Platform's handshake survives the flag (`docs/dforge/research/2026-11-24-build-probes.md`, P6,
shows that flags can break it). Assertions on values the seed fixes (the assigned delays, the loss sets, NAT
behaviour) are exact. Assertions on measured time have bounds meant for a loaded shared host. The tighter idle-host
precision is a demonstration (A25).

When a prerequisite is missing, an end-to-end test fails with the bench's exit-4 message, except under
`DOMENT_BENCH_SKIP_UNAVAILABLE=1`, which only `build/ci.sh` sets: there, one probe run per test process decides, and
every test that starts the bench is skipped with the probe's exit-4 message, and the `check` job prints a
`::warning::` with the skipped count. On this host nothing sets the variable, so gate 2 and gate 5 cannot pass while
the bench is unexercised. Amended 2026-11-30 (owner, amendment A14 in
`docs/dforge/reviews/2026-11-27-network-test-bench.md`): both CI machines refuse unprivileged user namespaces
(`kernel.apparmor_restrict_unprivileged_userns` 1), and the owner keeps that setting.

`build/check.sh test` prints the test run's summary (total, failed, succeeded, skipped) as indented lines after
`check: test ok`, so a CI log shows whether the end-to-end tests ran.

The pinned values the epic changes, all build files, so gate 5 applies to the branch:

- `build/Doment.Platform.targets`: `Doment.Bench` and `Doment.Bench.Tests` in the `linux` name list.
- `tests/build/repository-build.acceptance.sh`:
  - two `A3_ROWS` rows (`Doment.Bench` with no reference, `Doment.Bench.Tests` referencing `Doment.Bench.csproj`);
  - the test-project exemption extended as section 3 says;
  - the linux-project assertion becoming `Doment.Agent Doment.Bench Doment.Bench.Tests`;
  - `A19_NAMES` gaining `Doment\.Bench\.Tests` and `doment-bench`;
  - its portable case gaining `hasnt '^check: portable Doment\.Bench'`.
- `tests/build/repository-build-nativeaot.acceptance.sh`:
  - the project count going from 10 to 12, with its "ten projects" descriptions;
  - the linux-project count going from 1 to 3, naming the three;
  - `proj_path` and `projects_all` learning the `tools/` path and the second `tests/` path;
  - its portable case gaining the same `hasnt` line;
  - t_A19's `/proc/$q/cmdline` read sending its own redirection error to `/dev/null`. A process that exits between
    `qa_procs` listing it and the read made bash print a `No such file or directory` line (decision 11).

  The portable count stays at nine.
- `docs/dforge/gates.md` (its prose and gate 5's `Why`) and `docs/architecture.md`'s Gates section: the recorded gate
  5 durations, measured again on this host once the bench tests are in (decision 10). The CI figure is updated from
  the epic branch's `acceptance` job.
- `build/ci.sh verify`: `ip` (`iproute2`), `unshare`, `nsenter` and `setpriv` (`util-linux`) join its tool list. It
  also fails with an annotation when `/dev/net/tun` cannot be opened read-write (`DOMENT_CI_TUN` overrides the path
  for stand-ins). `tests/build/ci-pushed-branches.acceptance.sh` gains a stand-in case for each, and `DOMENT_CI_TUN`
  on its `unset` line. `tests/build/ci-pushed-branches.qa.acceptance.sh` gains the four tool stubs and
  `DOMENT_CI_TUN` in its stand-in `PATH` setup.
- `build/check.sh`: the test summary lines above, and the module-parallelism flag if the probe keeps it.

`docs/architecture.md` changes in these places:

- A new "Network test bench" section covers the command, the scenario fields, the exit codes, the fate rules, the
  limits from section 1 and the prerequisites.
- The Module map row, the Solution paragraph, the Runners package list (`iproute2`) and the `verify` bullet change.
- The "Linux-bound code lives in ..." line, and the `DomentPlatform` row's list of linux projects, change.
- "Rules handed to later epics", under Windows build and CI, gains a line: the Windows side leaves the `linux`
  projects out of its build and test runs.

**Plan task 1** is the CI probe (decision 4). A throwaway branch carries one job on `[self-hosted, doment-linux]`.
The job prints:

- the kernel, distribution, `unshare`, `setpriv` and util-linux versions;
- `kernel.apparmor_restrict_unprivileged_userns`, `kernel.unprivileged_userns_clone` and `user.max_user_namespaces`;
- whether `ip` is present;
- what systemd shows of the runner unit's `RestrictNamespaces`, `PrivateDevices`, `PrivateUsers` and `ProtectProc`.

It then runs:

- section 5's prerequisite check, as a shell script;
- the TUN move into a child namespace (section 2);
- the two process probes of section 2: SIGTERM is ignored by the `unshare --fork` parent, and a SIGKILL of the
  `setpriv` parent takes the namespace with it;
- a signal-reset probe: a node started through the section 5 mechanism under a shell that ignores SIGINT and SIGQUIT
  shows `SigIgn` and `SigBlk` of 0;
- a held-descriptor probe: hold a descriptor on a child's `/proc/<pid>/ns/net`, move a TUN device in by that path,
  let the child exit, then read `ip -s link` and `/proc/net/snmp` through `nsenter --net=/proc/<holder>/fd/<n>`. The
  device must still be listed. This host passes it (2026-11-27, as `nobody`).

The branch is pushed only after the owner's OK in that session. The job is re-run until each of the two machines has
run it, telling them apart by the log header's `Machine name`. After five re-runs that have not reached the second
machine, the plan stops and asks the owner to route a job to it. Both results are recorded in
`docs/dforge/research/`. If any check fails on either machine, the plan stops for the owner's ruling before the rest is
built.

## Acceptance

A1. [test, high] A scenario with two nodes on one network and no impairment delivers all 10,000 probe packets from sender to receiver; the trace counts 10,000 `delivered` on each queue, and the report shows 0 TUN transmit drops and 0 `RcvbufErrors` for both nodes, the exited sender included.
A2. [test, high] With `lossPercent` 5 on the sender's `up` queue and seed 42, 20,000 probe packets lose between 4.5% and 5.5%; the trace's `loss` count equals the count of sequence numbers missing at the receiver, and the report's kernel drop counters are 0.
A3. [test, high] With `jitterMs` 10 on the sender's `up` queue and `lossPercent` 5 on the receiver's `down` queue, and a sender that does not bind its port, three runs with the same seed give the same set of lost probe sequence numbers and the same `delayUs` for each sequence number at each queue; a run with a different seed gives a different set.
A4. [test, high] With `delayMs` 40 and `jitterMs` 10, every assigned delay in the trace is between 30 ms and 50 ms; every measured one-way delay is at least 30 ms, and the measured mean is within 2 ms of the assigned mean.
A5. [test, confirmed] Over 2,000 delayed packets, the report's p99 lateness is at most 5 ms.
A6. [test, high] With `rateKbps` 10000, a sender offering 20 Mbit/s for 5 seconds is received at between 9.5 and 10.5 Mbit/s of IPv4 bytes, and the excess appears in the trace as `queue` drops.
A7. [test, high] For each of the nine mapping and filtering combinations, an RFC 5780-style check from an inside node against two reflectors, on two addresses with two ports each, observes the configured mapping (same or different outside port per destination) and filtering (which unsolicited senders get through).
A8. [test, high] Through a double NAT, and through a carrier-grade NAT (home NAT inside a `100.64.0.0/10` network inside a second NAT), a reflector sees the outermost NAT's outside address, and its replies reach the inside node.
A9. [test, high] A mapping idle for longer than `mappingTimeoutSeconds` (2 in the test) expires: the trace records the expiry, and an inbound packet to it is dropped as `filtered`.
A10. [test, neg, high] A node cannot reach another network's private address when no NAT path leads there, or any address on the host's own networks: each such packet is dropped as `no-route`, and a UDP listener the test opens on a host address receives nothing.
A11. [test, high] Each invalid input in a table (overlapping subnets on one chain, an address outside its subnet, a duplicate name, an unknown network, two NATs with one inside network, a NAT cycle, `jitterMs` above `delayMs`, an unknown property, an existing `--out` directory, a `probe` port inside the ephemeral range) makes `run` exit 2 with a message naming the JSON path or the argument.
A12. [test, high] With a prerequisite missing (`PATH` without `unshare`; `DOMENT_BENCH_TUN` naming a path that cannot be opened), `run` exits 4, names the missing item or carries the failing command and its error, and starts no node.
A13. [test, neg, high] After a normal run, a timed-out run, a run whose outer bench gets SIGTERM (exit 3, with `report.json` written), and a run whose outer bench is killed with SIGKILL, no process the run started is alive, and the host namespace shows no new network interface.
A14. [test, high] `run` exits 1 when a waited node exits non-zero, and also when a node without `wait` exits non-zero before the run ends; the report names each node and code, and its output is in `<dir>/nodes/<name>.log`.
A15. [test, neg, high] An IPv4 TCP packet, an ICMP echo, and an IPv4 fragment are not forwarded; each is a `router` line with fate `unsupported` in the trace and is counted in the report.
A16. [test, high] Gates 1 to 4 pass with `Doment.Bench` and `Doment.Bench.Tests` in `doment.slnx`, both `linux`; the portable step still builds nine projects, and `aot` publishes no bench.
A17. [demo, confirmed] `Doment.Bench.Tests` finishes in under 120 seconds on this host. Amended 2026-12-03 (owner, M1 audit ruling on bench register row 5): the budget covers the bench's own tests, every class but `NetworkTestBenchAcceptance` and `MeasurementHarnessAcceptance`, which joined the project after the budget was set; measured 2026-12-03 at 125 tests in 98 s (the whole project: 156 tests in 4 min 24 s).
A18. [demo, high] On the pushed epic branch, the CI `check` job ends `success` on each of the two machines, re-run until both have run it. On each, its log's test summary lines show the expected total and `skipped: 0`. The `acceptance` job ends `success`. Amended 2026-11-30 (owner, amendment A14): on a machine that refuses the bench's namespaces, the summary shows the bench-starting tests as skipped and the log holds the skip warning, in place of `skipped: 0`.
A19. [demo, high] `docs/architecture.md` holds every change section 8 lists: the "Network test bench" section; the `Doment.Bench` Module map row with Kind `Linux-bound`; the Solution paragraph naming both projects; `iproute2` in the Runners list; the `verify` bullet naming the new checks; the Linux-bound line and the `DomentPlatform` row naming the bench projects; and the Windows build and CI rule.
A20. [test, neg, high] A packet from an inside node to its own NAT's outside address is not delivered and is counted as `hairpin`.
A21. [test, high] When a node setup step fails (a stand-in `ip` first on `PATH` that fails on `addr add`), `run` exits 5; standard error and `report.json` name the node, the step, the command and its error output, and no process the run started is left alive.
A22. [test, high] Run through `bash build/check.sh test`: twenty nodes started at once each see their own address on their TUN device, with `lo` up, in the first command they run, and each node's `/proc/<pid>/status` shows `SigIgn` and `SigBlk` of 0.
A23. [test, high] `build/ci.sh verify` fails with an annotation naming the package when a stand-in tree lacks `ip`, `unshare`, `nsenter` or `setpriv`, and naming the device when `DOMENT_CI_TUN` cannot be opened read-write.
A24. [test, neg, high] With `lossPercent` 0 and no rate limit, no packet in any end-to-end test's trace has a fate other than `delivered`, `node-exited` or `run-ended`, or a fate the test provokes on purpose (`no-route`, `hairpin`, `unsupported`, `filtered`). Amended 2026-11-29 (owner, amendment A13 in `docs/dforge/reviews/2026-11-27-network-test-bench.md`): an `unsupported` line without ports (ICMP or a later fragment) is also allowed, since a receiver's kernel answers packets delivered after its socket closed and before the bench reaps it with ICMP port-unreachable.
A25. [demo, high] On this host, idle, a run of 2,000 packets with `delayMs` 20 reports a p99 lateness of at most 1 ms.
A26. [test, high] When the inner bench is killed by a signal, `run` exits 6 and prints that the inner bench ended by a signal; and with `timeoutSeconds` 3 and an inner bench that does not end (a test hook), the outer bench kills the launch by 13 seconds after it started, and `run` exits 6.
A27. [test, high] Two home networks, both `192.168.1.0/24`, behind two different NATs, each with a node at `192.168.1.2`: both nodes reach one reflector, which sees the two NATs' outside addresses.
A28. [test, high] Packets released at least 100 ms after their receiver's process exited are counted as `node-exited`, not `delivered`, and that receiver's kernel counters are still in the report.
A29. [test, high] A sender that does not bind its port sends to a `probe echo` node and listens; `jitterMs` 10 is on the echo node's `up` queue and `lossPercent` 5 on the sender's `down` queue, and the request direction has no impairment. Once with both nodes on one network, and once with the sender behind a `preserve` NAT, three runs with the same seed lose the same set of reply sequence numbers and give the same `delayUs` for each reply at each queue.
A30. [test, neg, high] t_A19's `/proc/$q/cmdline` read, given the PID of a process that has exited, prints nothing to standard error. A run of `tests/build/repository-build-nativeaot.acceptance.sh '^A19$'` passes and prints no line containing `/cmdline`.

## Riskiest assumption

That both CI machines let `ghrunner`, inside its ghr systemd service, create an unprivileged user namespace with
network, PID and mount namespaces and a fresh `/proc`, open `/dev/net/tun`, and run `ip`, `nsenter` and `setpriv`. A
systemd unit's `RestrictNamespaces=`, `PrivateDevices=`, `PrivateUsers=` or `ProtectProc=` would block part of it,
and so would `kernel.apparmor_restrict_unprivileged_userns` at 1 or `kernel.unprivileged_userns_clone` at 0. The two
machines have differed before (`file`, research note). This host passes all of it (section 2, 2026-11-27).
Unverified — the plan's first task verifies it on both machines.

## Review rulings

From `dforge:judge-fable`, round 1, 2026-11-27 (`.dforge/spec-review-2026-11-27-network-test-bench-design-1-report.md`),
all applied:

- Critic Blocker and the four critic Highs: answers judged adequate.
- Two CI machines: added a stop rule after five re-runs that miss the second machine (section 8).
- Timing: noted that test modules run in parallel; the plan probes `--max-parallel-test-modules 1` (section 8).
- Pinned values: added `A19_NAMES`, `proj_path` and `projects_all`, the portable `hasnt` lines, the qa suite's
  stubs and `DOMENT_CI_TUN`, and two more `docs/architecture.md` lines (section 8, A19).
- Decisions 1, 4, 5 and 6: implemented as answered.
- Decision 2: its four time-dependent exceptions are stated in Decisions and section 1.
- Packet identity: the source-port ordinal in order of first use replaces the raw port, and `probe` takes `--bind`
  (section 6, A3).
- Node namespace lifetime: the namespace descriptor is held until the report is written, and a new fate
  `node-exited` covers packets for exited nodes (section 5, A28).
- Signal dispositions: nodes start through `posix_spawn` with `SETSIGDEF` and an empty mask, and A22 runs under
  `build/check.sh`.
- Probe commands: defined with their options and outputs (section 7).
- A24: its exception list now names `node-exited` and `filtered`.
- Exit codes: the order is stated, a failing node without `wait` gives 1, and exit 6 and the outer kill are added
  (section 5, A14, A26).
- A18 evidence: `build/check.sh test` prints the test summary.
- A17: retagged `demo`, and its question names the gate 5 multiplier.
- Subnet overlap: allowed across chains (section 4, A11, A27).
- Trace: `router` lines, port-less flows, the `delayUs` definition, lateness at every queue release, and draining the
  queues at the end of a run (sections 5, 6, 7).
- Prerequisite check: it runs the whole launch line and reports the failing command, not a flag.
- Plan task 1: versions, the two sysctls, `ip`, the process probes and the signal-reset probe (section 8).
- Port assignment: "free" defined over every mapping of the NAT (section 4).
- Acceptance tags: kept as `test`, except A17.
- Riskiest assumption: kept, with the two sysctls added.
- Nits: `lo` up, the node's user, working directory and environment, how the bench is found, the extra UDP
  counters, the send-time rule, the default for `timeoutSeconds`, and `--out` outcomes, all applied.

From `dforge:judge-fable`, round 2, 2026-11-27 (`.dforge/spec-review-2026-11-27-network-test-bench-design-2-report.md`),
all applied:

- Node namespace lifetime: adequate. The `nsenter` path form is stated, task 1 gains the held-descriptor probe (which
  passed on this host), the `node-exited` boundary is defined, and the end-of-run drain is bounded by a mark and the
  fate `run-ended` (sections 5 and 8, A24, A28).
- Packet identity, source side: adequate. `--bind` is defined, and the default is an unbound socket (section 7).
- Packet identity, destination side (a new High): ports are named by number outside the ephemeral range and by
  per-node ordinal inside it, for both source and destination. Three limits are added (sections 1 and 6, A11, A29).
- NAT `ports: random` key: it is built from port names, at the precision of the most specific mapping on the
  chain (section 6).
- Trace: every line gains an `id` field (section 7).

## Critic findings

From `dforge:judge-opus`, 2026-11-27: 1 Blocker, 4 High, 6 Medium, 2 Nit; all fixed.

- [Blocker, fixed] Fates keyed on arrival order are not repeatable once jitter reorders or a full queue drops packets.
  The critic proposed hashing packet bytes. That fails for encrypted doment traffic, whose bytes change every run, so
  the fix instead tags each packet at the sender's TUN read with an identity fixed by what the node sent, and keys
  every draw on that (section 6). A3 now runs jitter upstream of loss and compares lost sequence numbers.
- [High, fixed] The TUN device could be moved before the node entered its namespace: section 5 step 1 waits on
  `/proc/<pid>/ns/net`, step 2 checks the move, and A22 starts twenty nodes at once.
- [High, fixed] The CI pool has two machines: section 1, plan task 1 and A18 cover both.
- [High, fixed] Timing assertions were too tight for shared CI. The end-to-end tests now run one at a time, the
  assertions on seeded values are exact, the measured bounds are looser (A4, A5, A6), and the idle-host precision is
  the demo A25. Task 1 does not measure timer precision, because A5 and A18 show it on both machines with the bench's
  own code.
- [High, fixed] The suites' pinned linux-project assertions, the Module map Kind and the "ten projects" wording:
  section 8 lists each.
- [Medium, fixed] No outcome for a setup failure: exit 5 and A21.
- [Medium, fixed] The prerequisite check used fewer flags than the run: it now runs the whole launch line.
- [Medium, fixed] `unshare --fork` does not forward SIGTERM: confirmed on util-linux 2.41 (section 2). The outer
  bench now stays the parent, forwards a stop through a pipe, and relies on `setpriv --pdeathsig KILL` for SIGKILL.
  A13 adds SIGTERM.
- [Medium, fixed] Kernel drops outside the router were invisible: the probe paces and asks for a large receive
  buffer, and the report carries the kernel counters (A1, A2).
- [Medium, fixed] Hairpin had no stated outcome: it is now fate `hairpin` (section 5, A20), and the limit names M3's
  need.
- [Medium, fixed] `build/ci.sh verify` did not check the new requirements: section 8 and A23.
- [Nit, fixed] The report did not say which nodes were running at a timeout: it now gives each node's state and
  times (section 7).
- [Nit, fixed] `Doment.Core` was referenced for one type: the bench references no project (section 3).
