# Walking skeleton — design

**Execution strategy:** sequential — inline execution
**Depth:** full — new-subsystem

## Decisions

1. **Flow.** Asked: fast mode, fast mode for the session, or the full dforge flow. Answer: **"Full dforge flow
   (Recommended)"**.
2. **Wire format durability.** Asked: a minimal format that M2 replaces, or the first slice of M2's transport. Answer:
   **"Minimal, M2 replaces it (Recommended)"**. The format is version 0 and marked unstable; M2's media transport and
   encrypted sessions (R16, R19-R23) are free to replace it.
3. **Exposure.** Asked: whether the unauthenticated network commands are reachable in simulation builds only, or in
   release builds too. Answer: **"Simulation builds only (Recommended)"**.
4. **Worker link scope.** Asked: the media channel only, or the whole worker-link contract in-process. Answer:
   **"Media channel only (Recommended)"**. Version exchange, link states, heartbeat, control acknowledgements and in-band
   discontinuities stay with M2's "Local worker link" epic (R176); stage timestamps stay with the Measurement harness
   (R12).
5. **Acceptance paths.** Asked: a clean and an impaired bench path, the clean path only, or loss recovery now. Answer:
   **"Clean path + impaired path (Recommended)"**.
6. **Approach.** Asked: (A) layered per the Module map, or (B) the do-less option, with the loop in the executables.
   Answer: **"A: Layered per module map (Recommended)"**.
7. **Bytes path.** Asked: with no encoder before the Measurement harness, whether the media worker reads the simulated
   surface's pixels onto the ring through the optional read-back capability, or this epic also declares
   `IVideoEncoder`. Answer: **"Read-back stand-in (Recommended)"**.

8. **A1's floor.** Asked at the spec review (Fable left it undecided): at least 270 of 300 frames sent, at least 285,
   or exactly 300 with a capture that never skips. Answer: **"At least 270 (Recommended)"**.
9. **A17.** Asked at the spec review whether zero steady-state allocation on the worker, sender and receive threads is
   required now. Answer: **"Right: require it now"**.
10. **A18's budget.** Asked at the spec review. Answer: **"Call 420 s, module 90 s (Recommended)"**.

Finish: merge

Worktree: in-place

Approaches weighed: B was the do-less option. It breaks two recorded rules ("Host code never calls a capture, encode,
input or pseudo-terminal seam directly"; "Executables are composition roots") and leaves M2 nothing to extend. A
third shape, teaching the bench's probe the skeleton protocol, fails R11, which names the agent and the client.

## 1. Goal and scope

R11: A Linux agent and the command-line client connect over UDP through the test bench, exchange control messages, and
carry a synthetic frame stream end to end.

"End to end" is read as: a simulated capture behind the `IFrameCapture` seam, the media worker, the in-process worker
link, the host's network endpoint, UDP through the bench, the client's reassembly, and a sink that checks every byte.
The Measurement harness (R12, R13) builds on this path: it adds stage timestamps, declares `IVideoEncoder`,
`IVideoDecoder` and `IFramePresenter`, and puts the encoder where this epic reads pixels back.

The epic also carries three rules `docs/architecture.md` hands it: it declares the capture seam's signature with a
simulated implementation and a contract suite; it uses the in-process worker link; and its synthetic stream runs only
in a simulation build of the agent.

In scope: the version 0 wire format and its parser; the host and client session logic; `IFrameCapture`, a monotonic
clock interface, the simulated capture and the synthetic pixel pattern; the in-process media ring and the media worker;
the `listen` and `connect` commands in simulation builds; `tools/simulation.sh`; unit tests, end-to-end bench tests and
a build acceptance suite.

Out of scope: encryption, pairing and authentication (M2, R14-R18); loss recovery, pacing, congestion control and the
reliable control channel (M2, R19-R23); realistic frame sizes and recorded sources (M2, R25); the cross-process worker
link and the rest of its contract (M2, R176); timestamps and latency reports (M1 Measurement harness); IPv6; more than
one client session at a time; any of this in a release binary.

## 2. Where it stands (checked 2026-11-27)

- `Doment.Agent` and `Doment.Cli` hold one line each: `StandardOptions.Run(...)`, which answers `--version` and
  `--help` and prints `usage: <name> [--version | --help]` with exit 2 for anything else
  (`src/Doment.Core/StandardOptions.cs`).
- `Doment.Protocol`, `Doment.Simulation`, `Doment.Worker`, `Doment.Host` and `Doment.Client` are empty projects with the
  Module map's references. Both executables reference `Doment.Simulation` and define `DOMENT_SIMULATION` only when
  `DomentSimulation=true` (`src/Doment.Agent/Doment.Agent.csproj`, `src/Doment.Cli/Doment.Cli.csproj`); a publish
  outside Debug with that property fails with DOMENT030 (`build/Doment.Simulation.targets`).
- The bench starts a node's `command` (a JSON array) through `sh -c 'read _; exec "$@"'`
  (`tools/Doment.Bench/Nodes.cs:207`), so a command found on the node's `PATH` runs; a node's environment is the
  bench's plus its `env`.
- Probes on this host, 2026-11-27: a `dotnet build src/Doment.Agent/Doment.Agent.csproj -c Debug
  -p:DomentSimulation=true -o <dir>` built with 0 warnings in 24 s, and that apphost, started by the bench as a node
  (`["doment-agent", "--version"]`, `PATH` pointing at `<dir>`), printed its version; the bench exited 0. A probe
  sending 4,200 datagrams of 1,200 bytes back to back (`--interval-us 0`) to a receiver on one clean network had all
  4,200 delivered, with `rcvbufErrors` and `tunTxDropped` 0 on both nodes.
- The build acceptance suites pin the project set (`tests/build/repository-build.acceptance.sh`: `A3_ROWS`, the
  Module map row check, the linux-project list, `A19_NAMES`; `tests/build/repository-build-nativeaot.acceptance.sh`:
  the project count 12, the portable count 9, the linux count 3, `proj_path` and `projects_all`).
- `build/ci.sh acceptance` runs four suites (`build/ci.sh:118-119`).

## 3. Shape

| Project | Gains |
|---|---|
| `Doment.Protocol` | `Skeleton` wire format version 0: message types, writers and the parser (section 4). Safe code only |
| `Doment.Core` | `IFrameCapture` and its value types; `IMonotonicClock` and `SystemClock`; `IDatagramSocket` and `UdpDatagramSocket`; `IFrameSink`; the fragmenter and the reassembler |
| `Doment.Simulation` | `SimulatedScreen` and `SimulatedCapture` (implements `IFrameCapture` and `IPixelReadback`); `ManualClock`; `SyntheticPattern` (fill and verify) and `VerifyingSink` (implements `IFrameSink`); `SimulatedDatagramNetwork` (an in-memory `IDatagramSocket` pair with a per-direction drop rule, for unit tests) |
| `Doment.Worker` | `IMediaLink` (the host's view of a media worker), `MediaRing` (the in-process media channel), `MediaWorker` (the worker-side runtime), `InProcessWorkerLink` (implements `IMediaLink`) |
| `Doment.Host` | `HostEndpoint`: the socket, the session state machine and the sender thread; it takes an `IMediaLink` factory and an `IMonotonicClock` |
| `Doment.Client` | `ClientSession`: the connect exchange, the receive thread, keepalives, reassembly and the summary; it takes an `IFrameSink` and an `IMonotonicClock` |
| `Doment.Agent` | Under `DOMENT_SIMULATION`: the `listen` command wiring `HostEndpoint`, `InProcessWorkerLink`, `MediaWorker` and a `SimulatedCapture` factory over one `SimulatedScreen` per session; SIGINT and SIGTERM handling |
| `Doment.Cli` | Under `DOMENT_SIMULATION`: the `connect` command passing a `VerifyingSink` to `ClientSession`; SIGINT handling |

No project gains a reference. `Doment.Host` reaches the media worker only through `IMediaLink`, never `IFrameCapture`
(A15), so M2's cross-process link is a second implementation of `IMediaLink`, and host tests use a fake one. Every
network socket is opened by `Doment.Host` or `Doment.Client` through `IDatagramSocket`. The parser reads fields with
`BinaryPrimitives` over spans and uses neither `Unsafe` nor `MemoryMarshal`. The fragmenter and reassembler are safe
code, and the reassembler takes only fragments `Doment.Protocol` has parsed and validated.

**Clocks.** `HostEndpoint` and `ClientSession` measure every interval (the Hello and End repeats, the keepalive, both
3-second limits, `--timeout`, the shutdown) on the `IMonotonicClock` they are given. The executables and every test of
host or client behaviour use `SystemClock`, so the windows the tests check are real seconds. `ManualClock` is safe with
one waiting thread only, and is used only where one thread waits on it (A12, A13 and the worker cases of A26).

Threads: the host has one dedicated receive thread and, per session, one dedicated sender thread; the media worker has
one dedicated capture thread; the client has one dedicated receive thread, and its main thread sends keepalives and
waits for the session to end. Nothing on the frame path uses `async` or the thread pool.

`UdpDatagramSocket` treats a `ConnectionReset` on receive as no datagram and keeps receiving: on Windows an ICMP
port-unreachable makes an unconnected UDP socket's next receive fail that way. Linux does not report it on an
unconnected socket, so no Linux test can provoke it; the M7 Windows build's tests cover it.

`SimulatedDatagramNetwork` drops a datagram when a test-supplied rule (a predicate over the datagram and its ordinal in
that direction) says so, and delivers every other one at once and in order.

Test projects, each beside the project it tests: `tests/Doment.Protocol.Tests`, `tests/Doment.Simulation.Tests`
(the simulated capture's contract run and the pattern), `tests/Doment.Worker.Tests`, `tests/Doment.Host.Tests` and
`tests/Doment.Client.Tests` (portable, over `SimulatedDatagramNetwork`), the existing `tests/Doment.Core.Tests`
(the abstract `IFrameCapture` contract class, the fragmenter, the reassembler, the clock), and
`tests/Doment.EndToEnd.Tests` (linux: process tests and bench runs, section 8).

## 4. Wire format, version 0

Unstable: M2 replaces it (decision 2). Every field is big-endian. Every datagram starts with an 8-byte header:

| Bytes | Field |
|---|---|
| 0-1 | magic `0x44 0x4D` ("DM") |
| 2 | version, 0 |
| 3 | type |
| 4-7 | session id, chosen by the client, never 0 |

| Type | Name | Direction | Body after the header | Total |
|---|---|---|---|---|
| 1 | Hello | client to host | frames (u32), frames per second (u16), width (u16), height (u16) | 18 |
| 2 | Accept | host to client | the same four fields, equal to the Hello's (no negotiation in version 0) | 18 |
| 3 | Busy | host to client | reason (u8): 1 busy, 2 out of range or unsupported, 3 capture unavailable | 9 |
| 4 | Fragment | host to client | frame number (u32), frame length (u32), fragment index (u16), fragment count (u16), payload | 20 + payload |
| 5 | End | host to client | frames sent (u32), ring drops (u32), worker end reason (u8, section 7) | 17 |
| 6 | Bye | client to host | - | 8 |
| 7 | Keepalive | client to host | - | 8 |

Bounds: frames 1 to 100,000; frames per second 10 to 120; width and height 1 to 256. A frame is `width * height * 4`
bytes (at most 262,144). A fragment's payload is at most 1,180 bytes, so no datagram exceeds 1,200 bytes. Fragment
`i` of a frame of length `L` carries bytes `[i * 1180, min(L, (i + 1) * 1180))`, and the count is `ceil(L / 1180)`.
Version 0 sends a frame's fragments back to back with no pacing; only the clean scenario's rate (section 2's probe) is
measured, and larger sizes and rates within the bounds may lose fragments locally, which the client counts as
incomplete frames.

The parser takes a span and returns a parsed message or a rejection; it never throws on input. A well-formed Hello is
accepted whatever its field values (the host answers Busy 2 when one is out of bounds). Rejections, each with a fixed
identifier:

| Identifier | Case |
|---|---|
| `short` | fewer than 8 bytes |
| `magic` | a wrong magic |
| `version` | a version other than 0 |
| `type` | an unknown type |
| `length` | a control message whose length is not its total above, a Fragment shorter than 20 bytes, or any datagram above 1,200 bytes |
| `accept-bounds` | an Accept field out of bounds |
| `busy-reason` | a Busy reason outside 1 to 3 |
| `end-reason` | an End reason outside 1 to 4 |
| `fragment-length` | a frame length of 0 or above the maximum |
| `fragment-count` | a fragment count other than `ceil(L / 1180)` |
| `fragment-index` | a fragment index not below the count |
| `fragment-payload` | a payload length other than the one the index implies |
| `frame-size` | (client) a frame length other than the accepted frame size |
| `frame-number` | (client) a frame number not below the accepted frame count |
| `accept-mismatch` | (client) an Accept whose fields differ from the Hello's |

Each side counts rejected datagrams by identifier and drops them; a session goes on.

## 5. Sessions

**Host** (`doment-agent listen --port <n> [--bind <ipv4>]`; `--port` 0 to 65535, 0 asking the kernel for a port;
default bind `0.0.0.0`). It prints `listening <addr>:<port>` on standard error once its socket is bound, with the port
actually bound, and serves one session at a time until SIGINT or SIGTERM. On the signal it sends the active session one
End with reason `stopped`, without waiting for a Bye, closes the socket and exits 0 within 1 second. A missing
`--port` or a malformed `--bind` exits 2; a bind failure exits 1 naming the socket error.

- A Hello while idle opens a session with its id and source address, unless a field is out of bounds (Busy 2): the
  host starts a media worker through its `IMediaLink` factory for that many frames at that size and rate, sends
  Accept, starts the sender thread, and prints `session <id hex> open peer <addr:port> <w>x<h> fps <n> frames <n>`.
  When the link's start returns `Unavailable` the host answers Busy 3, and `Unsupported` Busy 2.
- A Hello whose id and address are those of the last closed session is ignored; this rule comes first. A repeated
  Hello with the active session's id from its address gets the Accept again. Any other Hello while a session is active
  gets Busy 1. Each Busy prints `busy <reason> peer <addr:port>`.
- The sender thread takes each frame from the ring, sends its fragments back to back to the session's address, and
  releases the slot. When the worker ends the stream, it sends End every 200 ms, up to 10 times, until a Bye arrives;
  with no Bye 200 ms after the tenth, it closes the session as `no-bye`.
- A Keepalive or a Bye counts only with the active session's id from its address. A Bye closes the session as `bye`.
  Until the worker ends, nothing from the client for 3 seconds makes the host stop the worker and close the session as
  `client-lost`; after the worker ends, only the End rule closes it. Any other datagram is ignored.
- A worker that ends for any reason other than `done` prints `worker <reason>`.
- Each closed session prints one line on standard error: `session <id hex> close peer <addr:port> frames <sent>
  ringDrops <n> recreated <n> rejected <n> end <bye|no-bye|client-lost|stopped> worker <reason>`, followed by one
  `rejected <identifier> <n>` line per identifier. Rejections are counted since the previous close line, or since
  start, so one that arrives while idle is reported with the next session.

**Client** (`doment connect <ipv4>:<port> --frames <n> [--fps <n>] [--size <w>x<h>] [--timeout <s>]`; defaults 60
frames per second, `64x64`, and a timeout of the stream's length plus 10 seconds). Values out of bounds are a usage
error (exit 2) before any datagram is sent.

- It draws a random non-zero session id, sends Hello from an unbound socket every 200 ms, up to 25 times, until an
  Accept or a Fragment of its session arrives, and gives up 200 ms after the 25th. A Busy ends the session with exit 5.
- From the Accept or the first Fragment, whichever comes first, until it ends, it sends a Keepalive every 500 ms.
- It ignores, without counting, a well-formed datagram of another session, from an address other than the host's, or
  of a client-to-host type.
- Its receive thread reassembles frames with an in-flight window of 64 frames. A frame whose fragments have all
  arrived (duplicates ignored) goes to the sink once. A frame still incomplete when a fragment of a frame 64 or more
  numbers newer arrives, or when End arrives, counts as incomplete and is closed. Late fragments are ignored and
  counted as `late`: those of a closed frame, those of a frame already delivered, and any fragment of a frame 64 or
  more numbers behind the newest frame seen, whether or not that frame was seen. A frame completed after a
  higher-numbered one counts as out of order and still goes to the sink.
- `VerifyingSink` compares every byte against `SyntheticPattern` for that frame number and size; any difference counts
  the frame as corrupt.
- On the first End it sends Bye, then answers each further End with Bye for 500 ms, and ends. On any other end after
  the Accept (the stall rule below, `--timeout`, SIGINT) it sends one Bye before it exits. SIGINT or `--timeout` before
  the Accept sends no Bye.
- Every exit except 2 prints one JSON line on standard output, with these fields: `session` (8 hex digits), `peer`
  (`"<addr>:<port>"`), `requested`, `accepted` (boolean), `complete`, `incomplete`, `late`, `missing` (requested minus
  complete minus incomplete), `corrupt`, `outOfOrder`, `ringDrops` (from End, 0 without one), `rejected` (an object from
  identifier to count, empty when none), `ended` (boolean); the unnamed types are numbers.

Client exit codes, in this order: 2 usage; 4 no answer to any of the 25 Hellos; 5 Busy (the reason on standard error);
3 no End arrived (at some point after the Accept, no datagram of its session for 3 seconds; `--timeout` passed; or
SIGINT, before or after the Accept); 1 any corrupt frame; 0 otherwise.

## 6. The capture seam and the synthetic source

Declared in `Doment.Core` under the seam rules of `docs/architecture.md`:

```csharp
public interface IFrameCapture : IDisposable
{
    CaptureCapabilities Capabilities { get; }
    CaptureStatus Start(CaptureFormat format);
    CaptureStatus WaitFrame(TimeSpan timeout, CancellationToken stop, out CapturedFrame frame);
    void Release(in CapturedFrame frame);
    void Stop();
}

public interface IPixelReadback
{
    int ReadPixels(in CapturedFrame frame, Span<byte> destination);
}

public enum CaptureStatus { Ok, Timeout, Stopped, DeviceLost, Unavailable, Unsupported }
public readonly record struct CaptureFormat(int Width, int Height, int FramesPerSecond);
public readonly record struct CaptureCapabilities(int MaxWidth, int MaxHeight, int MaxFramesPerSecond);
public readonly record struct CapturedFrame(long Sequence, int Width, int Height, IFrameSurface Surface);
public interface IFrameSurface { }

public interface IMonotonicClock
{
    long Frequency { get; }
    long Now { get; }
    bool WaitUntil(long ticks, CancellationToken stop);
}
```

- **Opaque frames:** `IFrameSurface` is owned by the capture that made it. Reading pixels is the optional
  `IPixelReadback` capability: a capture has it when it implements the interface, and callers test for it that way;
  only the skeleton's media worker and tests use it (decision 7).
- **Status, not exceptions:** `Start` returns `Unavailable` when the component is absent and `Unsupported` for a format
  beyond its capabilities. After `DeviceLost`, the caller disposes the instance, creates a new one from the same factory
  (`Func<IFrameCapture>`, chosen in the composition root) and starts it again.
- **Injected clock:** a capture paces itself through the `IMonotonicClock` it is given. `WaitFrame` returns the
  highest-numbered frame due by now that it has not returned; skipped frames are never returned; `Timeout` when none is
  due within the timeout; `Stopped` after `Stop` or when `stop` is cancelled. `SystemClock` uses `Stopwatch`;
  `ManualClock` advances to the requested tick at once, so single-threaded tests run without real waits; it is not
  safe with more than one waiting thread.
- **Hot path:** `WaitFrame`, `ReadPixels` and `Release` allocate nothing at steady state (A12).
- **One sequence for the whole stream.** `SimulatedScreen` stands for the screen being captured: it holds the clock,
  the format, the fault options and the time of the first `Start` of any capture over it, and frame `k` is due
  `k / fps` seconds after that time. Every `SimulatedCapture` created over one screen numbers frames on that timeline,
  so a capture recreated after `DeviceLost` continues the sequence. Its pixels are `SyntheticPattern.Fill(sequence,
  width, height, span)`: each byte a fixed function of the sequence and the byte's index, defined once and shared with
  `VerifyingSink`. The agent creates one screen per session.
- **Fault options** belong to `SimulatedScreen`, so they outlive a capture: lose the device once when frame `n` is next;
  lose the device on every `WaitFrame`; fail `Start` with `Unavailable`; return `Timeout` only.
- **The contract suite** is split. An abstract class in `tests/Doment.Core.Tests` takes a capture factory and holds the
  cases any capture must pass: `Start` beyond `Capabilities` returns `Unsupported`; sequences strictly increase;
  `Timeout` when no frame arrives within the timeout; `Stopped` after `Stop` or a cancelled token; no exception for any
  of these; `Release` and `Dispose` work after each status; `WaitFrame`, `ReadPixels` (when implemented) and `Release`
  allocate nothing after warm-up, read on the calling test thread. A derived class in `tests/Doment.Simulation.Tests`
  supplies `SimulatedCapture` and adds the simulation-only cases. M7's real captures derive from the same class.

## 7. The in-process media channel

From the worker-link contract in `docs/architecture.md`, this epic builds the media channel only (decision 4):

- `MediaRing` has a fixed number of slots (8) of a fixed size (the session's frame size). The producer acquires a free
  slot, writes a frame or a part of one with its frame number, length and first and last flags, and publishes it; when
  no slot is free, the frame is dropped and counted, and the producer never blocks. The consumer waits on an event from
  its dedicated thread, takes slots in publish order as leases, and releases each one; a slot is reused only after its
  release. The producer completes the stream with an end reason, and the consumer sees the end, with its reason, after
  the last published slot.
- `MediaWorker` runs on its own thread: start the capture, then for each frame `WaitFrame`, acquire a slot,
  `ReadPixels` into it, publish (first and last both set), `Release`. **The frame number is the capture's
  `Sequence`**, the number the pattern is keyed by: skipped and ring-dropped frames are gaps the client counts as
  missing. A frame whose sequence is the requested count or above is not published, and the stream ends with `done`
  once the frame numbered one below the requested count has been taken, or when a later one is due. End's `frames
  sent` is the number published.
- End reasons, as numbered in End: 1 `done`; 2 `stopped` (the host stopped it); 3 `device-lost` (three `DeviceLost` in
  a row with no frame between, or a recreated capture whose `Start` does not return `Ok`); 4 `capture-stalled` (no
  frame for 1 second).
- `IMediaLink` is what `Doment.Host` holds: start a worker for a format and a frame count, returning `Ok`,
  `Unavailable` or `Unsupported` (the capture's first `Start` status, or `Unsupported` for a capture that does not
  implement `IPixelReadback`); take and release ring leases; see the end and its reason; stop the worker; read its
  ring-drop count and its recreation count. `InProcessWorkerLink` implements it over `MediaRing` and `MediaWorker`.

## 8. Commands, the simulation build, tests and gates

**Simulation only (decision 3).** `listen` and `connect` exist only under `DOMENT_SIMULATION`; in a release build both
executables keep today's usage line and exit 2 (A16). In a simulation build the usage line also lists the command.

**`tools/simulation.sh build`** works from any directory: it builds `src/Doment.Agent` and `src/Doment.Cli` with
`dotnet build -c Debug -p:DomentSimulation=true -o artifacts/simulation/bin`, sends the build output to standard error,
and prints the absolute path of `artifacts/simulation/bin` as its only standard output line. It exits 0 on success, 1
on a failed build and 2 on bad usage. Like `tools/bench.sh`, it is what tests and people run; nothing ships it.

**`tests/Doment.EndToEnd.Tests`** (linux) runs `tools/simulation.sh build` once per test run and puts that directory
first on `PATH`. Every test in it is in one xUnit collection, so none runs beside another. It holds two kinds of test:

- **Process tests** start `doment-agent` and `doment` directly on loopback, with `listen --port 0` and the port the
  `listening` line names; they send signals and read exit codes and output. A5, A6, A7, A11's SIGINT case, A20 and
  A25's loopback case are process tests. A6 and A7 point the client at a UDP socket the test binds and never answers,
  and count the datagrams it receives.
- **Bench tests** reference `tools/Doment.Bench` as `Doment.Bench.Tests` does and compile its `BenchRun.cs` and
  `BenchProcess.cs`, and the files those need, as linked files, so they get the same run and teardown checks (no
  process left alive, no new interface on the host, no fate outside `delivered`, `node-exited`, `run-ended` and the
  provoked ones). A1 provokes no fate; A3 provokes `loss`. The agent binds port 9300, outside the kernel's ephemeral
  range, and is not waited; the client is waited. Because the bench starts every node at once, the client's command is
  `sh -c` that waits until `../agent.log` (the agent's log, relative to the client's working directory
  `<out>/nodes/client/`) holds a `listening` line, polling every 50 ms and giving up with exit 9 after 10 seconds,
  then `exec`s `doment connect`, so no Hello reaches an unbound port. Each scenario has seed 1.
  - Clean scenario: one network `10.0.0.0/24`, the agent at `10.0.0.1`, the client at `10.0.0.2`, 300 frames at 60
    per second, `64x64` (14 fragments a frame).
  - Impaired scenario: the client at `192.168.1.2` on a home network behind a `port-restricted-cone` NAT with outside
    address `203.0.113.1` and `preserve` ports; the agent at `203.0.113.10`. Both nodes' `up` queues have `delayMs`
    20, `jitterMs` 10 and `lossPercent` 5. Loss on the client's own datagrams is covered by scripted drops in the unit
    tests (A4), since the client sends too few for a bench assertion.

No bench or process test requires every requested frame to arrive: `WaitFrame` skips a frame the worker collects late
by design, and a Debug build on a loaded CI machine can miss a 16.7 ms deadline. They require instead that every frame
the agent sent arrives complete and intact, and that at least the floor of A1 was sent.

**Gates.** Gates 1 to 4 run as declared. The epic changes build files (`tools/simulation.sh`, `build/ci.sh`,
`build/Doment.Platform.targets`, the build acceptance suites), so gate 5 applies. A new suite,
`tests/build/walking-skeleton.acceptance.sh`, joins `build/ci.sh acceptance` and holds A16 and A19; every suite that
pins that list or the project set is updated: the new projects in `A3_ROWS`, `A19_NAMES` and the project and portable
counts; `Doment.EndToEnd.Tests` in the `linux` list of `build/Doment.Platform.targets` and the linux-project
assertions.

**`docs/architecture.md`** changes in the same change:

- A new "Walking skeleton" section: wire format version 0 (marked unstable), the session rules, the two commands and
  their exit codes, `tools/simulation.sh`, and the end-to-end tests.
- The seam table's Capture row points at the declared signature; seam rule 2 names `IMonotonicClock`; seam rule 1 says
  the walking skeleton's media worker reads pixels back until the Measurement harness puts `IVideoEncoder` there.
- The Worker link section says `IMediaLink` and the in-process media channel exist, and what M2's "Local worker link"
  epic still owes.
- The Module map's `Doment.Core` row names `IDatagramSocket` and `IFrameSink`, and the Process model's "One network
  endpoint per host" rule says that host and client open sockets only through `IDatagramSocket`, and that
  `UdpDatagramSocket` ignores `ConnectionReset` on receive.
- The Solution paragraph lists the new test projects; the `DomentPlatform` row and the "Linux-bound code lives in"
  line name `Doment.EndToEnd.Tests`; the CI section's `acceptance` bullet names
  `tests/build/walking-skeleton.acceptance.sh`.
- "Rules handed to later epics" gains: Media transport (M2) replaces wire format version 0 and removes the
  simulation-only restriction once sessions are authenticated, and packet marking (R24) builds on `IDatagramSocket`;
  Local worker link (M2) builds the rest of the contract behind `IMediaLink`; the Measurement harness puts
  `IVideoEncoder` where the media worker reads pixels back and stamps the stages through `IMonotonicClock`; Windows
  build and CI (M7) tests `UdpDatagramSocket`'s `ConnectionReset` rule.

## Acceptance

A1. [test, confirmed] Through the bench's clean scenario, `doment connect 10.0.0.1:9300 --frames 300` against `doment-agent listen --port 9300` exits 0, and its summary shows `accepted` true, `ended` true, `complete` equal to the `frames <n>` of the agent's close line and at least 270, and `incomplete`, `late`, `corrupt` and `outOfOrder` 0; the bench exits 0, every trace fate is `delivered`, `node-exited` or `run-ended`, and both nodes report `rcvbufErrors` and `tunTxDropped` 0.
A2. [test, high] In the clean scenario the agent's log holds `listening 0.0.0.0:9300`, one `session <id> open` line naming `10.0.0.2`, `64x64`, `fps 60` and `frames 300`, and one close line whose `frames <n>` equals the client's `complete`, with `end bye` and `worker done`.
A3. [test, high] Through the impaired scenario the client exits 0 with `ended` true and `corrupt` 0; `complete` plus `incomplete` is at most the `frames <n>` of the agent's close line, and `complete` is between 90 and 210; the trace counts at least one `loss` on the agent's `up` queue; and the agent's session lines name `203.0.113.1` as the peer address.
A4. [test, high] Over `SimulatedDatagramNetwork` with scripted drops: a client whose first two Hellos are dropped still gets an Accept and completes; a host whose first five Ends are dropped still receives a Bye and closes `end bye`; a client whose first Bye is dropped answers the next End and the host closes `end bye`; a session in which every second Keepalive is dropped runs to `ended` true and never closes `client-lost`; and a host that receives no Bye closes `end no-bye` between 2 and 3 seconds after the worker ended.
A5. [test, neg, high] While a session streams on loopback, a second `doment connect` (another session id) gets Busy 1 and exits 5 naming the reason, the agent prints a `busy 1` line, and the first session still ends with `ended` true, `incomplete` 0 and `corrupt` 0.
A6. [test, high] `doment connect` to a loopback UDP socket the test bound and never answers sends exactly 25 Hellos to it, then exits 4 with `accepted` false, between 4.5 and 7 seconds after it started.
A7. [test, neg, high] `--frames 0`, `--fps 9`, `--fps 121` and `--size 257x1` each make `doment connect` exit 2 with a usage message, and the test's socket receives no datagram; a malformed address also exits 2; a host given a Hello out of bounds answers Busy 2 and opens no session.
A8. [test, neg, high] For each rejection identifier of section 4, a datagram of that case returns a rejection with that identifier and does not throw; a host and a client fed one such datagram mid-session (for the host, a case other than a Hello) count it under its identifier (the host's `rejected <identifier> <n>` line, the client's `rejected` object) and their session ends normally; and 100,000 datagrams of seeded random bytes, with lengths from 0 to 1,300, each return a message or a rejection.
A9. [test, high] For every frame length from 1 to the maximum, in steps that include each multiple of 1,180 and its neighbours, the fragmenter emits `ceil(L / 1180)` datagrams of at most 1,200 bytes, which the parser accepts and the reassembler joins back into the original bytes.
A10. [test, high] The reassembler completes a frame exactly once whatever the order and duplication of its fragments; a frame missing a fragment counts as incomplete when a fragment of a frame 64 numbers newer arrives or when End arrives; a fragment of a frame already counted incomplete, already delivered, or 64 or more numbers behind the newest frame seen (seen before or not) counts as late and changes no other count; a fragment with a frame number at or above the accepted count is rejected as `frame-number`; a frame completed after a newer one counts in `outOfOrder`.
A11. [test, high] When the host stops sending mid-stream (over `SimulatedDatagramNetwork`), the client sends a Bye and exits 3 with `ended` false between 3 and 4 seconds after the last datagram it received; `--timeout 1` on a longer stream, and SIGINT mid-stream on loopback, each send one Bye and exit 3 with `ended` false.
A12. [test, high] The `IFrameCapture` contract class passes against `SimulatedCapture`, with its allocation case (0 bytes from `WaitFrame`, `ReadPixels` and `Release` over 1,000 frames after 100 warm-up frames, read on the test thread); and the simulation-only cases pass on a `ManualClock`: frames are due at the requested rate; `WaitFrame` skips frames not collected in time; `Start` returns `Unavailable` when the screen is so configured; `DeviceLost` arrives when the screen's frame `n` is next; `ReadPixels` writes `width * height * 4` bytes equal to `SyntheticPattern` for the returned sequence, after a skip as well.
A13. [test, high] A 30-frame `MediaWorker` stream over a `SimulatedScreen` that loses the device once at frame 10 recreates the capture and goes on: the published frame numbers increase across the recreation, every published frame's pixels match `SyntheticPattern` for its number, the stream ends `done`, the worker reports one recreation, and over `InProcessWorkerLink` the host's close line shows `recreated 1`.
A14. [test, neg, high] With all 8 ring slots unreleased, the producer's next frame is dropped and counted without blocking; the consumer receives slots in publish order, a slot is not reused before its release, and the end of the stream, with its reason, is seen after the last slot; a drop count reaches the client as `ringDrops` through End.
A15. [test, neg, high] `Doment.Host`'s compiled assembly references neither `IFrameCapture`, `InProcessWorkerLink` nor any `Doment.Simulation` type, checked from its metadata.
A16. [test, neg, high] A Release build of `doment-agent` and `doment` (no `DomentSimulation`) answers `listen --port 9300` and `connect 127.0.0.1:9300 --frames 1` with `usage: <name> [--version | --help]` on standard error and exit 2, within 1 second; run by `tests/build/walking-skeleton.acceptance.sh`.
A17. [test, confirmed] After 100 warm-up frames, the media worker's thread, the host's sender thread and the client's receive thread each allocate 0 bytes over the next 1,000 frames, with `UdpDatagramSocket` on loopback: each thread reads its own `GC.GetAllocatedBytesForCurrentThread` at frame 100 and at frame 1,100 and exposes the difference to the test.
A18. [demo, confirmed] On this host, `bash build/check.sh test` finishes in under 420 seconds and `Doment.EndToEnd.Tests`' share of it in under 90 seconds, both measured and recorded. Superseded 2026-11-29 by measurement-harness A20 (amendment A12 in `docs/dforge/reviews/2026-11-28-measurement-harness.md`): the module now also holds the harness tests, and its share is bounded at 240 seconds (noted 2026-12-03, M1 audit).
A19. [test, high] Run by `tests/build/walking-skeleton.acceptance.sh`: `bash tools/simulation.sh build`, from outside the checkout, exits 0 and prints exactly one standard output line, the absolute path of `artifacts/simulation/bin`, which holds `doment-agent` and `doment`; both list their command in `--help`.
A20. [test, high] On loopback, when `doment-agent listen` receives SIGTERM or SIGINT mid-session it exits 0 within 1 second, its close line has `end stopped`, and the client receives End with reason `stopped`; after one session ends with a Bye, a second client exits 0 with `ended` true against the same agent; `listen` with no `--port` or a malformed `--bind` exits 2; and `listen` on a port already bound exits 1 naming the socket error.
A21. [test, high] Gates 1 to 4 pass with the new projects in `doment.slnx`; `aot` publishes the same three executables with no warning, and `Doment.EndToEnd.Tests` is the only new `linux` project.
A22. [demo, high] On the pushed epic branch, the CI `check` job ends `success` on each of the two `doment-linux` machines, re-run until both have run it, each with `skipped: 0` in its test summary; the `acceptance` job ends `success`.
A23. [demo, high] `docs/architecture.md` holds every change section 8 lists.
A24. [test, high] The client's standard output is one JSON line with exactly the thirteen fields of section 5, of the types it gives, on every exit but 2; and its exit code follows section 5's order: a session with one corrupt frame (a `VerifyingSink` fed a changed byte over `SimulatedDatagramNetwork`) exits 1 even though End arrived.
A25. [test, neg, high] When a client stops sending mid-stream over `SimulatedDatagramNetwork`, the host stops the worker and closes the session as `client-lost` between 3 and 4 seconds after the client's last datagram; when `doment` is killed with SIGKILL on loopback, the close line appears between 2 and 4 seconds after the kill; in both, the host then serves a new client; and a Hello replaying the closed session's id from its address opens nothing, even while another session is active.
A26. [test, high] Over a fake `IMediaLink` and over `InProcessWorkerLink` with `SimulatedScreen` fault options: a capture `Unsupported` at start, or one without `IPixelReadback`, gives Busy 2; a capture `Unavailable` at start gives Busy 3 and the client exits 5; a screen that loses the device on every `WaitFrame` ends the stream `device-lost`; a screen returning only `Timeout` ends it `capture-stalled` after 1 second; in each mid-stream case the host sends End with that reason, prints `worker <reason>`, and the client ends with `ended` true.

## Riskiest assumption

That a simulation build of the agent and the client, run by the bench as ordinary nodes, carries a frame stream
through the bench's router without losses of its own. Evidence, both on this host on 2026-11-27: a Debug
`DomentSimulation=true` build of `doment-agent`, started by the bench as a node from `PATH`, printed its version and
the bench exited 0; and 4,200 back-to-back 1,200-byte datagrams through a clean bench network all arrived with zero
kernel receive-buffer and TUN drops, against about 840 a second in bursts of 14 for the clean scenario. Not yet shown:
the two CI machines under this load, which A22 covers.

## Review rulings

From `.dforge/spec-review-2026-11-27-walking-skeleton-design-1-report.md` (Fable, round 1), each applied:

- [High] A1, A2, A5, A20 asserted exact frame counts though `WaitFrame` skips late frames: they assert what was sent
  arrives, with A1's floor of 270 (the floor is asked at the spec review); section 8 says why.
- Section 4 against section 5: a well-formed Hello parses whatever its values and the host answers Busy 2; host
  rejections are counted since the previous close line.
- Keepalive every 500 ms instead of every second, against the 3-second `client-lost` limit.
- `SimulatedDatagramNetwork` has a scripted drop rule only; A4's statistical clause became scripted cases.
- Host and client measure every interval on an injected `IMonotonicClock`, `SystemClock` in their tests; `ManualClock`
  only with one waiting thread.
- A25's loopback window is 2 to 4 seconds after the SIGKILL.
- The live `capture recreated` line is gone (decision 4); `IMediaLink` reads a recreation count, and the close line
  shows `recreated <n>`.
- Frames per second are bounded 10 to 120, so `capture-stalled` after 1 second cannot fire on a healthy stream.
- Rejection identifiers, End reason numbers and the summary's JSON types are defined.
- The bench tests reuse `BenchRun` and `BenchProcess` as linked files; `listen --port 0`; one xUnit collection.
- The capture contract suite is split into an abstract class for any capture and simulation-only cases.
- `docs/architecture.md`'s list gains the CI suite bullet and seam rule 1's read-back exception.
- A17 restated for three threads, each reading its own counter, over `UdpDatagramSocket`; the seam calls' allocation
  moved into A12.
- A18 restated as two measured figures with the owner's bounds.
- A3's tautology replaced with cross-process checks and a range for `complete`.
- Fragments at or above the frame count are rejected; fragments 64 or more behind the newest are late.
- `client-lost` applies only until the worker ends; Busy 3, `no-bye`, `--timeout`, SIGINT and `listen` errors gained
  acceptance cases (A4, A11, A20, A26).
- `IFrameSink` lives in `Doment.Core` and `VerifyingSink` in `Doment.Simulation`.
- A6 and A7 count datagrams on a socket the test binds; A19 runs in the new build suite; section 8 lists the process
  tests.
- Small client cases defined: foreign datagrams ignored, `accept-mismatch`, keepalive start, `ringDrops` without End,
  JSON on every exit but 2, no Bye before the Accept, the last-closed-session rule first.
- Fault options moved to `SimulatedScreen`.
- A capture without `IPixelReadback` makes the link's start return `Unsupported`, so Busy 2.
- On SIGINT or SIGTERM the host sends one End with reason `stopped`.
- A8 gains a seeded random-bytes case; the parser uses `BinaryPrimitives`, no `Unsafe` or `MemoryMarshal`.

Undecided, asked at the spec review: A1's floor (decision 8).

## Critic findings

From `.dforge/critic-2026-11-27-walking-skeleton-design-report.md`: 0 Blocker, 3 High (3 fixed), 7 Medium, 5 Nit.

- [High, fixed] The pattern was keyed by the capture's sequence but verified by the worker's count. The frame number is
  now the capture's `Sequence`, and `SimulatedScreen` keeps one timeline across recreations (sections 6, 7; A12, A13).
- [High, fixed] The client's first Hello could reach an unbound port and the ICMP reply would break A1's fate check.
  Bench clients now wait for the agent's `listening` line (section 8).
- [High, fixed] A3 asserted loss on the client's `up` queue, which carries too few packets. A3 asserts loss on the
  agent's `up` queue only; client-side loss is in A4's scripted cases; scenarios have seed 1 (section 8).
- [Medium, fixed] The host could not tell that a client had gone: Keepalive every 500 ms, `client-lost` after 3
  seconds, a Bye on every client exit after the Accept (sections 4, 5; A25).
- [Medium, fixed] Worker failure paths had no outcome: numbered end reasons on the ring and in End, `Unsupported` as
  Busy 2, `worker <reason>` lines (sections 4, 5, 7; A26).
- [Medium, fixed] Late fragments and a fragment's frame length were undefined: closed frames ignore later fragments,
  counted as `late`; a frame length other than the accepted size is rejected (sections 4, 5; A8, A10).
- [Medium, fixed] The host held the concrete `InProcessWorkerLink`: `IMediaLink` added (sections 3, 7; A15).
- [Medium, fixed] A5 and A20 had no harness and the bench records no exit code for a stopped node: they are process
  tests on loopback, and the shutdown budget is 1 second (section 8; A5, A20).
- [Medium, fixed] The host logged too little: open, busy, worker and per-identifier rejection lines, and the
  recreation count on the close line (section 5).
- [Medium, fixed] `IDatagramSocket` was missing from the architecture changes, and Windows' `ConnectionReset` was
  unstated (sections 3, 8).
- [Nit, fixed] Read-back was signalled twice: the capability flag is gone; implementing `IPixelReadback` is the signal.
- [Nit, fixed] The bounds exceeded what was probed: 256x256 and at most 120 frames per second, with a note that
  version 0 does no pacing (section 4).
- [Nit, fixed] The reassembler sat outside `Doment.Protocol`: it is safe code and takes only parsed fragments
  (section 3).
- [Nit, fixed] A delayed Hello could reopen a finished session: the last closed session's id and address are ignored
  (section 5; A25).
- [Nit, fixed] A18's question names the test step's 600-second cap.
