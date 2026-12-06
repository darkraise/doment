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
version-0 datagram is a parser rejection counted `version`.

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
| 48 | Recover | client → host | first undecodable frame u32, newest decoded frame u32 (0xFFFFFFFF: none), newest frame received in any state u32 |
| 49 | Keepalive | client → host | empty |

The Media message's header and fields take 24 bytes, leaving 1,144; a shard carries at most 1,140 bytes
(`MediaLimits.MaxShardBytes`). The sealed
packet number is the transport sequence number: Feedback refers to it, so no second counter is sent. The client sends
Feedback every 20 ms while packets arrive and at least every 100 ms; one whose deltas would overflow i16 ends there
and the next one starts. Control datagrams are authorised per record (section 7); `MessageRouter.EntryPoints` maps Feedback,
Recover, Probe and Keepalive to Control; Media, Timing and ProbeReply join `HostSent`.

A run may request 1 to 432,000 frames (60 minutes at 120 frames per second), lifting version 0's 100,000-frame bound
(`StreamParameters.InBounds`, `FrameTimeline`).

## 3. Frames and error correction

A frame of F bytes is cut into n = ⌈F / 1,140⌉ data shards of S = ⌈F / n⌉ bytes (the last zero-padded; frame bytes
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
complete when all its blocks are. A frame is lost when it is still incomplete max(5 ms, 2 × the reordering depth
observed over the last second) after the first packet of any later frame arrives. A frame number that never arrives is not a loss by itself: a frame the encoder skipped is referenced by
nobody, and a lost encoded frame makes the frame referencing it undecodable (section 4).

## 4. Reference model and recovery

**Test-stream encoder** (`Doment.Core.TestStream.ReferenceEncoder`, release code; section 10). Each frame has a
kind: key, delta (references the previous encoded frame) or recovery (references an older frame the client
confirmed). Sizes follow the target bitrate b and frame rate f: delta and recovery frames are b / (8 f) bytes, key
frames four times that. Content is a 16-byte frame header (magic, frame u32, reference u32, kind u8, size, padding)
followed by bytes derived from the frame number by SplitMix64, so the sink checks every byte.

**Encoder requests** (provisional; Encoder control logic replaces them with `IVideoEncoder`'s request API, R28). The
host hands the encoder requests through `IMediaLink.Request`. Their fields merge rather than replace: the target
bitrate (newest wins), a skip count, recover-from-frame g and key frame (each kept until a frame uses it). The
encoder reads them before each frame, and each lease reports the kind and reference the encoder used; the host treats
a loss as answered only when a lease shows the answer. Ring slots are sized at session start for a key frame at the
granted maximum bitrate and frame rate.

**Recovery loop.** The client keeps per-frame state for the newest 64 frames. A complete frame is decodable when it
is a key frame or its reference was decoded; otherwise it is undecodable and counted `referenceLost`. When a frame is
lost or undecodable, the client sends Recover (first undecodable frame L, newest decoded frame G) at once and again
every 20 ms until a decodable frame newer than L arrives. The host answers each L once:

- G is one of the encoder's 16 newest frames → the next frame is a recovery frame referencing G;
- otherwise → the next frame is a key frame, at most one key frame per 500 ms; a request inside that window waits
  for it;
- a Recover is ignored while its newest-frame-received field is below the frame number of the host's last answer
  (the answer is still in flight); once the client reports a frame received at or past that answer and still no
  newer decodable frame, the host answers again by the same two rules, so a lost answer is answered again.

Feedback's newest-decoded field also tells the host which frames are safe references.

## 5. Pacing and dropping (R19, R22)

One sender thread per session (`HostSession`) paces every Media packet. The pacing rate is 1.5 × the current total
target rate (media, parity and envelope); a packet may leave when the pacer's budget allows it, with the budget
refilled every 1 ms, so at most ⌈rate × 1 ms / 1,200 B⌉ + 1 packets leave in any 1 ms. The thread waits on the
precise-timer seam (section 9), never spins.

The host never queues more than it can send in one frame interval. Before a lease is packetised, if the pacer still
holds more than one frame interval of sending, the host sets skip in the next `EncoderRequest` and drops nothing it
already encoded; frames the encoder skips are sent as Timing outcome 1 and counted `congestionSkips`. The client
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
- **Loss.** With p over the last second: p > 0.10 caps the target at target × (1 − 0.5 p); p < 0.02 lets the cap
  grow 5% per second; in between it holds. The send target is the lower of the delay and loss targets.
- **Bounds.** From 500 kbit/s to the client's `--max-bitrate` (default 100,000 kbit/s), starting at `--bitrate`
  (default 20,000 kbit/s).
- **Fixed mode** (`connect --fixed-bitrate <kbps>`): the controller is off, the encoder target stays fixed; pacing,
  error correction, skipping and recovery still run.

The encoder target is the send target × 1 / (1 + r) minus envelope overhead. `listen` prints `rate <kbps> reason
overuse|underuse|loss|increase` when the target moves by more than 10%, at most once per second.

## 7. Control channel (R23)

Control messages form one reliable ordered stream per connection. Each Control datagram carries a sequence number
(the first is 1; an ack-only datagram carries 0 and is not acknowledged) and the cumulative ack of the peer's stream.
At most 64 datagrams are unacknowledged at a time. Unacknowledged datagrams are resent after max(2 × smoothed round trip, 50 ms), doubling to 1 s; a datagram
unacknowledged for 10 s closes the session with end reason `control-timeout`. A receiver delivers records in order,
buffers up to 64 datagrams ahead, and acks within 20 ms. A record fits in one datagram (at most 1,140 bytes).

Records: StreamRequest (client: frames u32, fps u16, width u16, height u16, bitrate kbps u32, max bitrate kbps u32,
fixed u8), StreamAccept (host: the same fields as granted), StreamBusy (reason u8, as version 0's Busy), StreamEnd
(host: frames sent, ring drops, encode failures, congestion skips, end reason) and Bye (client). StreamRequest is
authorised on the Video channel and the others on Control by the existing policy decision point; a denied record is
still acknowledged and consumed, and the host answers it with Denied (41) naming the channel. Version 0's
repeated Hello and End sends are gone.

## 8. TCP fallback (R23)

The host listens for TCP on the same port number as its UDP socket. Over TCP every sealed datagram — handshake
included, the ClientHello still padded to 1,200 — is prefixed with a u16 length; the host sends no Retry (the TCP
handshake already proves the address). Connections share the 64-connection limit; one TCP connection carries one
session.

`connect --transport auto` (the default) sends the UDP ClientHello; if no HostHello arrives within 500 ms it also
opens TCP and runs the handshake there; the first handshake to complete wins and the other is closed; the client
checks every 10 ms, and when both completed since its last check, UDP wins. `udp` and `tcp` use only that transport. The client prints `transport udp|tcp` with
its session line and in the JSON summary.

Over TCP, r = 0 and the same delay-based controller runs on Feedback (arrival-time growth shows the queue wherever it
sits). The kernel's buffer is kept small (`SO_SNDBUF` 64 KiB, and `TCP_NOTSENT_LOWAT` 16 KiB where the operating
system offers it); the host keeps a bounded user-space send buffer per connection and skips frames (section 5) while
it holds more than one frame interval at the rate measured over intervals when it was non-empty. Transports are
behind `IStreamListener` and `IStreamConnection` in `Doment.Core.Transport`; the host's receive loop polls the UDP
socket and every TCP connection. The losing handshake of a race is closed by the client; the host forgets it as a
pending handshake does.

## 9. Seams and DSCP (R24)

- **High-resolution timers** are an `IMonotonicClock` implementation whose `WaitUntil` neither spins nor sleeps in
  whole milliseconds: `PreciseClock` in `Doment.Platform.Linux` (`clock_nanosleep(CLOCK_MONOTONIC, TIMER_ABSTIME)`),
  injected into the host sender. Simulated: `ManualClock`.
- **Thread scheduling** (`IMediaThreadScheduling.Raise() → Raised | NotPermitted`). Linux: `sched_setscheduler`
  `SCHED_FIFO` priority 10 on the calling thread when permitted. The host sender thread calls it; `listen` prints
  `media priority raised|not-permitted` once.
- **Packet marking** on the sockets: `IDatagramSocket` and the TCP connection gain `TrafficClassStatus
  SetTrafficClass(int dscp)` (`Marked`, `Unsupported`, `Failed`). The UDP and TCP sockets of `listen` and `connect`
  are marked DSCP 34 (AF41) through the portable `SocketOptionName.TypeOfService` option, read back to confirm;
  `listen` and `connect` print `dscp 34` or `dscp off <status>` and continue either way. Windows marking (qWAVE) is
  M7's.

Each seam gets a row in the seam table of `docs/architecture.md`.

## 10. Commands and release builds

`Doment.Core.TestStream` (portable, release) holds the synthetic source, the reference encoder, the matching decoder
and the verifying sink that the simulated implementations used; `Doment.Simulation` keeps only what tests inject.
Release builds of `doment-agent listen`, `pair`, `devices` and `doment connect`, `pair`, `hosts` work as simulation
builds do today, over real UDP and TCP sockets, streaming the test stream; `--yes` stays simulation-only (release:
usage, exit 2). The walking-skeleton A31 rows that expect exit 2 from release builds change to the new behaviour.

`connect` gains `--transport auto|udp|tcp`, `--bitrate <kbps>`, `--max-bitrate <kbps>`, `--fixed-bitrate <kbps>`
(exclusive with the two before) and `--frames` up to 432,000. Its JSON summary and the harness report
(`doment-harness-report/1`, fields added) gain `transport`, `keyFrames`, `recoveryFrames`, `fecRecoveredFrames`,
`referenceLost` and `congestionSkips`.

## 11. Link model and tests

`SimulatedDatagramNetwork` gains a per-direction `LinkProfile`: one-way delay, jitter (uniform, order-preserving:
a packet is never delivered before the one sent before it in the same direction, as at a real bottleneck), rate (kbit/s, 0 =
unlimited), queue bytes (tail drop), random loss, Gilbert-Elliott loss (p good→bad, p bad→good, loss in bad), and a
schedule of profile changes at given times. Draws come from SplitMix64 seeded per run; receive waits use the injected
clock. `SimulatedStreamNetwork` provides in-order TCP pipes with a rate, a modelled kernel send buffer and a capacity
schedule, and a rule that refuses all
UDP for the blocked-UDP case.

The transport cores (packetiser, error correction, pacer, congestion controller, receiver, recovery loop, control
stream) are single-threaded state machines; `TransportScenario` (in `Doment.Core.Tests`) steps host and client cores
over the link model in virtual time, so the R20-R22 runs take seconds and repeat exactly for a seed. Threads in
`HostSession` and `ClientSession` are thin shells over the cores. New behaviour is tested in-process; this epic adds
no test class to `Doment.EndToEnd.Tests` (its 240 s limit, A32 of the device-identity epic, is already deferred);
release-build process checks go in `tests/build/media-transport.acceptance.sh`, run by `build/ci.sh acceptance`.
`doment-bench` keeps its static profiles and gains one smoke scenario.

## 12. Errors and limits

Every parser returns a rejection, never throws; rejections are counted by identifier as the endpoint does today. A
Media packet with k = 0, k + m > 255, shard ≥ k + m, shard bytes above 1,140 or not matching the datagram, frame
bytes above `MediaLimits.MaxFrameBytes` (8 MiB) or block ≥ blocks is rejected. Feedback with count 0 or above 512, or
deltas that do not match the bitmap, is rejected. A TCP length prefix of 0 or above 1,200 closes the connection.

## 13. Architecture changes

`docs/architecture.md`: wire format section (version 0 retired, inner types 42-49, 1,200-byte datagram); module map
(`Doment.Protocol.Media`, `Doment.Core.Transport.ErrorCorrection`, `.Congestion`, `.Pacing`, `Doment.Core.TestStream`);
seam table rows (section 9); walking-skeleton commands paragraph (release builds); Rules handed to later epics:
Encoder control logic replaces `EncoderRequest`; Local worker link carries `IMediaLink.Request` across processes;
Statistics exposes the new counters live; WAN adaptation retunes section 6 against R40's profiles; M7 adds Windows
marking and timers.

## Acceptance

A1. [test, high] Every datagram either side sends over UDP, handshake and pairing messages included, is at most 1,200 bytes, over a run that sends key frames at the largest test-stream frame size.
A2. [test, neg, high] A Sealed plaintext holding a wire-format-0 datagram is rejected and counted `version`; no message of `Doment.Protocol.Skeleton` remains in the code.
A3. [test, high] Every Media, Control, Feedback and Recover parse rule of section 12 rejects its malformed input with a named rejection and never throws (one row per rule).
A4. [test, high] Reed-Solomon: for k from 1 to 200 and m from 1 to min(⌈k / 2⌉, 255 − k), any k of the k + m shards rebuild the block's data exactly (seeded random erasure sets, every k, at least 3 sets each).
A5. [test, high] Over the link model with no loss, the client's verifying sink receives every frame of a 120 fps, 20,000 kbit/s, 600-frame run byte for byte and in order.
A6. [test, medium] Pacing: in a run at 20,000 kbit/s and 120 fps, no 1 ms window holds more packets of one frame than ⌈1.5 × total rate × 1 ms / 1,200 B⌉ + 1, and each delta frame's packets span at least half the frame interval. Q: is "at least half the frame interval" the right reading of "paced across the frame interval"?
A7. [test, medium] At 1% random loss (link model, 120 fps, 20,000 kbit/s, 60 s), at least 99% of frames are presented and no key frame follows the first. Q: are 99% presented and zero later key frames the thresholds you want at 1%?
A8. [test, medium] At 5% random loss under the same run, at least 95% of frames are presented and at most one key frame follows the first. Q: are 95% and one key frame the thresholds you want at 5%?
A9. [test, medium] Under Gilbert-Elliott burst loss (p good→bad 0.002, p bad→good 0.25, all lost in bad), at least 97% of frames are presented, every loss episode is answered by at most one recovery or key frame, and no key frame follows the first. Q: is this burst model and these thresholds what "burst loss" should mean?
A10. [test, high] After a 50 ms outage the next decodable frame is a recovery frame referencing a frame the client had decoded; after a 200 ms outage (more than 16 frames at 120 fps) it is one key frame.
A11. [test, neg, high] While Recover requests for the same loss repeat every 20 ms, the host sends exactly one recovery or key frame for that loss, and never more than one key frame per 500 ms.
A12. [test, medium] When link capacity steps from 50,000 to 20,000 kbit/s, the host's send rate averaged over 200 ms is at most 21,000 kbit/s within 1 s of the step and stays there. Q: is "at most 5% over the new capacity within 1 s" the threshold you want for a decrease?
A13. [test, medium] When capacity steps from 20,000 to 50,000 kbit/s, the send rate rises above 22,000 kbit/s within 1 s and above 40,000 kbit/s within 10 s. Q: is "a 10% rise within 1 s, 80% of the new capacity within 10 s" the threshold you want for an increase?
A14. [test, high] With `--fixed-bitrate 20000` on a 50,000 kbit/s link the encoder target stays 20,000 kbit/s through a capacity step that leaves the link above it, and error correction and recovery still run.
A15. [test, neg, medium] Under a fixed bitrate twice the link capacity for 10 s, no presented frame's capture-to-receive time exceeds 100 ms, at least one frame per 100 ms is presented, and skipped frames are counted `congestionSkips`. Q: is 100 ms the latency bound you want for R22 on a LAN-like link (1 ms one way)?
A16. [test, high] Control channel: 1,000 records sent over a link with 20% random loss and jitter arrive exactly once and in order; a Bye sent at 20% loss ends the host's session.
A17. [test, high] With every datagram dropped in both directions, both sides end the session within 10 s, and with only the client's datagrams dropped the host ends it with end reason `control-timeout` or the existing silence reason.
A18. [test, high] `--transport auto` with all UDP refused completes the handshake over TCP within 2 s of start on a 1 ms link and the stream plays; with UDP working it opens no TCP connection.
A19. [test, high] Over TCP the session carries the same sealed records with no parity shards, and under a 10,000 kbit/s pipe with a 20,000 kbit/s request it skips frames instead of growing its send buffer beyond one frame interval.
A20. [test, high] On Linux, the UDP and TCP sockets of `listen` and `connect` read back DSCP 34 (type-of-service 0x88), and both commands print `dscp 34`.
A21. [test, high] When marking fails (a socket that reports `Failed`), `listen` prints `dscp off failed` and keeps streaming.
A22. [test, medium] On Linux, 10,000 `PreciseClock` waits of 1 ms on an idle host overshoot by at most 200 µs at p99, and the waiting thread uses under 5% of a core. Q: are 200 µs at p99 and 5% of a core the bounds you want (this test joins `build/timing-tests.txt`)?
A23. [test, high] The packetiser, error correction, pacer, congestion controller, receiver and control stream allocate no bytes per frame after the first 120 frames of a 1,200-frame run (`GC.GetAllocatedBytesForCurrentThread`).
A24. [test, high] Two link-model runs with the same seed produce identical packet traces and identical presented-frame sequences.
A25. [test, high] A release build's `doment-agent listen` and `doment connect` stream a paired 600-frame test stream over loopback UDP and, with `--transport tcp`, over TCP, each with every frame verified; release `pair --yes` still prints the usage line and exits 2.
A26. [test, high] `connect --frames 432000` is accepted and `--frames 432001` is a usage error (exit 2); a 216,000-frame StreamRequest is granted.
A27. [test, high] `tools/harness.sh run clean` still reports requested 600, shown 600, onTime 600, and its report carries `transport`, `keyFrames`, `recoveryFrames`, `fecRecoveredFrames`, `referenceLost` and `congestionSkips`.
A28. [test, medium] `doment-bench`'s impaired scenario (5% loss, 20 ± 10 ms) presents at least 95% of frames on this host. Q: is a 95% floor on the bench, over real sockets and real time, the right smoke threshold?
A29. [test, high] The message router's entry-point test lists every new inner type, and a StreamRequest from a device without the Video capability is denied.
A31. [test, high] When the recovery frame answering a loss is dropped on the link, the host answers again and a decodable frame is presented within 100 ms plus one round trip of the drop.
A32. [test, high] Over TCP, when the pipe's capacity rises from 10,000 to 30,000 kbit/s, the encoder target rises above 24,000 kbit/s within 10 s, and no presented frame's capture-to-receive time exceeds 100 ms while capacity is below the request.
A33. [test, high] Under jitter of 20 ± 10 ms with no loss on the link model, no frame is declared lost and no Recover is sent.
A30. [demo, high] `docs/architecture.md` records the changes section 13 lists, and the register rows cite the statements above.

## Riskiest assumption

Managed Reed-Solomon over GF(2^8) keeps up with a 1440p120 stream on one host core without allocating: a key frame of
200 + 50 shards of 1,140 bytes encodes in at most 2 ms and decodes 50 erasures in at most 4 ms, and a steady 100,000
kbit/s stream at r = 0.25 costs under 25% of a core. Evidence: unverified — the plan's first task verifies it with a
benchmark on this host. If it fails, the block size drops (k ≤ 64) before anything else is built on it. A second
risk, which only M7 can settle: hardware encoders must honour "reference frame G" requests; section 4 falls back to
a key frame when one does not.

## Critic findings

From `.dforge/critic-2026-12-06-media-transport-design-report.md` (1 Blocker, 3 High, 10 Medium, 4 Nit):

- Blocker, a lost answer to Recover freezes the stream — fixed: Recover carries the newest frame received, and the
  host answers again once its answer is no longer in flight (section 4, A31).
- High, reordering breaks the loss rule and unsigned deltas — fixed: order-preserving link-model jitter, a loss timer
  that allows for observed reordering, signed deltas (sections 2, 3, 11; A33).
- High, the TCP target ratchets down and the kernel buffer hides the backlog — fixed: the delay-based controller
  runs over TCP, the kernel buffer is capped, the stream model has a kernel buffer (sections 8, 11; A32).
- High, a newer encoder request overwrites a recovery request — fixed: request fields merge, and a loss counts as
  answered only when a lease shows it (section 4).
- Medium, a lost Timing turns a skipped frame into a loss — fixed: a missing frame number is not a loss; decodability
  follows references (section 3).
- Medium, the one-frame-interval bound leaves out the ring, request lag and key frames — answered: the bound is on
  the pacer; a key frame takes about four intervals and the skips after it are the intended drop, measured by A15.
- Medium, Feedback cadence unstated — fixed: every 20 ms while packets arrive, at least every 100 ms (section 2).
- Medium, liveness and A17 — fixed: A17 rewritten against the existing silence rules and `control-timeout`.
- Medium, a denied record in the reliable stream — fixed: acknowledged, consumed, answered with Denied (section 7).
- Medium, two host threads share the packet-number counter — answered: the send history records every sealed packet
  of the connection, from either thread, with its send time and size; the plan builds it in the connection.
- Medium, deleting wire format 0 reaches about 55 files — answered: the plan enumerates them; the scope is intended.
- Medium, ring slots sized from width × height × 4 — fixed: sized for a key frame at the granted maximum (section 4).
- Medium, `IPreciseTimer` duplicates `IMonotonicClock.WaitUntil` — fixed: the timer seam is a precise
  `IMonotonicClock` implementation (section 9).
- Medium, no TCP abstraction and one UDP receive loop — fixed: `IStreamListener`, `IStreamConnection`, and a receive
  loop that polls both (section 8).
- Medium, nothing records why the rate changed — fixed: `listen` prints a `rate` line (section 6).
- Nit, A4's parity range — fixed. Nit, the losing handshake — fixed (section 8). Nit, a 432,000-frame `FrameTimeline`
  allocates tens of MB at start — accepted for timed runs; Statistics and diagnostics owns live timelines. Nit, the
  control stream has no window — fixed: 64 unacknowledged datagrams.
