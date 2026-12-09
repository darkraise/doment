# Media transport — design

**Execution strategy:** sequential — inline execution
**Depth:** full — risk,new-subsystem

## Decisions

1. **Flow.** Asked: fast mode, fast mode for the session, or the full dforge flow. Answer: **"Full dforge flow
   (Recommended)"**.
2. **Test network.** Asked: where the link model that verifies R20-R22 lives — an in-process model, an extended
   `doment-bench`, or both. Answer: **"In-process model (Recommended)"**, offered as: a seeded link model (delay,
   jitter, rate, queue, Gilbert-Elliott bursts, scheduled capacity changes) on `ManualClock`, deterministic and run on
   CI; the bench keeps its static profiles and gets one smoke scenario over real sockets (section 11).
3. **Frame model.** Asked: how much of the encoded-video model this epic builds. Answer: **"Minimal reference model
   (Recommended)"**: a target frame size and a reference chain in the test-stream encoder, which obeys invalidation
   requests; the client marks frames undecodable when their reference is lost. R25 content models and R28's encoder
   interface stay with their epics (section 4).
4. **Release commands.** Asked: what a release `doment-agent listen` streams once the simulation-only restriction is
   lifted. Answer: **"Built-in test stream (Recommended)"**: the synthetic source and the reference-model encoder
   move into a release project and the restriction is lifted as `docs/architecture.md` says (section 10).
5. **TCP fallback.** Asked: how the client chooses TCP. Answer: **"Staggered race (Recommended)"**: UDP first, TCP
   also after 500 ms without a HostHello, first completed handshake wins, UDP wins a tie, `connect --transport
   auto|udp|tcp` (section 8).
6. **Approach.** Asked: Reed-Solomon error correction with host-side delay-based control, XOR parity with a
   client-side estimate, or the do-less baseline (retransmission and loss-based AIMD). Answer: **"RS FEC + host-side
   delay control (Recommended)"** (sections 3, 5 and 6). The do-less option contradicts R20's error correction and
   the product spec's delay-based control (product spec section 10, "Transport"); XOR parity recovers one loss per
   group, so burst loss would fall back to invalidation more often.
7. **Early CI** (decided in writing): `Early CI: none` — CI runs on the self-hosted `doment-linux` runner, the
   platform this host is; no platform is uncovered.

8. **Spec review** (2026-12-06). U1, how fast the bitrate follows a capacity increase: **"Keep growth, restate
   (Recommended)"** — section 6 stands; A13 and A32 require a rise within 1 s that never falls back for 10 s, and the
   plan measures the time to 80% of the new capacity; probing for spare capacity is WAN adaptation's. U2, burst loss:
   **"Floor at 93% (Recommended)"** (A9). A6, A7, A8, A12, A15, A22, A28 and A35 answered **"Right"**.

Finish: merge

Worktree: in-place

## 1. Scope

This epic delivers R19-R24 and the rules `docs/architecture.md` hands to it ("Rules handed to later epics", Media
transport; "Platform seams and build order"): a media format inside the sealed envelope that replaces wire format 0,
packet pacing, Reed-Solomon error correction, a reference-frame recovery loop, delay-based congestion control with a
fixed-bitrate mode, a reliable ordered control channel, a TCP fallback, DSCP marking, the precise-timer, thread
scheduling and packet-marking seams, and release builds of `listen`, `connect`, `pair`, `devices` and `hosts`.

Out of scope, each with its owner: realistic 1440p120 frame sizes and replay sources (Synthetic and recorded media
sources, R25-R26); the encoder interface's request API and parameter sets (Encoder control logic, R28); live
statistics (Statistics and diagnostics, R29); the cross-process worker link (Local worker link, R176); WAN profiles
and their latency bound (WAN adaptation, R40); relay and NAT traversal (M3); Windows DSCP through qWAVE and Windows
timers (M7); the "network interfaces" half of the packet-marking seam row (M5, R66).

## 2. Wire format

The sealed envelope of the device-identity epic is unchanged except for its size: a datagram is at most **1,200
bytes in all** (`SecureLimits.MaxDatagram` becomes 1,200; the ClientHello stays padded to exactly 1,200). A Sealed
datagram's plaintext is therefore at most 1,168 bytes (16-byte header, 16-byte tag). Wire format 0
(`Doment.Protocol.Skeleton`, `Fragmenter`, `Reassembler` and their tests) is deleted; a Sealed plaintext that is a
version-0 datagram is a parser rejection counted `version`. The types the namespace still provides move first to
`Doment.Protocol.Media`: `EndReason` (with `control-timeout` added), `BusyReason`, `StreamParameters` and the
rejection identifiers. The plan lists every acceptance file of a closed epic that it rewrites; a rewritten statement
keeps its identifier, and a register row whose statement tested version 0's wire is marked superseded by the statement
of this spec that replaces it.

Inner messages keep the 4-byte version-1 header (`D`, `M`, 1, type) used by Closed (40) and Denied (41). New inner
types, all big-endian, parsed in `Doment.Protocol.Media` under the `Doment.Protocol` rules (no unsafe, DOMENT034):

| Type | Name | Direction | Body |
|---|---|---|---|
| 42 | Control | both | sequence u32, cumulative ack u32, then zero or more records: kind u8, length u16, body (section 7) |
| 43 | Media | host → client | frame u32, block u8, blocks u8, shard u8, data shards k u8, parity shards m u8, flags u8 (bit 0 key, bit 1 recovery), reference u32, frame bytes u32, shard bytes u16, then the shard |
| 44 | Timing | host → client | frame u32, outcome u8 (0 sent, 1 skipped for congestion, 2 ring drop, 3 encode failed), capture ns i64, encoded ns i64, sent ns i64 |
| 45 | Probe | client → host | sequence u32, t1 i64 |
| 46 | ProbeReply | host → client | sequence u32, t1 i64, t2 i64, t3 i64 |
| 47 | Feedback | client → host | first packet number u64, count u16 (1-512), received bitmap (count bits, padded to a byte), base arrival ns i64, per received packet in packet-number order an arrival delta i16 in 64 µs units from the previous received packet (negative when reordered), newest decoded frame u32 (0xFFFFFFFF: none) |
| 48 | Recover | client → host | first undecodable frame u32, newest decoded frame u32 (0xFFFFFFFF: none), newest frame the client has declared lost or undecodable u32 |
| 49 | Keepalive | client → host | empty |

The Media message's header and fields take 24 bytes, leaving 1,144; a shard carries at most 1,144 bytes
(`MediaLimits.MaxShardBytes`). A key frame's reference field holds its own frame number. The host sends Timing
outcomes 1 to 3 from the outcomes `IMediaLink` reports for frames that produced no lease (section 4). A sent frame's
Timing carries as its sent instant the host's first look at the frame after its last data shard was handed out, before
any parity shard leaves. The sealed packet number is the transport sequence number: Feedback refers to it, so no
second counter is sent.

The client sends Feedback every 20 ms while packets arrive and at least every 100 ms while unreported packets exist;
with none it sends no Feedback, because count 0 is a rejection (section 12). When more than 512 packets are
unreported it sends several Feedbacks at once. One whose deltas would overflow i16 ends there and the next one
starts. A Feedback's range ends at the newest packet number below which every missing packet has been missing for the
loss timer of section 3. A packet that arrives after it was reported lost is counted on the client and not reported
again; otherwise independent jitter is reported as loss and raises p, the parity share and the loss cap of section 6
on a link that lost nothing.

Control datagrams are authorised per record (section 7). `MessageRouter.EntryPoints` maps Control (42), Feedback,
Recover, Probe and Keepalive to the Control channel; type 42 is authorised there before any record is read. Media,
Timing and ProbeReply join `HostSent`. `MessageRouter` gains `RecordEntryPoints` (StreamRequest on `Video`, Bye on
`Control`) and `HostSentRecords` (StreamAccept, StreamBusy, StreamEnd). The R18 test walks every inner type and every
record kind and requires each in exactly one list; type 42 is the one type both sides send, and the test names it as
such.

A run may request 1 to 432,000 frames (60 minutes at 120 frames per second), lifting version 0's 100,000-frame bound
(`StreamParameters.InBounds`, `FrameTimeline`).

## 3. Frames and error correction

A frame of F bytes is cut into n = ⌈F / 1,144⌉ data shards of S = ⌈F / n⌉ bytes (the last zero-padded; frame bytes
lets the receiver trim). The shards form ⌈n / 200⌉ blocks of near-equal size k ≤ 200. Each block gets
m = min(max(1, ⌈k × r⌉), 255 − k) parity shards, or none when error correction is off. Shards are sent interleaved
across blocks (block 0 shard 0, block 1 shard 0, …), data before parity within each round.

The code is systematic Reed-Solomon over GF(2^8) (polynomial 0x11D) with a Cauchy matrix: parity j of a block is
Σᵢ C[j][i] · dᵢ with C[j][i] = 1 / (x_j ⊕ y_i), x_j = k + j, y_i = i. Any k of a block's k + m shards rebuild its data
by inverting the k × k submatrix. It lives in `Doment.Core.Transport.ErrorCorrection`; it may use pointers and
vector intrinsics because it runs only on authenticated plaintext; it allocates nothing after construction (matrices
and scratch sized for 255 shards).

The parity share r is adaptive: r = clamp(3 × p + 0.05, 0.10, 0.50), p the fraction of the host's packets that
Feedback reported lost over the last second (before recovery). Over TCP, r = 0 (section 8).

**Receiving.** A block is complete when k of its shards arrived; missing data shards are rebuilt then. A frame is
complete when all its blocks are. A frame still incomplete when its loss timer runs out is lost. The loss timer
starts when the first Media packet or the Timing of any later frame arrives, so a loss followed by skipped frames is
still noticed, and lasts max(5 ms, 2 × the reordering depth). The reordering depth is the longest time, over the last
second, by which a packet arrived after a packet with a higher packet number; until one second of packets has arrived
the timer is 2 × the largest depth seen so far, at least 5 ms. A frame number that never arrives is not a loss by
itself: a frame the encoder skipped is referenced by nobody, and a lost encoded frame makes the frame referencing it
undecodable (section 4).

## 4. Reference model and recovery

**Test-stream encoder** (`Doment.Core.TestStream.ReferenceEncoder`, release code; section 10). Each frame has a
kind: key, delta (references the previous encoded frame) or recovery (references an older frame the client
confirmed). Sizes follow the target bitrate b and frame rate f: delta and recovery frames are b / (8 f) bytes, key
frames four times that. Content is a 16-byte frame header (magic, frame u32, reference u32, kind u8, size, padding)
followed by bytes derived from the frame number by SplitMix64, so the sink checks every byte.

**Encoder requests** (provisional; Encoder control logic replaces them with `IVideoEncoder`'s request API, R28). The
host hands the encoder requests through `IMediaLink.Request`. Their fields merge rather than replace: the target
bitrate (newest wins), a skip count, recover-from-frame g and key frame (each kept until a frame uses it). A new skip
count replaces the pending one rather than adding to it, and the encoder lowers it by one per frame it skips. A newer
recover-from frame replaces an older one. A pending key-frame request wins over a pending recover-from request and
clears it. The encoder reads the requests before each frame, and each lease reports the kind and reference the
encoder used; the host treats a loss as answered only when a lease shows the answer, and a key frame the encoder
produces in place of a recovery frame counts as the answer.

`IMediaLink` also reports, in frame order with the leases, one outcome per captured frame that produced no lease: its
frame number, capture ticks and reason (skipped, ring drop, encode failed); the host sends Timing outcome 1, 2 or 3
from these. Every lease and outcome carries the number of the newest request the encoder had read, which is the
acknowledgement tagged with a frame number that the worker-link contract requires (`docs/architecture.md:90`).

Ring slots are sized at session start for a key frame at the granted maximum bitrate and frame rate. The client
sizes its frame buffers the same way at StreamAccept and holds 8 of them, the ring's slot count; a packet of a new
frame that finds all 8 in use declares the oldest buffered frame lost.

**Recovery loop.** The client keeps per-frame state for the newest 64 frames. A complete frame is decodable when it
is a key frame or its reference was decoded. A complete frame whose reference is neither decoded nor declared lost is
held, not declared undecodable. It becomes undecodable, counted `referenceLost`, when its reference is declared lost
or undecodable, or when the loss timer of section 3, started at this frame's first packet, runs out with the
reference still incomplete or absent. This is not a jitter buffer: nothing that could be decoded waits. When a frame
is declared lost or undecodable, the client sends Recover (first undecodable frame L, newest decoded frame G, newest
frame declared lost or undecodable) at once and again every 20 ms until a decodable frame newer than L arrives. The
host answers each L once:

- G is one of the encoder's 16 newest frames → the next frame is a recovery frame referencing G;
- otherwise → the next frame is a key frame, at most one key frame per 500 ms; a request inside that window is
  answered with a key frame when the window ends, and is cancelled if Feedback or Recover reports a decoded frame at
  or past the loss first;
- the host ignores a Recover while its declared-lost field is below the frame number of the host's last answer, and
  also while the host has requested an answer that no lease has shown yet. It answers again, by the same two rules,
  only when that field is at or past its last answer and the newest-decoded field is still older than that answer,
  so a lost answer is answered again and an answer still arriving is not.

Feedback's newest-decoded field also tells the host which frames are safe references.

## 5. Pacing and dropping (R19, R22)

One sender thread per session (`HostSession`) paces every Media packet. The pacing rate is 1.5 × the send target
(section 6; media, parity and envelope); a packet may leave when the pacer's budget allows it, with the budget
refilled every 1 ms, so at most ⌈rate × 1 ms / 1,200 B⌉ + 1 packets leave in any 1 ms. The thread waits on the
precise-timer seam (section 9), never spins. The connection keeps one send history of every sealed packet, from
either host thread, with its send time and size; Feedback is matched against it.

**Skipping.** In both modes the skip test measures a send backlog against the send target itself, not against the
pacing rate: backlog = bytes admitted minus send target × elapsed time, never below zero. When a lease finds the
backlog above one frame interval at the send target, the host requests in the next `EncoderRequest` a skip of that
many whole frame intervals less one, and drops nothing it already encoded; frames the encoder skips are sent as
Timing outcome 1 and counted `congestionSkips`. The pacer only smooths. The most the host queues is the frame the
pacer is sending, eight leased frames waiting for it (`HostTransport.FrameSlots`), the frame in the encoder and the
ring.

The session's first frame is sent across its own frame interval (the pacer's rate for that one frame is what empties
it in one interval) and is left out of the skip test. Every later frame, key frames included, is paced at 1.5 × the
send target and counted, so a later key frame costs up to three skipped frames, which is the intended drop. The client
decodes and presents a frame as soon as it is complete and decodable; it has no jitter buffer, and a frame completed
after a newer frame was presented is counted `replaced`, as today.

## 6. Congestion control (R21)

`Doment.Core.Transport.Congestion` is a state machine stepped by Feedback and the clock; the starting constants
below are tuned only through a recorded ruling, the outcomes are fixed by the acceptance statements.

- **Delay.** Packets sent within 5 ms form a group. For consecutive groups, the delay variation is the change in
  arrival spacing minus the change in send spacing (clock offset cancels). Its accumulated, smoothed (α 0.9) value
  over the last 20 groups gives a least-squares trend; trend × min(groups, 60) × 4 above an adaptive threshold γ for
  10 ms is overuse, below −γ underuse (γ starts at 12.5 ms, moves toward |trend| with gain 0.039 below and 0.0087
  above, clamped to 6-600 ms), as WebRTC's GCC does.
- **Rate.** Overuse sets the target to 0.85 × the receive rate the last 500 ms of Feedback show; underuse holds;
  otherwise the target grows 8% per second, additive (one 1,200-byte packet per round trip + 100 ms) once within
  the range of the last decrease.
- **Loss.** With p over the last second (over the Feedback received so far until a second has passed): p > 0.10
  caps the target at target × (1 − 0.5 p); p < 0.02 lets the cap grow 5% per second; in between it holds. The send
  target is the lower of the delay and loss targets.
- **Silence.** The controller holds its target while no Feedback arrives, and halves it for each 500 ms in which
  packets were sent and no Feedback arrived, down to the floor.
- **Bounds.** From 500 kbit/s to the client's `--max-bitrate` (default 100,000 kbit/s), starting at `--bitrate`
  (default 20,000 kbit/s). `StreamParameters.InBounds` requires 500 ≤ bitrate ≤ max bitrate ≤ 100,000 kbit/s, and
  the same range for a fixed bitrate; out of bounds is a usage error in `connect` (exit 2) and StreamBusy 2 (out of
  range) from the host. With the existing 10 to 120 frames per second this keeps a key frame at or under 5 MB, inside
  `MediaLimits.MaxFrameBytes`.
- **Fixed mode** (`connect --fixed-bitrate <kbps>`): the controller always runs, but in fixed mode it never sets the
  encoder target, which stays at the fixed bitrate; its send target is the estimate of what the path carries, started
  and capped at the fixed total rate (the fixed bitrate with its parity and envelopes). Pacing, the skip test of
  section 5, error correction and recovery run as in adaptive mode.

Every rate in this spec and in the link model counts sealed datagram bytes, without IP and UDP headers. The encoder
target is the largest frame size whose data shards, parity shards and envelopes fit the send target divided by the
frame rate, computed with the packetiser's own arithmetic (section 3); a share such as 1 / (1 + r) is not used,
because below about ten shards one parity shard is more than the share r. `listen` prints `rate <kbps> reason
overuse|underuse|loss|increase` when the target moves by more than 10%, at most once per second.

## 7. Control channel (R23)

Control messages form one reliable ordered stream per connection. Each Control datagram carries a sequence number
(the first is 1; an ack-only datagram carries 0 and is not acknowledged) and the cumulative ack of the peer's stream.
At most 64 datagrams are unacknowledged at a time. Unacknowledged datagrams are resent after max(2 × smoothed round trip, 50 ms), doubling to 1 s; a datagram
unacknowledged for 10 s closes the session with end reason `control-timeout`. A receiver delivers records in order,
buffers up to 64 datagrams ahead, and acks within 20 ms. A record fits in one datagram (at most 1,140 bytes).

Records: StreamRequest (client: frames u32, fps u16, width u16, height u16, bitrate kbps u32, max bitrate kbps u32,
fixed u8), StreamAccept (host: the same fields as granted), StreamBusy (reason u8, as version 0's Busy; 2 for
parameters out of bounds, section 6), StreamEnd (host: frames sent, ring drops, encode failures, congestion skips, end
reason) and Bye (client). StreamRequest is authorised on the Video channel and Bye on Control (`RecordEntryPoints`,
section 2) by the existing policy decision point; a denied record is still acknowledged and consumed, and the host
answers it with Denied (41) naming the channel. Version 0's repeated Hello and End sends are gone.

**Liveness and ending.** Any opened datagram from the peer counts as liveness. The host's 3 s `client-lost` rule and
the client's 3 s stall rule stay. The client sends Keepalive (49) when it has sent nothing else for 500 ms. After
StreamEnd is acknowledged the host waits 2 s for Bye, then closes with `no-bye`. The client sends Bye once on the
reliable stream and exits when it is acknowledged or after 1 s.

## 8. TCP fallback (R23)

The host listens for TCP on the same port number as its UDP socket. Over TCP every sealed datagram — handshake
included, the ClientHello still padded to 1,200 — is prefixed with a u16 length. The length-prefix framer parses
bytes of an unauthenticated peer, so it lives in `Doment.Protocol` (`docs/architecture.md:70-75`). The host sends no
Retry (the TCP handshake already proves the address). Connections share the 64-connection limit; one TCP connection
carries one session. An accepted connection without a completed handshake counts in a limit of its own: 64 in all
and 4 per source address without its port, closed at accept when over; it is closed 5 s after accept if its
handshake has not completed. These do not use up UDP's 64 pending handshakes.

`connect --transport auto` (the default) sends the UDP ClientHello; if no HostHello arrives within 500 ms it also
opens TCP and sends a ClientHello of its own there, with a new random and ephemeral key, so the host holds two
independent pending handshakes. The first handshake to complete wins; the client checks every 10 ms, and when both
completed since its last check, UDP wins. The client closes the loser: a TCP socket is closed, and a UDP handshake
that already completed is ended with Closed (40) so the host frees the connection at once. `udp` and `tcp` use only
that transport. The client prints `transport udp|tcp` with its session line and in the JSON summary.

Over TCP, r = 0 and the same delay-based controller runs on Feedback (arrival-time growth shows the queue wherever it
sits). The kernel's buffer is kept small (`SO_SNDBUF` 64 KiB, and `TCP_NOTSENT_LOWAT` 16 KiB where the operating
system offers it). Every sealed record enters the connection's user-space send buffer whole, under one lock, whichever
host thread sealed it, so two threads cannot interleave bytes of two records. The buffer holds one key frame at the
granted maximum plus one frame interval at the maximum bitrate, with room reserved for Control, ProbeReply and Closed,
which are never skipped. The host skips frames (section 5) while the buffer holds more than one frame interval at the
rate measured over intervals when it was non-empty. The occupancy it compares includes the sealed bytes, with their
length prefixes, of the frame just leased; an empty buffer asks for no skip, however large that frame is. The drain
rate is measured over report periods in which the buffer was non-empty at both ends; a period in which it emptied is
left out. A skip the send buffer requests is also an overuse signal: it lowers the send target to 0.85 × the measured
drain rate, never below the 500 kbit/s floor, when the target is above it. Transports are behind `IStreamListener` and
`IStreamConnection` in `Doment.Core.Transport`. The host's receive thread blocks in one readiness wait over the UDP
socket, the listener and every connection (declared beside `IStreamListener`; the simulated networks implement it with
a shared signal); it does not poll each socket with a timeout.

## 9. Seams and DSCP (R24)

- **High-resolution timers** are an `IMonotonicClock` implementation whose `WaitUntil` neither spins nor sleeps in
  whole milliseconds: `PreciseClock` in `Doment.Platform.Linux` (`clock_nanosleep(CLOCK_MONOTONIC, TIMER_ABSTIME)`).
  It has `SystemClock`'s tick scale and epoch and replaces `SystemClock` everywhere in `doment-agent`, because the
  worker stamps ticks that the sender converts. A cancelled `WaitUntil` returns within 10 ms. Simulated:
  `ManualClock`.
- **Thread scheduling** (`IMediaThreadScheduling.Raise() → Raised | NotPermitted`). Linux: `sched_setscheduler`
  `SCHED_FIFO` priority 10 on the calling thread when permitted. The host sender thread calls it; `listen` prints
  `media priority raised|not-permitted` once per process, at its first session. Simulated: a `Doment.Simulation`
  implementation that returns a configured result.
- **Packet marking** on the sockets: `IDatagramSocket` and the TCP connection gain `TrafficClassStatus
  SetTrafficClass(int dscp)` (`Marked`, `Unsupported`, `Failed`). The UDP socket and TCP listener of `listen`, each
  TCP connection it accepts, and the socket of the transport `connect` uses are marked DSCP 34 (AF41) through the
  portable `SocketOptionName.TypeOfService` option and read back to confirm. `listen` prints one `dscp` line at start
  for its UDP socket and its listener together (`dscp 34` only when both are `Marked`, otherwise `dscp off
  <status>`); `connect` prints one for the socket of the transport it uses; both continue either way. Simulated: the
  sockets and connections of `SimulatedDatagramNetwork` and `SimulatedStreamNetwork` return a configured status. On
  Windows `SetTrafficClass` returns `Unsupported` without setting the option until M7 adds qWAVE: there the
  type-of-service option is accepted and read back without marking packets, so the read-back would print a false
  `dscp 34` (inference from Windows documentation, not verified on this host).

Each seam gets a row in the seam table of `docs/architecture.md` naming its simulated implementation in
`Doment.Simulation`, and one contract suite run against the simulated and the Linux implementation, as the seam rules
require (`docs/architecture.md:171`, seam rule 6).

## 10. Commands and release builds

`Doment.Core.TestStream` (portable, release) holds the synthetic source, the reference encoder, the matching decoder
and the verifying sink that the simulated implementations used, and also the capture source's screen, the
refresh-grid presenter and the video family that `connect` and `listen` construct today
(`src/Doment.Cli/ConnectCommand.cs:122-131`, `src/Doment.Agent/ListenCommand.cs:97-100`). `Doment.Simulation` keeps
only what tests inject, `CodecFaults` included, so release builds have no codec faults; the processing-time options
`listen --encode-ms` and `connect --decode-ms` stay in release builds. Width and height are capture metadata only:
the test stream's frame sizes come from the bitrate (section 4). Release builds of `doment-agent listen`, `pair`, `devices` and `doment connect`, `pair`, `hosts` work as simulation
builds do today, over real UDP and TCP sockets, streaming the test stream; `--yes` stays simulation-only (release:
usage, exit 2). The walking-skeleton A31 rows that expect exit 2 from release builds change to the new behaviour.

`connect` gains `--transport auto|udp|tcp`, `--bitrate <kbps>`, `--max-bitrate <kbps>`, `--fixed-bitrate <kbps>`
(exclusive with the two before), each within the bounds of section 6 (otherwise a usage error, exit 2), and
`--frames` up to 432,000. Its JSON summary and the harness report (`doment-harness-report/1`, fields added) gain
`transport`, `keyFrames`, `recoveryFrames`, `fecRecoveredFrames`, `referenceLost` and `congestionSkips`. Captured is
StreamEnd's frames sent plus ring drops plus encode failures plus congestion skips. A frame not shown falls in exactly
one of `ringDrops`, `encodeFailed`, `congestionSkips`, `lostInNetwork`, `referenceLost`, `decodeFailed` and
`replaced`. `fecRecoveredFrames` counts shown frames that needed at least one parity shard.

`tools/harness/clean.json` and `offset.json` pass `--bitrate 8000 --max-bitrate 8000`, so the load on the bench stays
what M1 measured (64 × 64 × 4 bytes at 60 frames per second is 7,680 kbit/s); at the new defaults the stream would
start at 20,000 kbit/s and climb past 40,000 within the 10 s run, through a user-space router.

## 11. Link model and tests

The link model is one class without threads or a clock of its own: a packet and its send time in, a delivery time or
a drop out. `TransportScenario` and `SimulatedDatagramNetwork` both use it. It takes a per-direction `LinkProfile`:
one-way delay, jitter (uniform, in one of two modes: order-preserving, where a packet is never delivered before the
one sent before it in the same direction, as at a real bottleneck; or independent, where each packet's delay is drawn
on its own, as the bench does; a statement that names jitter without a mode uses the independent mode), rate (kbit/s, 0 = unlimited), queue bytes (tail drop), random loss, Gilbert-Elliott
loss (p good→bad, p bad→good, loss in bad), and a schedule of profile changes at given times. Draws come from
SplitMix64 seeded per run; `SimulatedDatagramNetwork`'s receive waits use the injected clock. `SimulatedStreamNetwork` provides in-order TCP pipes with a rate, a modelled kernel send buffer and a capacity
schedule, and a rule that refuses all
UDP for the blocked-UDP case.

The transport cores (packetiser, error correction, pacer, congestion controller, receiver, recovery loop, control
stream) are single-threaded state machines; `TransportScenario` (in `Doment.Core.Tests`) steps host and client cores
over the link model in virtual time, so the R20-R22 runs take seconds and repeat exactly for a seed. Threads in
`HostSession` and `ClientSession` are thin shells over the cores. New behaviour is tested in-process; this epic adds
no test class to `Doment.EndToEnd.Tests` (its 240 s limit, A32 of the device-identity epic, is already deferred);
release-build process checks go in `tests/build/media-transport.acceptance.sh`, run by `build/ci.sh acceptance`.
`doment-bench` keeps its static profiles and gains one smoke scenario.

**Acceptance runs.** A statement that names no link uses the default link: 1 ms one way, no jitter, no rate limit, no
loss. Loss and jitter apply in both directions. A statement that names one bitrate and no capacity change runs with
`--bitrate` and `--max-bitrate` both at that value; otherwise the target climbs 8% per second on an unlimited link and
the run is not at the named bitrate. A share of frames presented is a share of the frames requested. A5 to A16, A24,
A31 to A33 and A35 run in `TransportScenario`, where A24's identical traces hold. A17, A18, A19, A21 and A29 run the
endpoint and the client session over the simulated networks and are not required to repeat packet for packet.

## 12. Errors and limits

Every parser returns a rejection, never throws; rejections are counted by identifier as the endpoint does today.

| Message | Rule | Rejection |
|---|---|---|
| any | a version-0 datagram in a Sealed plaintext (section 2) | `version` |
| Media | k = 0 | `media-k` |
| Media | k + m > 255 | `media-shards` |
| Media | shard ≥ k + m | `media-shard` |
| Media | blocks = 0, or block ≥ blocks | `media-block` |
| Media | shard bytes 0 or above 1,144 | `media-shard-bytes` |
| Media | shard bytes not matching the datagram | `media-length` |
| Media | frame bytes 0 or above `MediaLimits.MaxFrameBytes` (8 MiB) | `media-frame-bytes` |
| Media | frame bytes above blocks × 200 × shard bytes | `media-frame-bound` |
| Media | a reserved flag bit set | `media-flags` |
| Media | key and recovery both set | `media-kind` |
| Control | a record length that passes the end of the datagram | `control-record-length` |
| Control | an unknown record kind | `control-record-kind` |
| Control | a body of the wrong size for its kind | `control-record-size` |
| Control | sequence 0 with records | `control-sequence` |
| Feedback | count 0 or above 512 | `feedback-count` |
| Feedback | deltas that do not match the bitmap | `feedback-deltas` |
| Timing | outcome above 3 | `timing-outcome` |
| Timing, Recover, Probe, ProbeReply, Keepalive | a body of any other length than section 2 gives | `length` |

The receiver drops and counts a Media packet whose k, m, blocks, frame bytes, shard bytes, flags or reference differ
from the first packet of its frame (`media-inconsistent`), and a packet of a frame older than the 64-frame window
(`media-stale`). A TCP length prefix of 0 or above 1,200 closes the connection.

## 13. Architecture changes

`docs/architecture.md`: wire format section (version 0 retired, inner types 42-49, 1,200-byte datagram); module map
(`Doment.Protocol.Media`, `Doment.Core.Transport.ErrorCorrection`, `.Congestion`, `.Pacing`, `Doment.Core.TestStream`);
seam table rows (section 9); walking-skeleton commands paragraph (release builds); Rules handed to later epics:
Encoder control logic replaces `EncoderRequest`; Local worker link carries `IMediaLink.Request` across processes;
Statistics exposes the new counters live; WAN adaptation retunes section 6 against R40's profiles; M7 adds Windows
marking and timers. Also in `docs/architecture.md`: the socket rule of the Process model (`IStreamListener` and
`IStreamConnection` beside `IDatagramSocket`); the Module map rows of `Doment.Simulation` and
`Doment.Platform.Linux`; every sentence of the Walking skeleton, Measurement harness and Device identity sections that
becomes false (wire, session rules, "only in simulation builds", the 1,232-byte record, `EntryPoints`).

Outside it: `build/ci.sh`'s suite list gains `media-transport.acceptance.sh`, placed under `quick`
(`build/ci.sh:196-199`); the "eight scripts" of `docs/dforge/gates.md:60` and
`tests/build/gates-declared.acceptance.sh` count it; A22's test joins `build/timing-tests.txt`.

## Acceptance

A1. [test, high] Every datagram either side sends over UDP, handshake and pairing messages included, is at most 1,200 bytes, over a run that sends key frames at the largest test-stream frame size.
A2. [test, neg, high] A Sealed plaintext holding a wire-format-0 datagram is rejected and counted `version`; no message of `Doment.Protocol.Skeleton` remains in the code, and `EndReason` (with `control-timeout`), `BusyReason`, `StreamParameters` and the rejection identifiers are in `Doment.Protocol.Media`.
A3. [test, high] Every rule in section 12's table rejects its malformed input with its named rejection and never throws (one test case per message type and per condition, where a table row merges several), and the receiver drops and counts `media-inconsistent` and `media-stale` packets.
A4. [test, high] Reed-Solomon: for k from 1 to 200 and m from 1 to min(⌈k / 2⌉, 255 − k), any k of the k + m shards rebuild the block's data exactly (seeded random erasure sets, every k, at least 3 sets each).
A5. [test, high] Over the link model with no loss, the client's verifying sink receives every frame of a 120 fps, 20,000 kbit/s, 600-frame run byte for byte and in order.
A6. [test, confirmed] Pacing: in a run at 20,000 kbit/s and 120 fps, no 1 ms window holds more packets of one frame than ⌈1.5 × total rate × 1 ms / 1,200 B⌉ + 1, the session's opening frame excepted, and each delta frame's packets span at least half the frame interval.
A7. [test, confirmed] At 1% random loss (link model, 120 fps, 20,000 kbit/s, 60 s), at least 99% of frames are presented and no key frame follows the first.
A8. [test, confirmed] At 5% random loss under the same run, at least 95% of frames are presented and at most one key frame follows the first.
A9. [test, confirmed] Under Gilbert-Elliott burst loss (p good→bad 0.002, p bad→good 0.25, all lost in bad), at least 93% of frames are presented, every loss episode is answered by at most one recovery or key frame, and no key frame follows the first.
A10. [test, high] After a 50 ms outage the next decodable frame is a recovery frame referencing a frame the client had decoded; after a 200 ms outage (more than 16 frames at 120 fps) it is one key frame.
A11. [test, neg, high] While Recover requests for the same loss repeat every 20 ms, the host sends exactly one recovery or key frame for that loss, and never more than one key frame per 500 ms; a Recover that arrives while a key-frame answer is partly received draws no second answer.
A12. [test, confirmed] When link capacity steps from 50,000 to 20,000 kbit/s on a link whose queue holds at least 1 s at the link's rate, the host's send rate averaged over 200 ms is at most 21,000 kbit/s within 1 s of the step and stays there.
A13. [test, confirmed] When capacity steps from 20,000 to 50,000 kbit/s, the send target 1 s after the step is higher than at the step and is never lower than that during the following 10 s; the plan's first congestion task measures on the link model how long the target takes to pass 40,000 kbit/s and records it as a ruling (review U1).
A14. [test, high] With `--fixed-bitrate 20000` the encoder target stays 20,000 kbit/s through a capacity step from 50,000 to 30,000 kbit/s, which leaves the link above the fixed total rate, and error correction and recovery still run.
A15. [test, neg, confirmed] Under a fixed bitrate twice the link capacity for 10 s, on a link whose queue holds at least 1 s at the link's rate, from 2 s after the stream starts no presented frame's capture-to-receive time exceeds 100 ms and at least one frame per 100 ms is presented, and skipped frames are counted `congestionSkips`.
A16. [test, high] Control channel: 1,000 records sent over a link with 20% random loss and 20 ± 10 ms independent jitter arrive exactly once and in order; a Bye sent at 20% loss ends the host's session.
A17. [test, high] With every datagram dropped in both directions, both sides end the session within 10 s; with only the client's datagrams dropped the host ends it with end reason `control-timeout` or the existing silence reason; with only the client's Control datagrams dropped and Feedback still arriving, the host ends it with `control-timeout` 10 s after its first unacknowledged datagram.
A18. [test, high] `--transport auto` with all UDP refused completes the handshake over TCP within 2 s of start on a 1 ms link and the stream plays; with UDP working it opens no TCP connection.
A19. [test, high] Over TCP the session carries the same sealed records with no parity shards, and under a 10,000 kbit/s pipe with a 20,000 kbit/s request the user-space send buffer never exceeds its bound (section 8), `congestionSkips` is above zero, and from 2 s after the start the buffer holds at most one frame interval at the pipe's rate when a lease is taken.
A20. [test, high] On Linux, the UDP socket, the TCP listener and each accepted TCP connection of `listen`, and the socket of the transport `connect` uses, read back DSCP 34 (type-of-service 0x88); `listen` prints one `dscp 34` line at start and `connect` one for its transport.
A21. [test, high] When marking fails (a socket that reports `Failed`), `listen` prints `dscp off failed` and keeps streaming.
A22. [test, confirmed] On Linux, 10,000 `PreciseClock` waits of 1 ms on an idle host overshoot by at most 200 µs at p99, and the waiting thread uses under 5% of a core.
A23. [test, high] The packetiser, error correction, pacer, congestion controller, receiver and control stream allocate no bytes per frame after the first 120 frames of a 1,200-frame run (`GC.GetAllocatedBytesForCurrentThread`).
A24. [test, high] Two link-model runs with the same seed produce identical packet traces and identical presented-frame sequences.
A25. [test, high] A release build's `doment-agent listen` and `doment connect` stream a paired 600-frame test stream over loopback UDP and, with `--transport tcp`, over TCP, each with every frame verified; release `doment-agent devices` and `doment hosts` each list the pairing; release `pair --yes` still prints the usage line and exits 2.
A26. [test, high] `connect --frames 432000` is accepted and `--frames 432001` is a usage error (exit 2); a 216,000-frame StreamRequest is granted.
A27. [test, high] `tools/harness.sh run clean`, its scenario passing `--bitrate 8000 --max-bitrate 8000`, still reports requested 600, shown 600, onTime 600, and its report carries `transport`, `keyFrames`, `recoveryFrames`, `fecRecoveredFrames`, `referenceLost` and `congestionSkips`.
A28. [test, confirmed] `doment-bench`'s impaired scenario (5% loss, 20 ± 10 ms, client `connect --frames 300 --fps 60 --bitrate 8000 --max-bitrate 8000`) presents at least 95% of frames on this host.
A29. [test, high] The message router's entry-point test walks every inner type and every record kind and finds each in exactly one of `EntryPoints`, `HostSent`, `RecordEntryPoints` and `HostSentRecords`, naming type 42 as the one type both sides send; a StreamRequest from a device without the Video capability is denied.
A30. [demo, high] `docs/architecture.md` records the changes section 13 lists, and the register rows cite the statements above.
A31. [test, high] When the recovery frame answering a loss is dropped on the link, the host answers again and a decodable frame is presented within 100 ms plus one round trip of the drop.
A32. [test, confirmed] Over TCP, when the pipe's capacity rises from 10,000 to 30,000 kbit/s, the encoder target 1 s after the rise is higher than at the rise and is never lower than that during the following 10 s (review U1), and from 2 s after the start no presented frame's capture-to-receive time exceeds 100 ms while capacity is below the request.
A33. [test, high] Under jitter of 20 ± 10 ms with no loss on the link model, run once order-preserving and once independent, no frame is declared lost, no Recover is sent and every frame is presented.
A34. [test, high] With a thread-scheduling seam that reports `NotPermitted`, `listen` prints `media priority not-permitted` and streams; on Linux a thread that called `Raise` reads back `SCHED_FIFO` priority 10 when the result is `Raised` and its old policy otherwise.
A35. [test, confirmed] In A12's run, with the controller on, from 2 s after the step no presented frame's capture-to-receive time exceeds A15's bound (100 ms).

## Riskiest assumption

Managed Reed-Solomon over GF(2^8) keeps up with a 1440p120 stream on one host core without allocating: a key frame of
200 + 50 shards of 1,144 bytes encodes in at most 2 ms and decodes 50 erasures in at most 4 ms, and a steady 100,000
kbit/s stream at r = 0.25 costs under 25% of a core. Evidence: unverified — the plan's first task verifies it with a
benchmark on this host. If it fails, the block size drops (k ≤ 64) before anything else is built on it. A second
risk, which only M7 can settle: hardware encoders must honour "reference frame G" requests; section 4 falls back to
a key frame when one does not.

## Review rulings

From `.dforge/spec-review-2026-12-06-media-transport-design-1-report.md` (38 rulings; U1 and U2 go to the owner):

- Requirements R19 to R24 — met by the sections the rulings below change; R21's increase awaits U1, A9 awaits U2.
- Decisions 1 to 7 — unchanged; sections 8 and 10 now meet Decisions 5 and 4 through F12 and F19.
- Rules handed by `docs/architecture.md` — taken up; the seam rows gain what the seam rules require (F18, section 9).
- Critic Blocker answer — corrected by F2 (section 4; Critic findings).
- Critic High answer, reordering — corrected by F3a to F3c (sections 2, 3, 4, 11; Critic findings).
- Critic High answer, TCP — closed in mechanism; F4, F10 and F22 apply (section 8; A19, A32).
- Critic High answer, request overwrite — closed; F6 and F7 add the definitions (section 4).
- Critic Medium and Nit answers — the six not closed are corrected through F1, F5, F8, F9, F10, F13 and F16 (Critic
  findings).
- F1 fixed mode and the skip test — the controller always runs and in fixed mode never sets the encoder target; the
  skip test measures a backlog against the send target in both modes, with the worst case stated (sections 5, 6).
- F2 Recover's third field — newest frame declared lost or undecodable; the host ignores a Recover below its last
  answer or while a requested answer is unshown, and a waiting key-frame request can be cancelled (sections 2, 4;
  A11).
- F3a a complete frame whose reference is pending — held until its reference is declared lost or the loss timer
  runs out (section 4).
- F3b reordering in the link model — an independent jitter mode, reordering depth defined (sections 3, 11; A33 runs
  both modes).
- F3c what Feedback reports as lost — only packets missing for the loss timer; a late packet is not reported again
  (section 2).
- F4 A13 and A32 against section 6's growth — section 6 and A13 unchanged pending U1; A32 gains the 2 s settle time
  and is rated medium with a `Q:` (A32).
- F5 the opening key frame — sent across its own interval and left out of the skip test (section 5; A6).
- F6 encoder requests — skip count replaced, key frame wins over and clears recover-from, newer recover-from wins, a
  key frame in place of a recovery frame answers (section 4).
- F7 frames with no lease — `IMediaLink` reports outcomes for them, and every lease and outcome carries the newest
  request number read (sections 2, 4).
- F8 send history, rate units and the encoder target — one send history per connection; rates count sealed datagram
  bytes; the encoder target uses the packetiser's arithmetic (sections 5, 6).
- F9 liveness and the end of a session — liveness, Keepalive at 500 ms, `no-bye` after 2 s, Bye exit after 1 s
  (section 7; A17 gains a `control-timeout` case).
- F10 TCP sending — whole records under one lock, a sized send buffer with reserved room, one readiness wait
  (section 8).
- F11 TCP before authentication — framer in `Doment.Protocol`; 64 / 4-per-address limit and a 5 s handshake limit for
  accepted connections (section 8).
- F12 the race's two handshakes — TCP sends its own ClientHello; the client closes the loser, a completed UDP one
  with Closed (section 8).
- F13 Feedback with nothing to report, and silence — no Feedback with nothing unreported, several above 512, p over
  the first second, halving per 500 ms of silence (sections 2, 6).
- F14 section 12 and A3 — section 12 is a table of rule and rejection identifier, plus two receiver drops (section
  12; A3).
- F15 record entry points — type 42 in `EntryPoints`, `RecordEntryPoints` and `HostSentRecords` added (sections 2,
  7; A29).
- F16 home of the shared types — moved to `Doment.Protocol.Media`; rewritten closed-epic statements keep their
  identifiers and superseded rows are marked (section 2; A2).
- F17 DSCP — Windows returns `Unsupported` until M7; accepted TCP connections marked; one `dscp` line per command
  (section 9; A20).
- F18 seams — simulated implementations and contract suites; `PreciseClock` shares `SystemClock`'s scale and epoch;
  cancelled waits within 10 ms; `media priority` once per process (section 9; new A34).
- F19 release builds — `Doment.Core.TestStream` also holds the screen, presenter and video family; `CodecFaults`
  stays in simulation, `--encode-ms` and `--decode-ms` stay in release (section 10; A25 checks `devices` and
  `hosts`).
- F20 acceptance run parameters — default link, loss and jitter both ways, one bitrate means `--bitrate` and
  `--max-bitrate` equal, shares of frames requested (section 11; A14 and A28 name their parameters).
- F21 A15, A12 and R22 with the controller on — a link queue of at least 1 s, A15 counted from 2 s, A15's bound left
  to the owner (A12, A15; new A35).
- F22 A19's wording — the buffer stays within its bound and holds at most one frame interval from 2 s (A19).
- F23 bitrate bounds — 500 to 100,000 kbit/s in `StreamParameters.InBounds`, usage error and StreamBusy 2; client
  holds 8 frame buffers sized at StreamAccept (sections 4, 6, 7, 10).
- F24 delivery classes in the report — captured count and the seven exclusive classes stated (section 10).
- F25 one link model — one class without threads or clock, shared by `TransportScenario` and
  `SimulatedDatagramNetwork`; which statements run where (section 11).
- F26 harness scenarios — `clean.json` and `offset.json` pass `--bitrate 8000 --max-bitrate 8000` (section 10;
  A27).
- F27 section 13 — the Process model, Module map, outdated sentences, `build/ci.sh`, gates count and
  `build/timing-tests.txt` are listed (section 13).
- F28 small definitions — shards use all 1,144 bytes; a key frame references itself; the key-frame wait is defined; a
  later Timing starts the loss timer; statements in number order (sections 2, 3, 4; Acceptance).

- Round 2: A13's `Q:` names U1; jitter without a mode is independent (section 11), so A16 uses 20 ± 10 ms independent
  jitter; A3 has one test case per message type and condition.

## Critic findings

From `.dforge/critic-2026-12-06-media-transport-design-report.md` (1 Blocker, 3 High, 10 Medium, 4 Nit):

- Blocker, a lost answer to Recover freezes the stream — fixed: Recover carries the newest frame the client declared
  lost or undecodable, and the host answers again only when that field reaches its last answer and nothing at or past
  it was decoded, never while an answer is still arriving (section 4, A11, A31; review F2).
- High, reordering breaks the loss rule and unsigned deltas — fixed: a complete frame whose reference is pending is
  held until the loss timer, the reordering depth is defined, Feedback reports a packet lost only after the loss
  timer, signed deltas, and the link model has an independent jitter mode as the bench does (sections 2, 3, 4, 11;
  A33 runs both modes; review F3).
- High, the TCP target ratchets down and the kernel buffer hides the backlog — fixed: the delay-based controller
  runs over TCP, the kernel buffer is capped, the stream model has a kernel buffer, and the user-space buffer is
  bounded and whole-record (sections 8, 11; A19, A32). A32's rise clause waits on the owner's answer to review U1.
- High, a newer encoder request overwrites a recovery request — fixed: request fields merge, and a loss counts as
  answered only when a lease shows it (section 4).
- Medium, a lost Timing turns a skipped frame into a loss — fixed: a missing frame number is not a loss; decodability
  follows references (section 3).
- Medium, the one-frame-interval bound leaves out the ring, request lag and key frames — fixed: the skip test
  measures a backlog against the send target in both modes, the worst case is one key frame plus the frame in the
  encoder plus the ring, and the opening key frame is sent across its own interval and left out of the test
  (sections 5, 6; A6, A15; review F1, F5).
- Medium, Feedback cadence unstated — fixed: every 20 ms while packets arrive and at least every 100 ms while
  unreported packets exist, none with nothing to report, several when more than 512 are unreported; the controller's
  rule when Feedback stops is in section 6 (sections 2, 6; review F13).
- Medium, liveness and A17 — fixed: any opened datagram is liveness, the Keepalive cadence and the Bye and `no-bye`
  timings are stated, and A17 gains a case that reaches `control-timeout` (section 7; review F9).
- Medium, a denied record in the reliable stream — fixed: acknowledged, consumed, answered with Denied (section 7).
- Medium, two host threads share the packet-number counter — fixed: the connection keeps one send history of every
  sealed packet from either thread, with send time and size (section 5), and over TCP each sealed record enters the
  send buffer whole under one lock (section 8; review F8, F10).
- Medium, deleting wire format 0 reaches about 55 files — answered: the scope is intended; the shared types move to
  `Doment.Protocol.Media`, and the plan lists every closed epic's acceptance file it rewrites, keeping statement
  identifiers and marking superseded register rows (section 2, A2; review F16).
- Medium, ring slots sized from width × height × 4 — fixed: sized for a key frame at the granted maximum (section 4).
- Medium, `IPreciseTimer` duplicates `IMonotonicClock.WaitUntil` — fixed: the timer seam is a precise
  `IMonotonicClock` implementation (section 9).
- Medium, no TCP abstraction and one UDP receive loop — fixed: `IStreamListener`, `IStreamConnection`, and a receive
  thread that blocks in one readiness wait over the UDP socket, the listener and every connection (section 8; review
  F10).
- Medium, nothing records why the rate changed — fixed: `listen` prints a `rate` line (section 6).
- Nit, A4's parity range — fixed. Nit, the losing handshake — fixed (section 8). Nit, a 432,000-frame `FrameTimeline`
  allocates tens of MB at start — accepted for timed runs; Statistics and diagnostics owns live timelines. Nit, the
  control stream has no window — fixed: 64 unacknowledged datagrams.
