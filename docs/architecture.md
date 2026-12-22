# doment architecture

This is the living record of doment's architecture: which processes exist and what each owns, how they talk, which
projects exist and what they may reference, the platform seams, how doment builds against darkraise-framework, and
how third-party components are kept out. It was first written from the architecture-decisions spec of 2026-11-24
(`docs/dforge/specs/2026-11-24-architecture-decisions-design.md`), which stays as that day's decision log; this file
is the one kept current. Requirement numbers (R1, R176, ...) refer to the product spec,
`docs/dforge/specs/2026-11-24-doment-design.md`.

## Process model

| Role | Executable | First appears | Runs as | Owns |
|---|---|---|---|---|
| Host service | Linux: `doment-agent`. Windows: `doment-service.exe` | Linux M1 (its systemd unit in M4); Windows M7 | Linux: decided in M4 under the rules below. Windows: SYSTEM | The device key and the paired-device list; the handshake; the one policy decision point (R18); every network socket; the transport and the reliable control channel; the session inventory; the wake helper and relay-node roles; keyboard modifier state; the handles of system-wide virtual devices; supervision of the session agent |
| Session agent | Windows: `doment-session.exe`. Linux and macOS desktop hosts: later | Windows M7; Linux and macOS desktop hosts M16 | SYSTEM in the console session | Everything that needs the interactive session: capture, encode, audio capture, input injection, cursor, display topology, clipboard access, on-host prompts and the session indicator. No keys, no network sockets |
| Terminal host | Linux: a mode of the `doment-agent` binary, so R45's single binary holds. Windows: a mode of `doment-session.exe`, started with the user's token | Linux M4; Windows M7 | The user whose shells it runs; one instance per user and privilege level | Pseudo-terminals, the terminal state and scrollback used for snapshots, session identifiers, each session's process tree. No keys, no network sockets |
| Client | `doment` command-line client; `Doment.exe` Win32UI desktop app | Command line M1; desktop app M8 | The user | The client device key, the client side of the connection ladder, decode, presentation, audio playback, input capture, terminal rendering |
| Self-hosted server | `doment-server` | M3 | An unprivileged account | Directory, connection brokering, relay, wake helper; never a device private key or plaintext (R33) |
| Shared portable core | Libraries (see Module map) | M1 | - | Everything two or more roles share |

Rules:

- **One network endpoint per host.** Only the host service opens network sockets. One authenticated connection per
  client carries every channel (control, terminal, video, audio, input, clipboard, files, power), as R118 and R53
  need. That connection stays up while the session agent restarts or the console session changes (R83, R84, R87).
  Host and client open sockets only through three interfaces of `Doment.Core.Transport`: `IDatagramSocket` for UDP,
  and `IStreamListener` and `IStreamConnection` for the TCP fallback (Media transport). `UdpDatagramSocket` treats
  `ConnectionReset` on receive as no datagram, so an ICMP port-unreachable never ends a receive loop. The host
  listens for TCP on the port number of its UDP socket, and its receive thread blocks in one readiness wait
  (`IReadinessWait`) over the UDP socket, the listener and every TCP connection; it does not poll each socket. When
  accepting itself fails, as at the open-file limit, the wait leaves the listener out for 100 ms, so the loop does not
  spin and UDP goes on; `tcp accept failed <error>` is logged at most once a second.
- **Policy in one place.** Only the host service holds the device key and authorises (R18). Workers (the session
  agent and the terminal host) accept a link only from the host service, checked by the operating system (socket
  peer credentials, pipe access control), and trust what it sends. The host service reaches them only through the
  worker link (next section).
- **Control socket.** The agent's operator commands (`pair`, `devices`, `devices revoke`) reach a running `listen`
  through `control.sock` in its state directory, a Unix-domain socket created with mode 0600 inside the 0700
  directory. An accepted connection is kept only when its peer's uid (`SO_PEERCRED`, through
  `Doment.Platform.Linux.PeerCredentials`) is 0 or the agent's own effective uid; any other is closed before a frame
  is read. At most four control connections are open at once, and their frames are parsed in `Doment.Protocol.Control`.
  A failure to take one connection closes that connection and is logged; the agent goes on accepting.
  The control socket is not a channel of a paired device: local access gates it, as the operator's window gates
  pairing.
- **Terminals outlive the service.** A restart, crash, update or rollback of the host service leaves the terminal
  host and its shells running. When the service starts, it finds the running terminal hosts and lists their sessions
  again (R52, R145). Three rules follow:
  - *Outside the service's kill scope.* On Linux the terminal host runs in a systemd unit of its own, outside the
    service's control group (systemd's default kills every process of a restarted unit), as the configured user. The
    service finds it through a socket at a fixed per-user path. The "Host terminal service" epic chooses between a
    per-user unit with lingering and a template system unit, and how the service may start it; that choice also
    fixes the Linux service account. Its acceptance restarts the service unit and finds the shell alive. On Windows
    the host service launches the terminal host with the user's token, outside any job that closes with the service.
  - *Never killed by the service.* When a terminal host stops answering, its sessions are listed as unavailable,
    with a log line naming its process and its last heartbeat. A session agent that stops answering, by contrast, is
    killed and restarted (R83).
  - *Versions differ for days.* A terminal host keeps running the binary it was started from until its last session
    ends, then starts again from the installed one. The worker link therefore opens with a version exchange, and the
    service talks to a terminal host up to one minor version older or newer (an update, or a rollback under R148).
    Outside that range the service lists the sessions as "restart needed on the host", logs both versions and leaves
    the shells running.
- **Workers at lower privilege are untrusted input.** The terminal host runs as the user while the service runs as
  SYSTEM or a service account, so whatever the terminal host sends is parsed like network input: by safe code, with
  every length and offset copied out before it is validated. The framing and parsers of the socket and pipe form of
  the worker link live in `Doment.Protocol`, so the compiler enforces this rule. The terminal channel uses the socket
  or pipe only; shared memory is used only with the session agent, which runs at the service's own privilege.
- **User data under the user's identity.** Shells, received files and clipboard content are read and written under
  the identity of the signed-in user, never as SYSTEM or root, because a SYSTEM write into a user-chosen folder can
  be redirected by a link planted there. On Linux a process running as the user does it; on Windows a helper started
  with the user's token, or impersonation for each write, chosen by the file-transfer epic. What file transfer and
  clipboard do while no user is signed in is decided in the "Clipboard and file transfer protocol" epic and put to
  the owner there. Nothing is ever written as SYSTEM or root into a location a user can write.
- **Device handles in the service.** Virtual gamepad and virtual display devices are created and removed by the host
  service, so a session agent restart does not unplug them; the session agent only applies the display layout. This
  is inferred from how the ViGEmBus client works; the M9 epics confirm it.
- **Parsing before authentication is safe code.** Everything that parses bytes from an unauthenticated peer
  (handshake, pairing, discovery, address probes, relay framing, port-mapping replies) lives in `Doment.Protocol`,
  which compiles with unsafe code disallowed. Code that may use pointers for speed (error correction, media) only
  receives data from an authenticated, paired device or from the session agent. This is the condition for parsing as
  SYSTEM. The M10 security review (R142) decides whether the network endpoint moves to a low-privilege process, which
  would cost a second local hop and a second cross-process protocol.

## Worker link

The host service reaches the session agent and the terminal host only through one portable boundary, the worker
link, defined in `Doment.Worker`. Host code never calls a capture, encode, input or pseudo-terminal seam directly.

- **Typed channels:** media (encoded video, audio), encoder control, input, cursor, display topology, clipboard,
  on-host prompts, and terminal (bytes, snapshots, resize, lifecycle).
- **Contract.** It is written so that the in-process implementation cannot hide a fault that the cross-process one
  would have:
  - the link opens with a version exchange (see Process model);
  - a frame is a lease on a ring slot with an explicit release, and a full ring drops frames (R22);
  - a slot carries a whole frame, or one part of a frame as the encoder emits it, flagged first and last, so the hop
    adds no wait for a whole frame;
  - every control request is asynchronous and is answered by an acknowledgement tagged with a frame number;
  - the link has explicit states (worker absent, starting, running, session changed, console unavailable, version
    out of range) and a liveness heartbeat, with the per-worker outcome given under Process model;
  - stream discontinuities (new parameter sets, a resolution or HDR change, recovery after device loss) are in-band
    events;
  - each slot header carries the frame's stage timestamps as raw monotonic ticks, so frame timing (R12) works across
    processes;
  - the service packetises straight from the ring slot (one copy at most), and both ends wait on events from
    dedicated threads, never on thread-pool reads.
- **Two implementations:** in-process (unit tests and the M1 walking skeleton) and cross-process (a local socket or
  pipe, plus shared memory for the session agent). The terminal host needs the cross-process one on Linux in M4.
  R176 has it built and fault-tested in M2, in the epic "Local worker link", with a simulated session agent, so the
  socket half is not met first in M4 and the shared-memory half first in M7.
- **Built so far:** `IMediaLink` and the in-process media channel, `InProcessWorkerLink` over `MediaRing` and
  `MediaWorker` (M1 walking skeleton): leased ring slots with an explicit release, drops on a full ring, slots flagged
  first and last, a dedicated worker thread; the M1 Measurement harness stamps each slot with the frame's capture and
  encoded ticks, and the worker encodes through `IVideoEncoder`. M2's Media transport added `IMediaLink.Request`
  (encoder requests, merged in `EncoderRequests`), the frame kind, reference and newest request number on every
  lease, one outcome per captured frame that produced no lease (skipped, ring drop, encode failed) in frame order
  with the leases, and ring slots sized by the caller for a key frame at the granted maximum bitrate; the request
  number on a lease or outcome is the acknowledgement tagged with a frame number that the contract asks for. M2's
  "Local worker link" epic still owes the version
  exchange, the control, input, cursor, topology, clipboard, prompt and terminal channels, the link states and
  heartbeat, in-band discontinuities, the slot timestamps on the cross-process link and the cross-process
  implementation.

## Module map

A project may reference only the projects on its References line. Code used by two or more of host, client and
server lives in `Doment.Core`. Executables are composition roots (arguments, configuration and wiring only), except
`Doment.Server`, which holds the server's own logic.

| Project | Holds | References | Kind | First built |
|---|---|---|---|---|
| `Doment.Protocol` | Wire formats and parsers for everything that can arrive unauthenticated; control message definitions: `Doment.Protocol.Secure` (handshake, pairing, sealed records), `Doment.Protocol.Media` (the media format's inner types 42 to 49, its control records, the stream types and the TCP length-prefix framer) and `Doment.Protocol.Control` (the agent's control socket). No unsafe code, no native calls | - | portable | M1 |
| `Doment.Core` | Session security (`Doment.Core.Security`: device identity, the key schedule, pairing, the handshake, the record layer and the Unix key file store), transport (`Doment.Core.Transport`: `IDatagramSocket`, `IStreamListener`, `IStreamConnection`, `IFrameSink`, the UDP and TCP sockets and the transport cores; `Doment.Core.Transport.ErrorCorrection`: Reed-Solomon; `Doment.Core.Transport.Congestion`: the congestion controller; `Doment.Core.Transport.Pacing`: the pacer and the skip test), the test stream (`Doment.Core.TestStream`, release code: the synthetic pattern, the test screen and capture, the reference encoder, its decoder, the refresh-grid presenter, the verifying sink, frame sizes behind `IFrameSizes` (constant, the seeded content models and trace replay) and the trace reader), bitstream parsers, terminal state model, input, clipboard and file protocols, statistics and frame timeline, clock, relay forwarding, wake packets, the platform seam interfaces | Protocol, Darkraise | portable | M1 |
| `Doment.Simulation` | A simulated implementation of every seam (capture, encode, decode and presentation as fault-injecting wrappers over `Doment.Core.TestStream`; `ManualClock`; `SimulatedThreadScheduling`; a simulated key store and paired list), the seeded link model (`LinkModel`) and the simulated datagram and stream networks built on it. Synthetic and recorded sources are release code in `Doment.Core.TestStream`, not here | Core | portable | M1 |
| `Doment.Worker` | The worker link contract and its two implementations; the worker side: terminal host logic and the media worker runtime. The shared-memory ring is the only part of this project allowed pointer code | Core | portable | M1 |
| `Doment.Host` | Network endpoint, policy decision point, session inventory, supervision of workers | Worker | portable | M1 |
| `Doment.Client` | Device list, connection ladder, session, terminal attach, attention events | Core | portable | M1 |
| `Doment.Server` | The directory, enrolment, brokering, relay and wake-helper roles and the `doment-server` entry point | Core | portable | M1 |
| `Doment.Cli` | `doment` | Client; Simulation in simulation builds only | portable | M1 |
| `Doment.Agent` | `doment-agent` | Host; Platform.Linux from M2; Simulation in simulation builds only | Linux-bound | M1 |
| `Doment.Platform.Linux` | Linux seam implementations: socket peer credentials and directory sync (M2); the precise clock `PreciseClock` and media thread scheduling `LinuxThreadScheduling` (M2 Media transport); pseudo-terminal, power and wake readiness later. The key file store lives in `Doment.Core` | Core | Linux-bound | M2 |
| `Doment.Platform.Windows` | Windows seam implementations | Core, Darkraise.Win32UI | Windows-bound | M7 |
| `Doment.Service` | `doment-service.exe` | Host, Platform.Windows | Windows-bound | M7 |
| `Doment.Session` | `doment-session.exe` | Worker, Platform.Windows | Windows-bound | M7 |
| `Doment.App` | `Doment.exe` | Client, Platform.Windows, Darkraise.Win32UI | Windows-bound | M8 |
| `Doment.Bench` | The network test bench `doment-bench`, a build-only tool: scenario runner, seeded router, NAT model and probe commands | - | Linux-bound | M1 |

Rules:

- References are transitive, so a References line lists direct references only.
- **Worker code never references `Doment.Host`.** Worker executables and the worker side of `Doment.Worker` never
  reference it, so "no keys, no sockets" is a boundary the compiler enforces, not a convention. Where the terminal
  host is a mode of another binary (the agent on Linux, the session agent on Windows), the boundary is the project:
  terminal host logic lives in `Doment.Worker`. The "Windows terminal host" epic may give it an executable of its own
  and records that here.
- **Simulation never ships in a release binary.** An executable references `Doment.Simulation` only in a simulation
  build (`DomentSimulation=true`, set by test, bench and harness builds, which build or publish in Debug); a publish
  in any other configuration fails with DOMENT030 when that property is set or `Doment.Simulation` is among the
  resolved references. Since Media transport the test stream (R11) is release code in `Doment.Core.TestStream`, so
  release builds stream it; a simulation build adds only what tests inject (faults, simulated networks) and the
  `--yes` option of the two `pair` commands.
- Test projects sit beside the project they test, under `tests/`. The test bench and the measurement harness's
  runner, `tools/harness.sh`, are build-only tools under `tools/`. The harness's frame timeline, clock offset estimator
  and report live in `Doment.Core` (`Doment.Core.Timing`) and are joined in `Doment.Client`.
- The "Repository, build and NativeAOT" epic created the nine M1 projects and `Doment.Core.Tests`, and merged none.

## Platform seams and build order

Each seam is one named interface, declared in `Doment.Core`. Its signature is written by the first epic that
consumes the seam, not before, because a signature with no consumer is a guess.

| Seam | Interface | Called by | Signature declared in | First real implementation |
|---|---|---|---|---|
| Capture | `IFrameCapture` | Session agent | M1 Walking skeleton (`Doment.Core.Seams`: `IFrameCapture`, `IPixelReadback`, `CapturedFrame`, `IFrameSurface`) | M7 Desktop Duplication |
| Video encode | `IVideoEncoder` | Session agent | M1 Measurement harness (`Doment.Core.Seams`: `IVideoEncoder`, `VideoFormat`, `CodecStatus`, `EncoderCapabilities`; the `Encode` call shape is provisional until M2), completed in M2 Encoder control logic | M7 NVENC, Quick Sync, Media Foundation |
| Video decode | `IVideoDecoder` | Client | M1 Measurement harness (`IVideoDecoder`, `DecodedFrame`, `DecoderCapabilities`; the `Decode` call shape is provisional until M7), completed in M6 Video bitstream parsers | M7 Direct3D 11 video decode |
| Presentation | `IFramePresenter` | Client | M1 Measurement harness (`IFramePresenter`, `PresentStatus`, `RefreshEvent`, `PresenterCapabilities`), completed in M6 Frame pacing logic | M7 flip-model swap chain |
| Audio capture | `IAudioCapture` | Session agent | M3 Low-latency audio codec | M7 WASAPI loopback |
| Audio playback | `IAudioPlayback` | Client | M3 Low-latency audio codec | M7 WASAPI render |
| Input injection | `IInputInjector` | Session agent | M6 Input protocol and key mapping | M7 |
| Virtual display | `IVirtualDisplay` | Host service | M6 Display and cursor signalling | M9, exception X1 |
| Virtual gamepad | `IVirtualGamepad` | Host service | M6 Input protocol and key mapping | M9, exception X2 |
| Pseudo-terminal | `IPseudoTerminal` | Terminal host | M4 Host terminal service | M4 Linux, M7 Windows pseudo-console |
| Device key storage | `IDeviceKeyStore` | Host service and client | M2 Device identity, pairing and encrypted sessions (`Doment.Core.Seams`: `IDeviceKeyStore`, `IDeviceKey`, `KeyStoreStatus`, `KeyStoreResult`) | M2 Unix key file store (`KeyFileStore`); M7 a non-exportable CNG key |
| High-resolution timers | `IMonotonicClock`, whose `WaitUntil` neither spins nor sleeps in whole milliseconds | Host service: the session's sender thread and the media worker | M1 Walking skeleton (`Doment.Core.Seams.IMonotonicClock`); a seam row since M2 Media transport. Simulated: `ManualClock`. Contract suite: `MonotonicClockContract` | M2 Linux `PreciseClock` (`clock_nanosleep` on `CLOCK_MONOTONIC`, absolute); Windows M7 |
| Thread scheduling | `IMediaThreadScheduling` | Host service: the session's sender thread | M2 Media transport (`Doment.Core.Seams`: `IMediaThreadScheduling`, `SchedulingResult`). Simulated: `SimulatedThreadScheduling`. Contract suite: `ThreadSchedulingContract` | M2 Linux `LinuxThreadScheduling` (`SCHED_FIFO` priority 10 when permitted); Windows M7 |
| Packet marking | `SetTrafficClass` on `IDatagramSocket`, `IStreamListener` and `IStreamConnection`, returning `TrafficClassStatus` | Host service and client | M2 Media transport (`Doment.Core.Transport`). Simulated: the sockets and connections of `SimulatedDatagramNetwork` and `SimulatedStreamNetwork`, which return a configured status. Contract suite: `TrafficClassContract` for datagram sockets; the TCP side is tested in `TcpStreamTests` and `SimulatedStreamNetworkTests` | M2 Linux: DSCP 34 through `SocketOptionName.TypeOfService`, read back to confirm (`UdpDatagramSocket`, `TcpStreamListener`, `TcpStreamConnection`); on Windows `Unsupported` until M7 adds qWAVE |

Every seam has a simulated implementation in `Doment.Simulation`, written by the epic that declares its signature.

The requirements already imply more platform-bound functions. Each gets a seam in the epic named here, and a row in
the table above when it does: network interfaces (M5, R66), LAN discovery (M3, R44), power actions and wake readiness
(M5, R69-R70), session events and worker launch (M7, R83), client input capture (M7, R103), clipboard access (M9,
R131), on-host prompts (M8, R113).

Seam rules:

1. **Opaque frames.** A video frame is metadata (size, timeline, dirty rectangles, cursor, HDR data) plus a surface
   owned by the platform family that made it. Portable code never reads pixels on the production path. Capture and
   encode come from one family, decode and presentation from one family, chosen once in the composition root.
   Reading pixels back is a separate optional capability, used by the verifying sink and the sharpness measurement.
2. **Injected clock.** Stages stamp the frame timeline through a clock passed in (`IMonotonicClock`), so pacing and latency logic run
   against a simulated clock (R74). The timeline starts at the capture timestamp, `CapturedFrame.Timestamp`: the
   frame's present time on the host screen, in that clock's ticks.
3. **Hot-path discipline.** Seam calls come from dedicated threads owned by the caller, do not allocate at steady
   state, and use no `async` on the frame path.
4. **Status, not exceptions.** Device loss, a mode change, a missing driver or denied access are returned as status
   values. Every seam says how it is recreated, so the session survives (R87), and reports "unavailable" at start-up
   when its component is absent (R129, R134).
5. **Capabilities.** Each seam reports the capability set that negotiation uses (R27).
6. **One contract suite per seam**, run against the simulated implementation on Linux and against the real
   implementation on its platform, so the two are held to the same behaviour.

Build order:

- **Portable projects first, on Linux.** Portable projects target `net10.0`, call no operating-system-specific API,
  and are built and verified on Linux from M1 to M6. One exception: .NET's Unix file-mode APIs (`UnixCreateMode`,
  `File.GetUnixFileMode`, `File.SetUnixFileMode`), at call sites guarded by `OperatingSystem.IsWindows()`, in the key
  file store, the state directory and the paired lists (`KeyFileStore`, `StateDirectory`, `PairedListFile`). R6 (compile for linux-x64 and win-x64 on Linux) is enforced by
  the "Repository, build and NativeAOT" epic.
- **Linux-bound** code lives in `Doment.Platform.Linux` and its tests, `Doment.Agent`, the network test bench (`Doment.Bench`
  and `Doment.Bench.Tests`) and `Doment.EndToEnd.Tests`.
- **Windows-bound projects from M7**, and Windows-bound code is reached only through an interface declared in a
  portable project.
- **The Linux solution filter from M7.** Linux builds use a solution filter without the Windows-bound projects,
  because `Darkraise.Win32UI` targets `net10.0-windows` and stops a Linux build with NETSDK1100. Whether Linux also
  compile-checks those projects is decided in the M7 "Windows build and CI" epic.

## Consuming darkraise-framework

### The reference

Every reference to the framework is a `ProjectReference` through one MSBuild property, `DarkraiseFrameworkPath`.
Allowed framework projects, relative to that path:

- `src/Darkraise/Darkraise.csproj`, from any project;
- `src/Darkraise.Win32UI/Darkraise.Win32UI.csproj` and
  `src/Darkraise.Win32UI.Generators/Darkraise.Win32UI.Generators.csproj`, only from a project whose
  `TargetFramework` starts with `net10.0-windows`.

The build refuses any other framework project (DOMENT012, see the next section).

### One framework worktree per doment checkout

`DarkraiseFrameworkPath` defaults to `external/darkraise-framework` inside the checkout being built: a git worktree
of the framework repository, ignored by doment's git. The primary checkout and every linked doment worktree each have
their own, so two doment branches with different pins build side by side, a framework edit in one does not disturb
another, and no build writes into a checkout that other apps use. The two stub files `external/Directory.Build.targets`
and `external/Directory.Packages.props` end MSBuild's upward search there, so doment's root build files apply to
doment's projects only.

Overrides: the property itself (`-p:DarkraiseFrameworkPath=<path>`) or the environment variable
`DARKRAISE_FRAMEWORK_PATH`. Both must be absolute paths; the property wins when both are set, and the pin check
applies to the overridden path. A relative override fails the build (DOMENT004), because project references resolve
relative to each project.

Other properties set by the root `Directory.Build.props`, each only when it is empty:

| Property | Default | Meaning |
|---|---|---|
| `DomentRepoRoot` | the directory of the root `Directory.Build.props` | Checkout root, with a trailing slash |
| `DomentFrameworkPinFile` | `$(DomentRepoRoot)build/darkraise-framework.pin` | The pin file |
| `FrameworkPinStrict` | `false` | `true` turns DOMENT001 and DOMENT002 into errors |
| `DomentRegisterFile` | `$(DomentRepoRoot)docs/third-party-exceptions.md` | The exception register |
| `DomentBuildOnly` | `true` for a project under `tests/` or `tools/`, else `false` | Shipping or build-only |
| `DomentAuditStrict` | `false` | `true` turns the NuGet audit warnings NU1901 to NU1904 into errors |

The root build files also keep DOMENT001 and DOMENT002 out of "warnings as errors", so strict mode is the only thing
that turns them into errors. `DomentPlatform`, `DomentSimulation` and `DomentFormatCheck` are set by the root
`Directory.Build.targets` (see Repository and build).

### The pin

`build/darkraise-framework.pin` holds one line: the full framework commit this doment commit is built and tested
against. Its first value was the framework remote's master on 2026-11-24, `e3cb121d83147eef363559d6f6bd4becda4b9e89`.
On 2026-12-15 the framework's master was force-pushed with rewritten history, which left that commit off it; the same
merge is `448b6c751ec7111ba631253ecb62c4648b04ab9b` there, with an identical tree. The pin moved to it on 2026-12-22.

The framework's standing rule is that commits stay local and the owner pushes. A doment feature branch may therefore
pin a framework commit that exists only on this machine. On doment's master and on pull requests into it, CI
requires the pin to be an ancestor of the framework's remote master (DOMENT005), as the gate does when it runs on
doment's main branch; on any other branch CI requires only that the pin exists on the framework's remote, because its
framework checkout fetches it from there. With `DOMENT_GATE_PIN_ON_MASTER=1` the gate applies the ancestor check on
any branch or a detached HEAD.

### `tools/framework.sh`

`tools/framework.sh sync | pin | release` manages the checkout's framework worktree. It exits 0 on success, 1 on a
refusal or failure and 2 on bad usage, and its messages go to stderr, each starting with `framework.sh: `.

- The worktree is `$DARKRAISE_FRAMEWORK_PATH` when set, else `<checkout>/external/darkraise-framework`.
- The framework clone is `$DARKRAISE_FRAMEWORK_REPO` when set, else `darkraise-framework` beside doment's primary
  checkout. With neither, the script fails and names both places it looked.
- **`sync`** creates the worktree at the pin, or moves an existing one to it with `git switch --detach <pin>`. It
  fetches the commit first when the clone lacks it, and skips Git LFS downloads (the build does not need the
  framework's test corpus). It leaves the worktree on a detached HEAD and never moves, resets or deletes a branch. It
  refuses to move a worktree that is not clean, or whose HEAD is reachable from no framework branch and no
  remote-tracking ref, and says which. It also runs `git worktree prune` in the framework repository, which drops the
  entry of any framework worktree whose directory is gone, other apps' included.
- **`pin`** writes the worktree's commit into the pin file. It refuses when the worktree is not clean, and warns when
  the commit is not on a branch of the framework's remote.
- **`release`** removes the worktree through the framework repository (`git worktree remove`). It refuses when the
  worktree is not clean or its HEAD is reachable from no framework branch and no remote-tracking ref, and names the
  first offending path or the commit.

**Clean** means one thing everywhere (the build check, `sync`, `pin` and `release`): `git status` over the whole
worktree reports no modified, staged or untracked file, and no ignored file outside directories named `bin`, `obj`,
`.vs` and `.idea`. The framework ignores `*.user`, and MSBuild imports a `<project>.csproj.user` file, so an ignored
file elsewhere can change the build.

**Reachable** means `git for-each-ref --contains HEAD refs/heads refs/remotes` lists at least one ref.

A doment worktree is removed only after `release`.

### The framework checks

They run once per build, whatever the number of projects:

| Code | When | Kind |
|---|---|---|
| DOMENT003 | The framework directory does not exist; names the path and `tools/framework.sh sync` | Error, before restore |
| DOMENT004 | `DarkraiseFrameworkPath` or `DARKRAISE_FRAMEWORK_PATH` is not an absolute path | Error, before restore |
| DOMENT001 | The worktree is not at the pin, or not clean; names the actual and the pinned commit and the first offending path | Warning, so framework work in progress still builds; an error with `FrameworkPinStrict=true` |
| DOMENT002 | The framework directory is not a git checkout, or git is not installed, so the commit cannot be verified | Warning; an error with `FrameworkPinStrict=true` |
| DOMENT006 | The pin file does not hold one full 40-character commit hash | Error |
| DOMENT005 | On doment's `master` or `main` (or any branch or a detached HEAD with `DOMENT_GATE_PIN_ON_MASTER=1`), the pin is not an ancestor of the framework's `origin/master` | Gate error |

The gate command and CI build with `FrameworkPinStrict=true`, so a doment commit cannot pass its gates against a
framework tree other than the pinned commit.

### Working on the framework

Framework changes are made in the checkout's framework worktree, on a framework branch, following the framework's own
workflow and conventions. A change reaches doment through a commit that moves the pin (`tools/framework.sh pin`),
and the pin moves in a commit of its own. A doment commit passes its gate only against a clean worktree at the pin,
so the framework change is committed and the pin moved before the doment commit that needs it. On doment's main
branch the pin must be a commit on the framework's remote master. Rolling back is reverting the pin commit.

### Contribution rule

A piece goes into the framework when it is product-neutral and another darkraise app could use it: no doment
protocol, session or policy type appears in its public surface. Product logic stays in doment. Where the framework
already has a facility (logging, dependency injection, settings), doment uses it instead of writing its own. Known
contributions: the audio codec (M3), the video surface control (M7), the terminal control (M8).

### Limits

1. **Feature-branch pins can become unbuildable.** A doment feature-branch commit that pinned an unmerged or
   unpushed framework commit can stop building once that framework branch is rewritten or deleted. Only commits whose
   pin is on framework master are guaranteed to stay buildable.
2. **The framework repository is private** and doment's is public, so only someone with framework access can build
   doment, and CI reads it through a read-only deploy key on the framework repository (`doment CI (read-only)`, held
   in doment's secret `DARKRAISE_FRAMEWORK_DEPLOY_KEY`).
3. **Removing a doment worktree without `release` discards uncommitted framework work.** The framework worktree is
   ignored by doment's git, so removing a doment worktree any other way deletes it without a prompt.
4. **Write access to doment implies read access to the framework.** Anyone who can push a doment branch can change
   `ci.yml` to print the deploy key. Leaving the workflow alone is no barrier either: every ghr runner is one user
   with one persistent `HOME`, so a branch's build, restore or test code can leave a git hook (through `~/.gitconfig`)
   or an `~/.ssh/config` entry that runs during a later job's framework checkout, while the key is present.
   `persist-credentials: false` only removes the key once the checkout step ends. Today only the owner has write
   access.
5. **No merge queue while ghr serves doment.** ghr does not refuse `merge_group` jobs, and a merge queue runs a fork
   pull request's code as base-repository code.
6. **The key is readable on a ghr host during the framework checkout.** It is in that step's process
   environment, which another job running on the ghr host as the same user can read. That is inside ghr's trust
   domain: every repository it serves is the owner's. A GitHub-hosted runner serves one job and is then discarded.

## Third-party register and gate

### The register

`docs/third-party-exceptions.md` is the only list of components in doment that are not doment code,
darkraise-framework, .NET, an operating-system API or a GPU-driver interface. People approve it and the build parses
it. It has three tables:

1. **Exceptions:** components that ship or are installed with doment (rows `X<n>`).
2. **Build-and-test-only tools:** components that never reach a shipped binary (rows `B<n>`).
3. **Platform packages:** packages the .NET SDK adds without a `PackageReference` in any doment project, or that
   arrive through an allowed framework project and are published by Microsoft.

A new row in table 1 or 2 needs the owner's approval; a new platform-packages row is a reviewed change. The register's
own preface gives the columns and the matching rules (exact identifiers, a trailing `.*` after a prefix as the only
wildcard, case-insensitive).

**Classification.** A project ships unless its path relative to the checkout root starts with `tests/` or `tools/`;
those are build-only.

### The build check

MSBuild logic imported by the root `Directory.Build.targets`, so every project gets it without opting in. It is one
inline C# source, `build/Doment.BuildChecks.cs`, compiled by MSBuild's RoslynCodeTaskFactory, so it needs nothing
beyond the .NET SDK (and git for the pin check). In every build, per project, it fails on:

| Code | When |
|---|---|
| DOMENT010 | A package in the project's restore output (direct, transitive, SDK-added, or arriving through a referenced project such as the framework; analyzer-only packages included) is in no table. Names the project, the package and version, the register and how it arrived: `direct reference`, `through <package>` or `through project <name>` |
| DOMENT011 | A shipping project resolves a build-and-test-only package (names the row), or references a build-only project |
| DOMENT012 | A `ProjectReference` resolves under `$(DarkraiseFrameworkPath)` or outside the checkout and is not an allowed framework project; checked before restore |
| DOMENT013 | The register is malformed: a missing table or column, a duplicate ID, or an empty required cell; names the row and the column |

Each build also logs `DOMENT-PACKAGES: <n>`, the number of distinct packages in the project's restore output.

### The gate command

```
build/gate.sh [<tree>]
```

`<tree>` defaults to the repository that holds the script. The gate checks every git-tracked `*.csproj`, `*.fsproj`
and `*.vbproj` in the tree, whether or not a solution lists it, except those under `tests/build/fixtures/`, which
holds deliberately wrong fixtures. Each project gets the build check above with `FrameworkPinStrict=true`, and the
framework checks run once for the tree. The gate also fails on:

| Code | When |
|---|---|
| DOMENT020 | A tracked project file does not import the root `Directory.Build.targets` |
| DOMENT021 | `.config/dotnet-tools.json` names a tool that is not a build-and-test-only row |
| DOMENT022 | A tracked `.dll`, `.exe`, `.so`, `.dylib`, `.a`, `.lib`, `.sys`, `.nupkg` or `.snupkg` file is listed in no files cell of table 1 or 2 |
| DOMENT005 | On `master` or `main`, or on any branch or a detached HEAD with `DOMENT_GATE_PIN_ON_MASTER=1`: the pin is not an ancestor of the framework's `origin/master` (fetched first, unless `DOMENT_GATE_NO_FETCH=1`) |

It prints every violation once, not only the first, then one summary line:

```
gate: <p> projects checked, <k> packages seen, <v> violations
```

It exits 0 when there is no violation, 1 when there is any, and 2 when `<tree>` is not a git work tree or its path
holds one of `;`, `%`, `$`, `@`, `"`, `,`, `&` and `<`, which MSBuild cannot take in a path (`&` and `<` also break
the inline build tasks, whose bodies MSBuild re-parses as XML after expanding the path into them). The refusal
covers the tree path only; a `DARKRAISE_FRAMEWORK_PATH` holding these characters is not checked. On `master` or
`main` with a malformed pin or no framework worktree, the gate skips the ancestry check and leaves the report to the
framework check, so each problem is reported once. `.gitattributes` makes every text file LF and marks the binary
types above as not text.

### What the check cannot see

Source code copied or ported from a third party, native libraries loaded by name at run time, and bundled assets of
third-party origin (fonts, images, data files). Each still needs a register row by rule; review and the M10 security
review enforce it.

### Tests

`tests/build/run.sh [<regex>]` proves the framework checks, `tools/framework.sh`, the register parser, the build
check and the gate on stand-in repositories and generated fixture trees, with no network access.
`tests/build/repository-build.acceptance.sh [<regex>]` proves the repository and build rules below on the real
checkout and on stand-in trees under `artifacts/acceptance/`, with the user's normal NuGet sources.

## Repository and build

### Toolchain

- `global.json` pins SDK 10.0.404 with `rollForward` `latestPatch` and selects Microsoft Testing Platform as the
  test runner. SDK 10.0.404 is installed under `/usr/local/share/dotnet` and linked as `/usr/local/bin/dotnet`, which
  every shell on the machine now resolves first; apt's 10.0.302 stays installed (its runtime 10.0.10 fails the
  NativeAOT restore on GHSA-p3jp-9v83-76w9). Undo: remove `/usr/local/share/dotnet` and the link.
- clang comes from apt (`apt remove clang` undoes it); no build file sets `CppCompilerAndLinker`.
- On a CI runner the SDK comes from `actions/setup-dotnet` (from `global.json`, installed under `$RUNNER_TEMP/dotnet`)
  and clang from ghr's managed packages (see CI).
- `docs/dforge/research/2026-11-24-build-probes.md` records the probes the build mechanisms rest on.

### Solution

`doment.slnx` lists the projects of the Module map built so far, under `/src/`, the network test bench
`tools/Doment.Bench` under `/tools/`, and under `/tests/` `tests/Doment.Core.Tests`, `tests/Doment.Bench.Tests` and
the walking skeleton's `Doment.Protocol.Tests`, `Doment.Simulation.Tests`, `Doment.Worker.Tests`,
`Doment.Host.Tests`, `Doment.Client.Tests` and `Doment.EndToEnd.Tests`; M2 adds `src/Doment.Platform.Linux` and
`tests/Doment.Platform.Linux.Tests`.
Every project targets `net10.0`; the libraries set `IsAotCompatible`, and `Doment.Server` (`doment-server`),
`Doment.Cli` (`doment`) and `Doment.Agent` (`doment-agent`) set `PublishAot` and `TrimmerSingleWarn=false`;
`Doment.Bench` (`doment-bench`) does not. The
executables share `Doment.Core.StandardOptions` (`--version`, `--help`, usage with exit 2), and the version is
`VersionPrefix` 0.1.0 in the root `Directory.Build.props`. `tests/Directory.Build.props` holds the test package
versions (xUnit v3 4.0.2, Microsoft Testing Platform 2.5.1). Publish output goes to `artifacts/`, which git ignores.

### Conventions

`build/Doment.Conventions.props` sets nullable, implicit usings, the latest language, warnings as errors, the
`latest-recommended` analysis level, code style in the build, and CA1416 as an error. The root `.editorconfig` is the
framework's, without its `DRUI020` line, with LF line endings, and with IDE0161, IDE0028 and IDE0300 to IDE0305 at
`warning`; each change carries a `# doment:` comment. Every build checks formatting with CSharpier 1.2.6
(`.config/dotnet-tools.json`, `printWidth` 130 as the framework's `.csharpierrc`). doment and the framework move their
CSharpier version together.

### Build properties

| Property | Set by | Values |
|---|---|---|
| `DomentPlatform` | `build/Doment.Platform.targets`, after the project body, from the Module map's Kind column | `portable`, `linux` (`Doment.Agent`, `Doment.Platform.Linux`, `Doment.Bench`, `Doment.Bench.Tests`, `Doment.EndToEnd.Tests`) or `windows` (`Doment.Platform.Windows`, `Doment.Service`, `Doment.Session`, `Doment.App`); only a global property overrides it |
| `DomentSimulation` | `build/Doment.Simulation.targets` | `false` by default; `true` gives `Doment.Cli` and `Doment.Agent` the `Doment.Simulation` reference and `DOMENT_SIMULATION` |
| `DomentFormatCheck` | `build/Doment.Format.targets`, after the project body | `true`; only a global `false` turns the format check off |
| `DomentAuditStrict` | `build/Doment.Conventions.props` | `false` by default, `true` in `build/check.sh` |

A portable project cannot switch CA1416 off in its own file with `NoWarn`, `RunAnalyzers`, `EnableNETAnalyzers`,
an `AnalysisLevel` or `AnalysisLevelInteroperability` ending in `none`, or by clearing `TreatWarningsAsErrors` and
`WarningsAsErrors`: `build/Doment.Platform.targets` sets them back after the project body. Diagnostics:

| Code | When |
|---|---|
| DOMENT030 | A publish in a configuration other than Debug with `DomentSimulation=true` or `Doment.Simulation` among the resolved references |
| DOMENT031 | A compiled file is not formatted; one line per file |
| DOMENT032 | CSharpier is not restored (`dotnet tool restore`) |
| DOMENT033 | A portable project declares a native import, references `System.Runtime.InteropServices.NativeLibrary`, carries an assembly-level `SupportedOSPlatform`, or does not target `net10.0` |
| DOMENT034 | `Doment.Protocol` references `Unsafe`, `MemoryMarshal`, `Marshal`, `NativeMemory` or `CollectionsMarshal`, or a `LoadUnsafe`, `StoreUnsafe`, `LoadAligned`, `StoreAligned`, `LoadAlignedNonTemporal` or `StoreAlignedNonTemporal` member of `Vector`, `Vector<T>` or `Vector64` to `Vector512`, directly or through code the compiler generates; carries `UnverifiableCodeAttribute` (unsafe code turned on another way, such as a compiler response file); or sets `AllowUnsafeBlocks` to true |

The assembly findings of DOMENT033 come from `build/Doment.PortableCheck.cs`, a reader of the output assembly's
metadata tables in netstandard 2.0 code, because the inline task factory cannot reference
`System.Reflection.Metadata`. A Windows-only call guarded by `OperatingSystem.IsWindows()`, an API .NET does not
annotate, `#pragma` or `SuppressMessage` suppressions, and a CA1416 severity set in an `.editorconfig` or
`.globalconfig` below the root pass these checks; review catches them.

### `build/check.sh`

```
build/check.sh [<step>...]      steps: build, portable, aot, test; default: all four in this order
```

It checks the tree that holds it, found without git, with `-c Release -p:FrameworkPinStrict=true
-p:DomentFormatCheck=true -p:DomentAuditStrict=true` on every call. `build` builds `doment.slnx`; `portable` builds
each portable project for linux-x64 and win-x64 (win-x64 with `PublishAot=false`); `aot` publishes each `PublishAot`
project to `artifacts/publish/<name>/linux-x64/`, fails on any warning line, and runs the binary with `--version`;
`test` runs `dotnet test --solution doment.slnx --no-ansi --max-parallel-test-modules 3`, three test modules at a time
unless `DOMENT_CHECK_TEST_MODULES` names another whole number (CI sets 1), with `DOMENT_CHECK_TIMING_TESTS` choosing
whether the tests of `build/timing-tests.txt` run with the rest (`run`, the default), are left out (`skip`) or run alone
(`only`, which fails when none of them ran), and with plain output because CI's is coloured otherwise and hides the
`failed` and summary lines. The modules mostly wait on wall-clock time: on 2026-11-29 one at a time took 772 s and three
at a time 296 s with the same results, while all eight at once failed a timing-bound test under the load they raised
(`docs/dforge/test-simplifier/2026-11-29.md`). After `check: test ok` the step prints the summary's `total`, `failed`,
`succeeded` and `skipped` lines, indented four spaces; it fails with `test summary not found in the dotnet test output`
when the four are not there. It exports `DOTNET_ROOT` as the directory of the `dotnet` on PATH, runs each call in a
process group of its own under a timeout (600 s, 1200 s for a publish, 1500 s for the test step, or
`DOMENT_CHECK_TIMEOUT`), kills that group on expiry and on INT or TERM, and stops at the first failed step. It prints
`check: <step> ok` or `check: <step> failed` with indented cause lines, and last `check: <n> steps run, <f> failed`; it
exits 0, 1 on a failure, 2 on an unknown step or a bad value of `DOMENT_CHECK_TEST_MODULES`, `DOMENT_CHECK_TIMING_TESTS`
or `DOMENT_CHECK_TIMEOUT`, before any step runs.

## Network test bench

`doment-bench` (`tools/Doment.Bench`) runs processes in isolated network namespaces behind a seeded user-space router
with delay, jitter, loss, rate limits and the RFC 4787 NAT model (R10). It is a build-only tool: nothing ships it.
`docs/dforge/specs/2026-11-27-network-test-bench-design.md` is its full specification.

### Command

```
bash tools/bench.sh run <scenario.json> --out <dir> [--seed <n>]
bash tools/bench.sh probe send|recv|echo|reflect ...
```

`tools/bench.sh` works from any directory. It builds the bench in Debug with its output on standard error, so standard
output is the bench's alone, then runs it. `--seed` overrides the scenario's seed. A run writes `trace.jsonl` (one
line per packet per queue, plus NAT mapping lines), `report.json` (seed, scenario SHA-256, exit code, setup failure,
each node's state, times and kernel counters, each queue's fate counts and delay and lateness percentiles), and each
node's log `nodes/<name>.log` and working directory `nodes/<name>/`.

### Scenario

A JSON file with `seed`, `timeoutSeconds` (default 60), `networks[]` (`name`, `subnet`), `nats[]` (`name`, `inside`,
`outside`, `address`, `type` or `mapping` and `filtering`, `ports` `preserve` or `random`, `mappingTimeoutSeconds`
(default 120, refreshed by outbound packets only), and a queue profile per side and direction) and `nodes[]` (`name`,
`network`, `address`, `command`, `env`, `wait`, `up`, `down`, `clockOffsetSeconds`). A queue profile holds `delayMs`, `jitterMs`,
`lossPercent`, `rateKbps` and `queueBytes`. Node and NAT names share one namespace. A node command whose first word is
`probe` runs the bench's own probe: `send` and `recv` write tab-separated files, `echo` returns each datagram, and
`reflect` answers with the source address it saw.

`clockOffsetSeconds`, an integer from 0 to 1,000,000 (default 0), runs a node's command under `unshare --net --time
--monotonic <n>`, so its monotonic clock reads `n` seconds ahead of every other node's; any other value is a scenario
error naming its JSON path (`$.nodes[<i>].clockOffsetSeconds`).

### How a run works

The outer bench starts `setpriv --pdeathsig KILL -- unshare --user --map-root-user --net --pid --fork --mount
--mount-proc --kill-child -- <bench> inner` from its main thread. The inner bench is PID 1 of those namespaces and
starts each node with `posix_spawn` (default signal dispositions, nothing blocked) in a network namespace of its own
behind a TUN device. It holds each namespace through a descriptor until the report is written, so a node's device and
counters outlive its process. The router reads every device; each packet passes the sender's `up` queue and the
receiver's `down` queue on each hop, and crosses NATs in series. A NAT translates, filters and opens or refreshes a
mapping when the packet leaves the queue in front of it, so a packet lost or still queued on the way never reaches
the NAT's table. Both benches set SIGCHLD to its default disposition at start, whatever their parent left, so they
can reap their children. Every random draw is SplitMix64 keyed by the seed,
the queue and the packet's identity (sender, source and destination names, sequence), so a seed replays the same
fates.

Fates: `delivered`, `loss`, `queue` (rate-queue overflow), and the router's own drops `filtered`, `hairpin`,
`no-route`, `unsupported`, `node-exited` (released after its receiver was reaped) and `run-ended` (read after the last
waited node exited, from a node still running). The run ends when the last waited node exits and every exited node's
device is read empty; the bench then stops the other nodes (SIGTERM, 2 s, SIGKILL) and writes the report.

Exit codes, in this order: 2 usage or scenario error, 4 missing prerequisite, 5 node setup failed, 3 stopped (INT or
TERM to the outer bench) or `timeoutSeconds` passed, 1 a node exited non-zero, 0 otherwise; 6 from the outer bench
when the inner bench ended by a signal, exited with a code outside 0 to 5 (7 when a node's device could not be read, or a
delivery not written to it; no report is written then), exited 1 without a report (a signal under util-linux 2.39, or a
launch that failed), or was killed `timeoutSeconds` plus 10 s after the launch.

### Prerequisites

Linux with unprivileged user, network, PID and mount namespaces; `unshare`, `nsenter` and `setpriv` (util-linux) and
`ip` (iproute2) on `PATH`; and `/dev/net/tun` that opens read-write inside the namespaces. `run` checks all of them,
the whole launch line included, before any node starts, and exits 4 naming what failed. When any node has a non-zero
`clockOffsetSeconds`, the check also runs `unshare --time --monotonic 1 true` inside the launch namespaces and names
`time namespaces (unshare --time --monotonic)` when it fails. A missing prerequisite fails the tests, except
under `DOMENT_BENCH_SKIP_UNAVAILABLE=1`, which only `build/ci.sh` sets: there, a test that starts the bench is
skipped with the exit-4 message, and the `check` job prints a warning with the skipped count (network test bench
amendment A14). The hosts of the ghr pool allow unprivileged user namespaces (bench register row 36). GitHub's
`ubuntu-24.04` refuses them (`kernel.apparmor_restrict_unprivileged_userns` 1), so the workflow sets that to 0 on its
machines: the harness suites of `acceptance-repo` fail without them.

### Limits

- IPv4 and UDP only: IPv6, TCP, ICMP and IP fragments are dropped and counted as `unsupported`.
- No NAT hairpinning: such a packet is dropped as `hairpin`. M3's case of two peers behind one carrier-grade NAT
  needs it added as a NAT option.
- No UPnP, NAT-PMP or PCP; no burst-loss models, duplication or corruption.
- Linux only: the bench does not run on Windows or macOS.
- Four outcomes depend on real time and are not exact between runs: which packets a full rate-limited queue drops;
  when a mapping expires; which of two inside endpoints gets a contended outside port; and, once jitter reorders
  requests, which request the k-th reply of a reflecting node answers.
- A node that binds a fixed port must pick one outside the kernel's ephemeral range; the probe's `--bind` and `--port`
  refuse a port inside it.
- A node whose first sends from two unbound sockets race does not get the same port ordinals on every run.
- A packet addressed to an ephemeral port before its owner has sent from it, or to a mapping that does not exist when
  the packet is read (expired, or guessed ahead), is keyed by the raw port number, and its draws are not repeatable.
- A run that is stopped or passes `timeoutSeconds` writes no fate line for the packets still queued; its trace and
  report counts leave them out.
- Each node's TUN device has a transmit queue of 10,000 packets; a router stall longer than that queue at a node's
  send rate loses packets before the router reads them, counted in the node's `tunTxDropped`.

## Walking skeleton

The M1 "Walking skeleton" epic (`docs/dforge/specs/2026-11-27-walking-skeleton-design.md`) carries a synthetic frame
stream from a capture, through the in-process media ring and the host's endpoint, over UDP, to the client's
reassembly and a byte-for-byte verifying sink. It first ran only in simulation builds (`-p:DomentSimulation=true`,
symbol `DOMENT_SIMULATION`); since Media transport, release builds of both executables run the same commands over
the test stream of `Doment.Core.TestStream`, and only `--yes` is left to simulation builds (Media transport,
"Commands and release builds").

- **Wire format.** The skeleton's wire format version 0 (`Doment.Protocol.Skeleton`, its fragmenter and its
  reassembler) is retired: Media transport deleted it in M2, and a sealed plaintext that holds a version-0 datagram
  is rejected and counted `version`. Sessions run in the media format (Media transport, "Wire format").
- **Host session rules** (`Doment.Host.HostEndpoint` and `HostSession`): one session at a time; a StreamRequest
  record while idle opens one, one while a session is active gets StreamBusy 1, one out of bounds StreamBusy 2, a
  capture that cannot start StreamBusy 3; a dedicated sender thread paces each ring frame's packets (Media
  transport, "Pacing and skipping"); when the worker ends, one StreamEnd record on the reliable control stream, then
  2 s for a Bye once it is acknowledged (else `no-bye`), or `control-timeout` when it stays unacknowledged for 10 s;
  3 s without an opened datagram from the client before the worker ends closes the session as `client-lost`; each
  session prints one open and one close line on standard error, the close line reading `session <id hex> close peer
  <addr:port> frames <sent> ringDrops <n> encodeFailed <n> recreated <n> rejected <n> end <...> worker <reason>`,
  where the id is the connection id the host chose. A capture or an encoder that throws costs its stream, never the
  agent: in its start the client gets StreamBusy 3, later StreamEnd reason 6 (`failed`), and the exception goes only
  to the host's log, as one line `worker failed <exception>` (`IMediaLink.Failure`), because its text can hold paths.
  A sender thread the system refuses costs its stream too: the grant is out by then, so the client gets StreamEnd
  reason 6 with zero counts, and the host logs `sender failed <exception>`.
- **Client session rules** (`Doment.Client.ClientSession`; the media session in `MediaClient`, decode and
  presentation in `MediaPath`): one StreamRequest record on the control stream after the handshake; a Keepalive when
  it has sent nothing else for 500 ms; frames assembled in a 64-frame window; one Bye on the control stream on
  StreamEnd, or on a stall of 3 s, `--timeout` or SIGINT after the start, and the session is over when the host
  acknowledged it or after 1 s; one JSON summary line on standard output, of 21 fields: the skeleton's
  thirteen, then `transport`, `keyFrames`, `recoveryFrames`, `fecRecoveredFrames`, `referenceLost` and
  `congestionSkips`, then Media sources' `sink` and `firstRefusal`.
- **Commands.** `doment-agent listen --port <n> [--bind <ipv4>]`: prints `listening <addr>:<port>`, stops on SIGINT or
  SIGTERM with a StreamEnd of reason `stopped` within 1 s; exit 0, 1 on a bind failure, 2 on bad usage, 3 on a state
  error (M2). `doment connect <ipv4>:<port> --frames <n> [--fps <n>] [--size <w>x<h>] [--timeout <s>]`, with 1 to
  432,000 frames: exit 2 usage, 9 a state error (M2), 6 a decoder or presenter that did not start or was lost for
  good (Measurement harness), 4 no answer, 7 an untrusted host (M2), 8 refused (M2), 5 StreamBusy, 3 no StreamEnd, 1
  a corrupt frame, 0 otherwise, checked in that order. The Measurement harness section lists the options both
  commands gained; M2 adds `--state-dir` to both and `--host` to `connect` (Device identity, pairing and encrypted
  sessions, "Commands"), and the transport and bitrate options of `connect` (Media transport, "Commands and release
  builds").
- **`tools/simulation.sh build`** builds both executables in Debug with `DomentSimulation=true` into
  `artifacts/simulation/bin` and prints that absolute path as its only standard output line (exit 0, 1 build
  failed, 2 usage).
- **End-to-end tests.** `tests/Doment.EndToEnd.Tests` (linux) builds the simulation executables once per run and puts
  them first on `PATH`; its process tests run agent and client on loopback, and its bench tests run them through the
  network test bench's clean and impaired (NAT, delay, jitter, 5 % loss) scenarios. Since M2 each process test class
  pairs a template agent and client state directory once and copies them per test, and every process test, bench
  node and harness node passes a `--state-dir` of its own.
  `tests/build/walking-skeleton.acceptance.sh` checks the release builds' commands (the usage line for `--yes`, a
  `listen` that runs until SIGINT, `devices`, `hosts` and the failures of `connect` and `pair` with nothing paired)
  and the simulation build from outside the checkout.
- **Test time.** With the Measurement harness's tests (its A20, limits 420 s and, after amendment A12, 240 s),
  `bash build/check.sh test` took 296 s and 277 s with three test modules at a time, and
  `dotnet test --project tests/Doment.EndToEnd.Tests -c Release` alone 207 s (2026-11-29, load average 3 to 10 on a
  shared host): A20 is met. One module at a time had taken 561 s and 772 s. The walking skeleton's figures were 337 s
  and 55 s (2026-11-28). `build/check.sh`'s test step stops at 1500 s, 1.5 times the longest one-module test step
  on CI, 961 s (run 46606782489). The runs are in
  `docs/dforge/test-simplifier/2026-11-29.md` and the plan's `## Measurements` section in
  `docs/dforge/plans/2026-11-28-measurement-harness.md`.

## Measurement harness

The M1 "Measurement harness" epic (`docs/dforge/specs/2026-11-28-measurement-harness-design.md`) times every frame of
the walking skeleton's stream from capture to presentation and writes the result as a report. Like the walking
skeleton, it runs in release builds since Media transport.

- **Seams.** The media worker encodes through `IVideoEncoder` and the client decodes through `IVideoDecoder` and
  presents through `IFramePresenter` (Platform seams). The commands build the fault-free implementations of
  `Doment.Core.TestStream` (`ReferenceEncoder`, `TestDecoder`, `TestPresenter`), which take a configured processing
  time; the presenter shows frames on a refresh grid anchored at frame `fps / 2`. The simulated implementations in
  `Doment.Simulation` wrap them and report faults through `CodecFaults`, which release builds therefore do not
  have. A lost decoder or presenter is recreated from its factory; after three losses in a row,
  or a recreated instance whose `Start` is not `Ok`, that seam stops for good and the client exits 6, as it does when
  either fails to start (before any datagram is sent).
- **Timeline** (`Doment.Core.Timing.FrameTimeline`). Six instants per frame: capture (`CapturedFrame.Timestamp`),
  encoded (after `Encode` returns), sent (after the frame's last data shard is handed to the socket, before its
  parity shards), received (the packet that completes the frame, which with parity need not be its last),
  decoded (after `Decode` returns) and presented (the first refresh that showed it). Five stages, each named by the
  instant it ends at (`encode`, `send`, `receive`, `decode`, `present`), sum to `endToEnd`, capture to presented.
  Instants are nanoseconds (`Nanoseconds.FromTicks`, exact in `Int128`). Percentiles are nearest-rank over the exact
  values.
- **Wire** (the media format; Media transport, "Wire format"). Timing (inner type 44: frame number, an outcome and
  the three host instants), one per captured frame: after the last packet of a frame that was sent, or alone with
  outcome 1 to 3 for a frame skipped for congestion, dropped by the ring or failed in the encoder; Probe (45) every
  200 ms from the client; ProbeReply (46) from the host for each Probe. Any opened datagram from the client counts
  as liveness for `client-lost`.
- **Clock offset** (`ClockOffsetEstimator`, client receive thread). Each answered probe gives an offset sample and a
  round trip; the estimate in force is the lowest-round-trip sample sent in the last 2 seconds, with half that round
  trip as its bound, evaluated at each frame completion; with an empty window the last estimate stays. Host instants
  move onto the client's clock with the estimate in force when the frame completed; frames completed before the first
  estimate use the first one.
- **Delivery** (spec section 8, and section 10 of the Media transport spec). Captured is StreamEnd's frames sent plus
  ring drops plus encode failures plus congestion skips; a shown frame is on time when shown no later than the first
  refresh at or after capture plus the deadline (`--deadline-ms`, default 33), late after it, untimed with no Timing
  or no estimate. Dropped frames fall in exactly one of seven classes: `ringDrops`, `encodeFailed`,
  `congestionSkips`, `lostInNetwork`, `referenceLost`, `decodeFailed` and `replaced`. `fecRecoveredFrames` counts
  shown frames that needed at least one parity shard; duplicated refreshes are counted from the first shown frame to
  the last.
- **Report** (`HarnessReport.Write`, one `Utf8JsonWriter` object, schema `doment-harness-report/1`): the session
  fields, `clock` (`offsetNs`, `boundNs`, `maxBoundNs`, probe counts, minimum round trip), `stages` (count, p50, p99,
  min, max each), `delivery`, the six top-level fields Media transport added (`transport`, `keyFrames`,
  `recoveryFrames`, `fecRecoveredFrames`, `referenceLost`, `congestionSkips`), Media sources' `sink` (`verified`,
  `corrupt`, `orderBroken`, `timingBroken`, `captureMismatch`) and `firstRefusal`, and the stage `encodedToReceived`
  (count, p50, p99 over every verified frame whose Timing arrived, with a clock estimate, shown or replaced), and with
  `--report-frames` one record per frame with its instants, applied offset and class; a reference-lost frame's record
  still reads `lostInNetwork`. It is written on every exit but 2, to `<path>.tmp` and then renamed, so `<path>` is
  absent or complete. Two readings changed with Media transport. `delivery.skipped` no longer holds congestion skips: a
  consumer that read it as requested less sent-or-dropped adds `congestionSkips`. The JSON summary's `incomplete` and
  the report's `lostInNetwork` are different counts: `incomplete` is the frames the client's transport declared
  lost, and `lostInNetwork` is frames sent less frames decoded less `referenceLost`, so they differ for a frame that
  got no packet, for frames drained unsent when the host stops, and for a complete frame that left the 64-frame
  window untaken.
- **Options.** `doment-agent listen` gains `--encode-ms <0-100>`. `doment connect` gains `--duration <1-3600>` (with
  `--frames` a usage error), `--refresh <10-360>` (default the frames per second), `--deadline-ms <1-1000>`,
  `--decode-ms <0-8>`, `--report <path>` and `--report-frames`; on exit 6 it prints the failure (`decoder <status>` or
  `presenter <status>`) on standard error. The two processing-time options stay in release builds.
- **Hot path.** Over UDP the worker, sender, both receive threads, the client's main thread and its present thread
  allocate nothing at steady state, each measured by the thread itself (`SteadyAllocatedBytes`).
- **Bench and runner.** A bench node's `clockOffsetSeconds` gives the client a known clock offset (Network test
  bench). `bash tools/harness.sh run <scenario> --out <dir>`, from any directory, builds the simulation executables,
  runs `tools/harness/<scenario>.json` (or a scenario path) on the bench, and prints the absolute path of the client's
  `report.json`; exit 0 when the bench exited 0 and the report holds the schema, 1 otherwise, 2 on bad usage or an
  unknown scenario. The shipped scenarios are `clean` (10 s at 60 frames per second, 64x64, refresh 60), `offset`
  (`clean` with the client 1,000 s ahead, 5 s), `impaired` (300 frames with 5% loss and 20 ± 10 ms on both nodes'
  `up` queues) and `smoke` (120 frames at the default transport and bitrates, run by no test). The first three pass
  `--bitrate 8000 --max-bitrate 8000`, which keeps the bench load what M1 measured (64 × 64 × 4 bytes at 60 frames
  per second is 7,680 kbit/s). `tests/Doment.EndToEnd.Tests` loads `clean` and `offset`,
  `tests/build/measurement-harness.acceptance.sh` runs the runner, and `tests/build/media-transport.acceptance.sh`
  runs `clean` and `impaired`.

## Device identity, pairing and encrypted sessions

The M2 epic of that name (`docs/dforge/specs/2026-12-03-device-identity-sessions-design.md`) gives every device a
P-256 identity, pairs two devices once by comparing a 6-digit code, runs every walking-skeleton session over a
mutually authenticated handshake with sealed datagrams, and authorises every channel in one policy decision point.
Its commands run in release builds since Media transport, `--yes` excepted.

- **Identity and key storage** (R14). `IDeviceKeyStore` and `IDeviceKey` (Platform seams) never return or write
  private key material; `Open` and `Sign` return a status, and every status but `Ok` carries the path and the cause.
  A device id is SHA-256 of the SubjectPublicKeyInfo in RFC 4648 base32 (52 characters); its display form is the
  first 16 in groups of four. `KeyFileStore` keeps `device-key.pem` (PKCS#8, mode 0600, written to a temporary file
  and moved into place) in a 0700 state directory, refuses (`Exposed`) a directory or key with any group or other
  permission bit and never replaces a corrupt or exposed key; secrets live in arrays that are cleared, never in a
  `string`. The key file holds only the key block and white space; anything else is `Corrupt`. The state directory is
  `--state-dir`, else `$XDG_DATA_HOME/doment/agent` or `.../client`, with `$HOME/.local/share` when `XDG_DATA_HOME` is
  unset or relative, the latter with a line on standard error; agent and client have separate identities.
- **Pairing** (R15, types 30 to 36). Numeric comparison with a commitment: the host commits to its nonce before it
  sees the client's, so a man in the middle matches the two codes with probability 10^-6 per attempt. Ephemeral P-256
  key agreement, signatures over the transcript sealed under pairing keys, every host reply cached and resent for a
  repeated request. The host answers only while `doment-agent pair` holds a pairing window open (`--timeout` 10 to
  600 s), bound to the first valid PairHello; both users have 60 s after the code is shown. An invalid PairHello (the
  host's own key, or a key off the curve) gets PairRefused 4 and leaves the window open; an unbound window checks at
  most 64 PairHellos a second and drops the rest.
- **Handshake** (R16, types 20 to 26). SIGMA-I: ClientHello (padded to 1,200 bytes, suite list, ephemeral key,
  optional Retry token), HostHello (connection id, chosen suite, ephemeral key; sealed host identity and signature),
  ClientFinish (sealed client identity and signature). Suite 1 is the only suite (P-256, ECDSA with SHA-256,
  HKDF-SHA256, AES-256-GCM). The client pins one paired-hosts entry per connection (`--host`, else the entry recorded
  at the destination address) and exits 7 on any other key; the host admits a client through the policy decision
  point's `Control` check, else HandshakeRefused. A pending handshake becomes at most one connection. Limits: 64
  pending, 4 per source address (the address with its port), 64 new per second, 64 live connections; with 16 or
  more pending, a ClientHello without a valid token gets an HMAC `Retry` token and no key work.
- **Record layer** (R16, type 23). A sealed datagram is the 16-byte header (connection id, packet number) as
  associated data, then the AES-256-GCM ciphertext of one inner message (a media-format message of types 42 to 49,
  `Closed` or `Denied`) and its tag: at most 1,200 bytes in all since Media transport (`SecureLimits.MaxDatagram`;
  1,232 before it), so a plaintext is at most 1,168. Each direction moves to the next epoch secret every 4,194,304
  packets;
  a 1,024-packet replay window; failed opens, replays, other addresses, unknown connections and clear datagrams are
  dropped and counted. Steady-state sealing and opening allocate nothing (A19).
- **Paired lists and revocation** (R17). `paired-devices.json` (agent) and `paired-hosts.json` (client, with the
  address the host was paired at), schema `doment-paired/1`, mode 0600, replaced atomically under `agent.lock` or
  `client.lock`; the agent fsyncs the directory after each rename. A list that does not parse stops the command; it
  is never treated as empty. `doment-agent devices revoke` ends the device's connections with `Closed` and end
  `revoked` within 5 s through the control socket, or edits the file under the lock when no agent runs.
- **Policy decision point** (R18). `PolicyDecisionPoint.Authorize(DeviceId, Channel)` is the host's only
  authorisation; its capability source allows every channel to a paired device until M12. `MessageRouter.EntryPoints`
  maps each inner message type a client sends to its channel, and `RecordEntryPoints` each control record kind it
  sends (`StreamRequest` to `Video`; every other type and `Bye` to `Control`; Media transport, "Message router"). The
  endpoint dispatches only through them; a test fails until a new message type or record kind is in a table.
- **Control socket**: Process model.
- **Commands.** `doment-agent listen` gains `--state-dir` and `--name`, prints `device <display id> <name>` and per
  connection and handshake lines, and exits 3 on a state error; `doment-agent pair [--timeout] [--yes]`,
  `doment-agent devices [revoke <id>]`, `doment pair <ipv4>:<port> [--name] [--yes]`, `doment hosts [remove <id>]`,
  and `doment connect` with `--host <id>` and exits 9 (state, before anything is sent), 7 (untrusted host) and 8
  (refused). Since Media transport a release build runs every one of them; `--yes` alone stays simulation-only, and a
  release build answers it with its usage line, which omits `[--yes]`, and exit 2.
- **Build rule.** DOMENT034 keeps `Doment.Protocol` free of pointer-arithmetic library calls that need no `unsafe`
  keyword (Build properties, diagnostics table). Compiler-generated references count: a `List<T>` collection
  expression emits `CollectionsMarshal`, and a span collection expression or a `params ReadOnlySpan` call with
  non-constant elements emits `Unsafe` and `MemoryMarshal`; such code there is written with an array or a loop.

## Media transport

The M2 "Media transport" epic (`docs/dforge/specs/2026-12-06-media-transport-design.md`) replaces wire format 0 with
a first-party media format inside the sealed envelope (R19 to R24): paced packets, Reed-Solomon error correction, a
reference-frame recovery loop, delay-based congestion control with a fixed-bitrate mode, a reliable ordered control
stream, a TCP fallback and DSCP marking. It also makes the test stream release code, so release builds of both
executables stream it. Sections 2 to 12 of the spec hold every constant, field width and rejection identifier; this
section records the shape.

- **Wire format** (version 1; `Doment.Protocol.Media`, safe code). A datagram is at most 1,200 bytes in all, so a
  sealed plaintext is at most 1,168 (16-byte header, 16-byte tag). Inner messages keep the 4-byte header (`D`, `M`,
  1, type) of Closed (40) and Denied (41). The media types are Control (42, sent by both sides); Media (43), Timing
  (44) and ProbeReply (46) from the host; Probe (45), Feedback (47), Recover (48) and Keepalive (49) from the
  client; all big-endian. A Media message is a 24-byte header and one shard of at most 1,144 bytes. The sealed packet
  number is the transport sequence number that Feedback reports, so no second counter is sent. `MediaParser` never
  throws: it returns one of the rejection identifiers of spec section 12, which host and client count, and the
  receiver also drops and counts `media-inconsistent` and `media-stale` packets. A stream is 1 to 432,000 frames (60
  minutes at 120 frames per second).
- **Control stream** (R23; `ControlStream`). One reliable ordered stream per connection inside Control datagrams: a
  sequence number and a cumulative acknowledgement, at most 64 datagrams unacknowledged, a resend after max(2 × the
  smoothed round trip, 50 ms) doubling to 1 s, and end reason `control-timeout` after 10 s unacknowledged. Its
  records are StreamRequest and Bye from the client and StreamAccept, StreamBusy and StreamEnd from the host; they
  replace version 0's repeated Hello and End sends.
- **Frames and error correction** (R20; `Packetiser`, `FrameAssembler`,
  `Doment.Core.Transport.ErrorCorrection.ReedSolomon`). A frame is cut into data shards in blocks of at most 200,
  and each block gets parity shards from a systematic Reed-Solomon code over GF(2^8) with a Cauchy matrix: any k of a
  block's k + m shards rebuild it. The parity share follows the loss that Feedback reports, from 10% to 50%, and is
  zero over TCP. The codec may use vector intrinsics because it sees only authenticated plaintext (Process model,
  "Parsing before authentication is safe code"), and it allocates nothing after construction.
- **Recovery** (R20; `RecoveryTracker` on the client, `RecoveryResponder` on the host). Every frame is a key, delta
  or recovery frame and names its reference. The client keeps state for the newest 64 frames and 8 frame buffers,
  presents a frame as soon as it is complete and decodable (there is no jitter buffer), and sends Recover when a
  frame is lost or its reference is. The host answers each loss once: with a recovery frame referencing a frame the
  client decoded when that frame is among the encoder's 16 newest, else with a key frame, at most one per 500 ms.
- **Pacing and skipping** (R19, R22; `Doment.Core.Transport.Pacing`: `Pacer`, `SkipTest`). The session's sender
  thread paces every Media packet at 1.5 × the send target and waits on the precise clock, never spinning. When the
  send backlog passes one frame interval at the send target, the host asks the encoder to skip frames instead of
  queueing them; a skipped frame travels as a Timing with outcome 1 and is counted `congestionSkips`.
- **Congestion control** (R21; `Doment.Core.Transport.Congestion.CongestionController`). A state machine stepped by
  Feedback and the clock: a delay-trend detector in the manner of WebRTC's GCC, a loss cap, and halving while
  Feedback is silent, between 500 kbit/s and the client's `--max-bitrate`. Every rate counts sealed datagram bytes,
  without IP, UDP or TCP headers. In fixed mode (`--fixed-bitrate`) the encoder target stays at the fixed bitrate
  and the controller only estimates what the path carries. `listen` prints `rate <kbps> reason
  overuse|underuse|loss|increase` when the target moves by more than 10%, at most once a second.
- **Cores and shells.** `HostTransport` and `ClientTransport` compose the cores above. Every core is
  single-threaded, reads no clock (each call takes `now` in the caller's clock ticks), starts no thread and allocates
  nothing per frame. `HostSession` and the client's `MediaClient` are thread shells over them: a shell calls a core
  from one thread, or holds one lock around every call to it. `TransportScenario` (`tests/Doment.Core.Tests`) steps
  both cores over two `LinkModel`s in virtual time, so the loss, recovery and congestion runs take seconds and repeat
  exactly for a seed.
- **TCP fallback** (R23). `TcpStreamListener` and `TcpStreamConnection` carry the same sealed datagrams, handshake
  included, each behind a 2-byte length prefix parsed by `LengthPrefixFramer` in `Doment.Protocol`, because it reads
  bytes of an unauthenticated peer; a prefix of 0 or above 1,200 closes the connection. One TCP connection carries
  one session. The host sends no Retry over TCP, and TCP connections without a completed handshake have limits of
  their own (64 in all, 4 per source address, 5 s). `connect --transport auto`, the default, starts over UDP, also
  opens TCP when no HostHello arrived within 500 ms, and keeps the handshake that completes first, UDP when both
  did. Over TCP there is no parity, the host skips frames on the occupancy of its user-space send buffer
  (`IStreamConnection.QueuedBytes`, bounded by `StreamTransport.StreamBufferBytes` of the grant), and Control,
  ProbeReply and Closed use room reserved for them, so they are never skipped. Three rules of the TCP path are in the
  code and, confirmed by the owner on 2026-12-09, in spec section 8. The occupancy the skip rule compares includes the
  frame just leased. The drain rate is measured over report periods in which the buffer was non-empty at both ends; a
  period in which it emptied is left out. A requested skip is also an overuse signal: `HostTransport.OnLease` calls
  `CongestionController.OnSendBufferSkip`, which lowers the send target to 0.85 × that measured drain rate when the
  target is above it. After a capacity rise the measured rate is stale for up to a second of non-empty time, so a skip
  and a cut the path does not need can follow.
- **Seams** (R24; Platform seams). `listen` runs on `PreciseClock` and passes `LinuxThreadScheduling` to the
  endpoint: the sender thread asks for `SCHED_FIFO` priority 10, and `listen` prints `media priority
  raised|not-permitted` once per process, at its first session. Both commands mark their sockets DSCP 34 (AF41) and
  print `dscp 34`, or `dscp off <status>` naming the first status that is not `Marked`; they continue either way.
- **Message router** (R18). `MessageRouter.EntryPoints` maps the inner types a client sends (Control, Feedback,
  Recover, Probe, Keepalive) to the `Control` channel, and `HostSent` lists Media, Timing and ProbeReply;
  `RecordEntryPoints` maps StreamRequest to `Video` and Bye to `Control`, and `HostSentRecords` lists StreamAccept,
  StreamBusy and StreamEnd. A Control datagram is authorised before any record is read, then each record on its own
  channel; a denied record is still acknowledged and is answered with Denied. A test walks every inner type and
  record kind and requires each in exactly one list, naming type 42 as the one type both sides send.
- **Test stream** (`Doment.Core.TestStream`, release code; extended by Media sources,
  `docs/dforge/specs/2026-12-09-media-sources-design.md`). `ReferenceEncoder` writes each frame as a 24-byte
  big-endian header (magic `DR`, frame, reference, kind, total size, format version 1, capture instant in ns) and
  SplitMix64 content seeded by those fields, so `VerifyingSink` checks every byte. Frame sizes come from an
  `IFrameSizes` given the kind and the budget (target kbit/s × 125 ÷ fps): `ConstantSizes` (delta at the budget, key
  at four times it), `ContentModel` (a seeded state machine over fitted size quantiles, `ContentModels.Desktop` and
  `ContentModels.Game`) or `TraceReplay` (a trace read once by `TraceReader`, scaled to the budget); the encoder
  clamps every size to [24, 4 × max(24, budget)]. `VerifyingSink` (`SinkChecks.All` or `Integrity`) returns a
  `FrameVerdict` from `IFrameSink.Frame` and counts integrity, order (reference rule) and timing (capture grid)
  refusals. `MediaLimits.MaxSide` is 7,680. Width and height are capture metadata only. `TestScreen`,
  `TestCapture`, `TestDecoder`, `TestPresenter` and `TestVideoFamily` are the fault-free capture, decode and
  presentation the commands build, and the `Simulated*` classes of `Doment.Simulation` wrap them to inject faults.
  The encoder's request shape (`IRequestEncoder`, `EncoderRequest`, `EncoderRequests` in `Doment.Core.Seams`) is
  provisional until Encoder control logic.
- **Commands and release builds.** Release builds of `doment-agent listen`, `pair` and `devices` and of `doment
  connect`, `pair` and `hosts` run as simulation builds do, over real UDP and TCP sockets; only `--yes` is
  simulation-only, and a release build answers it with its usage line and exit 2. `connect` gains `--transport
  auto|udp|tcp`, `--bitrate <kbps>` (default 20,000), `--max-bitrate <kbps>` (default 100,000) and `--fixed-bitrate
  <kbps>` (exclusive with the two before), each from 500 to 100,000, and prints `session <connection id, 8 hex
  digits> transport udp|tcp` and its `dscp` line on standard error. `listen` opens a TCP listener on its UDP port
  number and exits 1 with `bind tcp <address>:<port> failed: …` when it cannot; with `--port 0` it tries up to 16
  ports. Media sources adds `listen --content reference|desktop|game` (default `reference`), `--trace <path>`
  (exclusive with `--content`) and `--seed <n>` (u64, default 1); `listen` prints `content reference`, `content
  <desktop|game> seed <n>` or `content trace <label> frames <n>` once, builds one sizes source per session, and
  exits 2 with `trace <path>[ line <n>]: <reason>` on a rejected trace. The traces and the ffmpeg tools that make them
  are under `tools/media-traces/`; the exit-criterion scenarios are `tools/harness/{desktop,game}-1440p120-loss{0,1,5}.json`.
- **Tests.** New behaviour is tested in-process: the cores and `TransportScenario` in `tests/Doment.Core.Tests`, the
  endpoint and the client session over `SimulatedDatagramNetwork` and `SimulatedStreamNetwork` in
  `tests/Doment.Host.Tests` and `tests/Doment.Client.Tests`. The epic adds no test class to
  `tests/Doment.EndToEnd.Tests`. Release-build process checks are in `tests/build/media-transport.acceptance.sh`, the
  ninth script of `build/ci.sh acceptance`: release `listen` and `connect` over UDP and TCP, their `dscp` and `media
  priority` lines, and the `clean` and `impaired` harness scenarios. The `PreciseClock` wait bound is on
  `build/timing-tests.txt`. Two of the script's bounds are below the spec's, each with a row in
  `docs/dforge/registers/2026-12-06-media-transport.md`: `clean` is held to 591 of 600 frames shown and on time (row
  10), and `impaired` to 241 of 300 frames shown against the spec's 285 (row 11; the cause of the frames lost to a
  lost reference is not diagnosed).

## CI

### The workflow

`.github/workflows/ci.yml`, workflow `CI`, has one job, `build`, with a matrix of three entries, `check`,
`acceptance-repo` and `acceptance-fixtures` (`fail-fast: false`), which run as three jobs by those names.

- **Triggers:** a push of any branch (no tags), a pull request into master, and `workflow_dispatch`; never
  `pull_request_target`, `workflow_run`, `issue_comment`, `merge_group` or `schedule`.
- **Scope:** the run step sets `DOMENT_CI_SCOPE` to `full` for a push to master, a pull request and
  `workflow_dispatch`, and to `quick` for any other push. A quick run leaves out the two repository-build suites and
  the fixture scripts, printing a `::notice::` for each, so a branch push runs the check job and six suites.
- **Token:** `permissions: contents: read`, nothing else.
- **Concurrency:** a newer push to the same branch cancels that branch's run in progress; every master run has a group
  of its own, so no master run is cancelled.
- **Timeouts:** 65 minutes for `check`, 105 for `acceptance-repo` and 60 for `acceptance-fixtures`, each about twice
  its longest duration in three consecutive green full runs (32 min 42 s, 51 min 26 s and 28 min 49 s; runs
  46857360177, 46868814080 and 46878259096, 2026-12-02), all of them on ghr; the acceptance jobs have not been measured
  on GitHub's machines yet. A job waiting for a runner does not use its timeout.
- **Host load:** a run puts one job, `check`, on the pool, and each host of it runs at most two doment jobs at once
  (ghr's `max` for the repository, set on the host). `primary` has 8 CPUs and the secondary 6, and with four 3-CPU jobs
  at once on `primary` a different test with a real-time bound failed in each run (bench register row 36).
- **Steps:** check out doment (`fetch-depth: 0`, `lfs: false`, `persist-credentials: false`); read the pin with bash
  alone, check that it is one 40-character hash and that `ssh` is present; check out the framework at the pin into
  `external/darkraise-framework` with the deploy key (same flags, plus `GIT_LFS_SKIP_SMUDGE=1`), with an annotation
  naming the pin when that fails; on a GitHub-hosted runner only, its preparation (Runners); `build/ci.sh verify`;
  `actions/setup-dotnet` from `global.json` into `$RUNNER_TEMP/dotnet`; `dotnet --version`; `dotnet tool restore`, under
  `flock` on `$HOME/.nuget/doment-tool-restore.lock`, because two jobs restoring the same tool into the shared package
  folder at once fail; then `build/ci.sh <entry>`. The `check` entry alone has a last step, `Timing-bound tests
  (reported, not gating)`: `build/ci.sh timing` with `continue-on-error: true` and a 20-minute limit, so its failure
  shows on the step and as a warning while the job stays green. It runs only when the `build/ci.sh verify` step
  succeeded: after a failed verify the deploy key may still be on disk, and no tree code runs then.
- **Invariants:** no step before the framework checkout runs a file from the checked-out tree, since such a file could
  write `GITHUB_ENV` and capture the key; every `uses:` is an `actions/*` action at a full commit SHA (the repository
  also requires SHA pinning); the job environment disables node reuse, the MSBuild server and the shared compiler, and
  no step runs `dotnet build-server shutdown`, which would stop other jobs' servers on the shared runner user
  (`build/check.sh` skips its own when `GITHUB_ACTIONS=true`).

### Fork controls

- **The job condition** runs a `pull_request` job only when the head repository is doment itself, so a fork's pull
  request that leaves the workflow alone shows as skipped. It does not stop a fork that edits the workflow.
- **ghr's job-started hook** ends the runner's worker for any job whose event comes from a fork. On a GitHub-hosted
  runner such a job reaches nothing of doment's: GitHub withholds the deploy key from a fork's `pull_request` run.
- **The repository's approval setting** requires the owner's approval before any external contributor's workflow
  runs (`fork-pr-contributor-approval`: `all_external_contributors`).

### Runners

The matrix names each entry's runner, so moving a job is one line. `check` runs on `[self-hosted, linux, x64]`, the
labels every ghr runner has, on the owner's hosts: it holds the tests with real-time bounds, and its timing step reports
on those hosts. No label of doment's own is used, because ghr would need it set for the repository, and it skips a job
whose labels it does not all have without a log line. ghr registers its runners for one repository each, so these labels
still reach only doment's.
`acceptance-repo` and `acceptance-fixtures` run on GitHub's `ubuntu-24.04`, which is free for a public repository. A
full `acceptance-repo` run repeats the whole build and test suite, so the code is tested on both kinds of runner.

ghr registers a runner only while a job is queued. Every ghr runner is the user `ghrunner` with one `HOME`, so its jobs
share `~/.nuget/packages`. A GitHub-hosted runner is a new virtual machine for each job, with 4 CPUs, no package cache
and 14 GB of disk guaranteed, so the free-space minimum of `build/ci.sh verify` is 10 GB there. The jobs need `clang`,
`zlib1g-dev`, `jq`, `file`, `procps`, `iproute2` (`ip`), `util-linux` (`flock`, `unshare`, `nsenter`, `setpriv`),
`openssh-client` and `ffmpeg` with libx264 (`ffmpeg`, `ffprobe`; build-and-test-only B4). On ghr they come from its
managed packages (a host-wide list, `ghr package install <name>`); on `ubuntu-24.04` the image has all but `zlib1g-dev`
and `ffmpeg`, which the step `Prepare a GitHub-hosted runner` installs with apt. `build/ci.sh verify` names any that is
missing and where to add it. The bench's tests also need `/dev/net/tun`, opened read-write.

### The secret

`DARKRAISE_FRAMEWORK_DEPLOY_KEY` holds the private half of the read-only deploy key `doment CI (read-only)` on
`darkraise/darkraise-framework`. Only the framework checkout step references it, and `build/ci.sh verify` checks that
the checkout left no `core.sshCommand` and no private key under `RUNNER_TEMP`.

### `build/ci.sh`

`build/ci.sh verify|check|timing|acceptance|acceptance-repo|acceptance-fixtures` holds everything after the key's
step, so each failure path is tested locally with stand-ins (`tests/build/ci-pushed-branches.acceptance.sh`).

Every mode exports `DOMENT_CHECK_TEST_MODULES=1` and `DOMENT_CHECK_TIMING_TESTS=skip`, so the check job and every
`build/check.sh` run inside the suites run test modules one at a time and leave out the tests of
`build/timing-tests.txt`. ghr gives each runner a 3-CPU quota, under which three modules at once push timing-bound
tests past their bounds; the listed tests miss their bounds on these runners even alone, whatever the quota (bench
register row 36), so they run only in the reported `timing` step. A local `build/check.sh` keeps three modules and
every test.

- `verify` checks that the deploy key is gone, that the framework checkout is clean and holds no LFS objects, that
  the runner has the packages above (`ip`, `unshare`, `nsenter` and `setpriv` among the tools it looks for), that it
  can open `/dev/net/tun` read-write (`DOMENT_CI_TUN` overrides the path for stand-ins), and that the workspace has at
  least 20 GB free; it prints every failure.
- `check` runs `build/check.sh`, then always `build/gate.sh`, and fails when either failed.
- `timing` prints the host's name, CPU count, runner `cpu.max`, clock source, governor and a timer sample, runs
  `DOMENT_CHECK_TIMING_TESTS=only build/check.sh test` with `DOMENT_CHECK_TIMEOUT=1020` (1020 s keeps a hung test
  inside the step's 20 minutes, with time left for the steal and pressure readings), prints the steal and CPU-pressure
  deltas and `ci: timing tests exit=<n>`, and on a failure prints a `::warning::` naming the host. The bounds stay as
  written until this data shows how to rethink them (decision 13 of
  `docs/dforge/specs/2026-12-01-ci-acceptance-speed-design.md`).
- `acceptance` runs ten scripts under `tests/build/`, each whatever the previous result:
  `repository-build.acceptance.sh`, `repository-build-nativeaot.acceptance.sh`, `run.sh`,
  `architecture-decisions.acceptance.sh`, `ci-pushed-branches.acceptance.sh`, `gates-declared.acceptance.sh`,
  `walking-skeleton.acceptance.sh`, `measurement-harness.acceptance.sh`, `media-transport.acceptance.sh` and
  `media-sources.acceptance.sh`.
- `acceptance-repo` runs that list without `run.sh` and `architecture-decisions.acceptance.sh` under `full`, and only
  its last six under `quick`; `acceptance-fixtures` runs `run.sh` then `architecture-decisions.acceptance.sh` under
  `full`, each under `timeout -k 30 2400`, and nothing under `quick`. Every acceptance mode prints
  `ci: scope=<full|quick>` first.
- The two repository-build suites read one recorded full `build/check.sh` run (`tests/build/lib/records.sh`) instead
  of calling `build/check.sh` on the tree themselves: `acceptance` and a full `acceptance-repo` export
  `ACCEPT_CHECK_LOG` in a temporary directory, and the first suite that needs the record makes it.

### `DOMENT_GATE_PIN_ON_MASTER`

The workflow sets `DOMENT_CI_PIN_ON_MASTER=1` for the `check` entry of a push to master or a pull request into master,
and `0` otherwise. `build/ci.sh check` passes it to the gate call alone as `DOMENT_GATE_PIN_ON_MASTER`, with
`DOMENT_GATE_NO_FETCH=1`, after printing `ci: gate DOMENT_GATE_PIN_ON_MASTER=<value>`: a pull request's checkout is a
detached merge commit, which the gate's own master-or-main rule never matches. Every `tests/build` runner unsets the
variable.

## Gates

`docs/dforge/gates.md` holds the gates every change passes, in run order, and
`tests/build/gates-declared.acceptance.sh` checks the file.

- Gates 1 to 4 always run: `build/check.sh build portable`, `test` and `aot`, each its own call, then `build/gate.sh`.
- Gate 5, `build/ci.sh acceptance`, runs the ten acceptance scripts of `build/ci.sh` when a change touches build
  files: any file other than C# source under `src/` or `tests/` (outside
  `tests/build/`) and Markdown under `docs/` other than the three files its `Applies` line names. It replaces the
  earlier rule that they are part of the tests gate, because they take about 58 minutes here (2026-11-28, with the
  walking skeleton's tests); on CI they are split over `acceptance-repo`, about 51 minutes, and `acceptance-fixtures`,
  about 29 (full runs 46857360177, 46868814080 and 46878259096, 2026-12-02).
- The latency and sharpness measures SM1 to SM4 are named in the file as applying from M7; they are not gates.

## Rules handed to later epics

A later epic is a part of the roadmap in `docs/dforge/work/2026-12-22-0328-doment-roadmap/design.md`.
Its plan reads its subsection here first.

### M7 measurement gates

- The first epic, in M7 or later, that runs SM1, SM2, SM3 or SM4 end to end on the owner's Windows machines adds it
  to `docs/dforge/gates.md` as a numbered gate, with the measure's thresholds from section 3 of the product spec as
  its `Green`, and removes it from the file's "Applies from M7" paragraph. This subsection stays until that paragraph
  names no measure.

### Clipboard and file transfer protocol

- The path suite (R80) gains a case where a local user plants a link in the destination folder.
- Name the process that writes under the user's identity, and decide the behaviour with no user signed in.

### Host terminal service

- Decide the Linux unit layout and service account, how a restarted service finds running terminal hosts, the
  version range and its out-of-range outcome, and apply the never-killed rule, all from Process model.
- Whatever is decided on R176, the service rejects malformed data from the terminal host and survives the terminal
  host being killed, hung and restarted.

### Host service and session agent (M7)

- The same fault cases for the session agent, and the ring full.
- A non-exportable CNG key behind `IDeviceKeyStore`, and the control endpoint as a named pipe whose access control
  admits SYSTEM and administrators only.

### Windows build and CI

- It tests `UdpDatagramSocket`'s `ConnectionReset` rule on Windows, where a UDP receive reports an earlier ICMP
  port-unreachable that way.
- The first project that references `Darkraise.Win32UI` adds the platform rows its restore output shows (its
  generator targets `netstandard2.0`, so more .NET packages than the three NativeAOT ones are expected).
- On Linux the gate still checks Windows-bound projects: it restores them with `EnableWindowsTargeting=true` passed
  as a global property and does not compile them. That the restore then succeeds on Linux is inference, verified in
  that epic.
- A Windows-bound project gets `DomentPlatform=windows` from the list in `build/Doment.Platform.targets`; a new one
  is added there.
- The Windows side leaves the `linux` projects (`DomentPlatform=linux`, the network test bench among them) out of its
  build and test runs.

### Desktop app (M8)

- Restore the framework's `DRUI020` editorconfig line when a project references `Darkraise.Win32UI.Generators`.
- Choose install locations or names so that `doment.exe` and `Doment.exe`, one file name on Windows, never share a
  directory.

### Local worker link (M2)

- It builds the rest of the worker-link contract behind `IMediaLink` (Worker link, "Built so far"), and carries the
  slot's capture and encoded ticks across processes.
- It carries `IMediaLink.Request` across processes, with the frame kind, reference and request number of every
  lease and the outcome of every captured frame that produced no lease (Media transport).

### Encoder control logic (M2), and a reshape of `Encode` or `Decode` (M2, M7)

- Encoder control logic completes `IVideoEncoder`: parameter sets, bitrate and partial-frame slots.
- It replaces Media transport's provisional `EncoderRequest` (with `IRequestEncoder`, `FrameDirective` and
  `EncoderRequests` in `Doment.Core.Seams`) with `IVideoEncoder`'s own request API (R28), keeping the merge rules
  the host relies on: the newest target bitrate wins, and a skip count, a recover-from frame and a key-frame
  request are each kept until a frame uses them.
- A reshape of `Encode` or `Decode` keeps the "output available" definitions of the `encoded` and `decoded` instants
  (Measurement harness, "Timeline") and rewrites the seam contract classes to match.
- Encoder control logic keeps `IFrameSizes` behind its encoder interface, so the content models and trace replay
  still drive the reference encoder, and re-bases `VerifyingSink`'s capture grid when a frame-rate request changes
  the rate mid-stream.

### Real bitstream replay and capture timing (M6, M7)

- M6 and M7 own replay of real bitstreams; Media sources replays frame sizes only.
- M7 owns variable capture timing and the trace format version that records it; trace format 1 assumes a fixed
  frame rate.

### Statistics and diagnostics (M2, R29)

- It exposes `FrameTimeline` live, during the session, rather than only in the report written at the end.
- It exposes Media transport's counters live as well: `keyFrames`, `recoveryFrames`, `fecRecoveredFrames`,
  `referenceLost`, `congestionSkips` and the send target. Today the frame counters are written only at the end, in
  the JSON summary and the report, and the send target only as `listen`'s `rate` lines.
- A diagnostic bundle (R30) never includes `device-key.pem` or a paired list's keys.

### The epic that adds a post-quantum suite

- The client lists every suite it supports in ClientHello, and never retries with fewer suites after an
  unauthenticated refusal.
- An ML-KEM-768 key share (1,184 bytes) and ciphertext (1,088 bytes) fit neither one-datagram handshake message, so
  that epic adds handshake fragmentation and limits the host's reply to a multiple of the bytes the client sent.

### WAN adaptation (M3)

- It retunes the congestion controller's starting constants (section 6 of the Media transport spec) against R40's
  WAN profiles and their latency bound; Media transport fixed them against its own acceptance runs on the link
  model, and they change only through a recorded ruling.

### Self-hosted server and Encrypted relay (M3)

- The relay routes on the connection id and never sees keys; pairing through the server keeps the code confirmation
  on a device that is already trusted (R33).

### Linux headless agent (M4)

- Once the service account is fixed, the key file store and the paired lists also check that the state directory and
  its files are owned by that account, through `Doment.Platform.Linux`.

### Permissions, consent and audit (M12)

- Capabilities are the policy decision point's input and the paired list's next schema version.

### Video bitstream parsers and Frame pacing logic (M6)

- They complete `IVideoDecoder` and `IFramePresenter`; R74's pacing modes build on the presenter's refresh events.

### Windows host and stream (M7)

- It measures SM1 to SM3 with the harness report, from real captures and swap-chain statistics.
- It adds the Windows side of Media transport's seams: packet marking through qWAVE (until then `SetTrafficClass`
  returns `Unsupported` on Windows, because the type-of-service option is accepted and read back there without
  marking packets, which is inference from Windows documentation), a precise `IMonotonicClock` and an
  `IMediaThreadScheduling` implementation, each run against its contract suite (Platform seams).

### Windows terminal host (M7) and Installers and update (M11)

- An update or a rollback replaces binaries without stopping a running terminal host. On Windows a running
  executable cannot be overwritten, so versions install side by side or the old file is renamed.

## Changing this record

This file is the living record. A later epic that changes a decision recorded here (a process, a project or its
references, a seam, the framework arrangement, the register or the gate) edits this file in the same change, and its
plan says so. The 2026-11-24 spec is not edited afterwards; it stays the record of why the first decisions were made.
