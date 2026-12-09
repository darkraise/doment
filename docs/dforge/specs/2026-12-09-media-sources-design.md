# Synthetic and recorded media sources — design

**Execution strategy:** sequential — inline execution
**Depth:** full — new-subsystem

## Decisions

1. **Flow.** Asked: fast mode, fast mode for the session, or the full dforge flow. Answer: **"Full dforge flow
   (Recommended)"**.
2. **Recordings.** Asked: where the recordings of 1440p 120 Hz desktop and game content come from, given that this
   host has no GPU, screen or game but has ffmpeg with software encoders. Answer: **"Both, staged (Recommended)"**,
   offered as: this epic records on this host (ffmpeg renders desktop-like and game-like 1440p120 content and x264
   encodes it with low-latency settings); the owner's NVENC recordings of a real desktop and a real game, made later on
   Windows with a script this epic ships, are added as a register row; ffmpeg is listed as build-and-test-only tool
   B4.
3. **Transport share.** Asked: what bound the M2 exit criterion's "transport share of the latency budget" gets,
   measured from encoded to received on shown frames, minus the link's one-way delay. Answer: **"8 ms p50, 16 ms p99
   (Recommended)"**, offered as: half of SM1 at both percentiles; this epic adds the bench scenarios and runs them at
   0%, 1% and 5% loss.
4. **Bitrate.** Asked: at what bitrate the 1440p120 sources and the exit-criterion runs stream. Answer: **"Game 50,
   desktop 30 Mbit/s (Recommended)"**.
5. **Approach.** Asked: size traces with request-aware replay, real bitstream bytes replayed as-is, or synthetic only
   (the do-less option). Answer: **"Size traces, request-aware (Recommended)"**, offered as: a recording is a small
   trace taken from a real encode (per frame: key or delta, size); replay scales sizes to the current target bitrate
   and answers key and recovery requests with sizes drawn from the trace; payload bytes stay the checkable test
   pattern; the synthetic source is a seeded model fitted to the same traces; R25's "recorded bitstream" is read as
   "sizes and timing recorded from a bitstream". Real bytes would ignore bitrate requests and never exercise the
   recovery loop; synthetic only leaves R25's replay half unmet.
6. **Early CI** (decided in writing): `Early CI: none` — CI runs on the self-hosted `doment-linux` runner
   (`.github/workflows/ci.yml:26`), the platform this host is; no platform is uncovered.

## 1. Scope

This epic delivers R25 and R26 and runs M2's exit-criterion stream: content-shaped frame sizes from a synthetic model
and from recorded traces, a sink that checks every received frame's bytes, reference order and capture timing, the
1440p120 bench scenarios at 0%, 1% and 5% loss with the owner's 8 ms p50 and 16 ms p99 transport bound, and the
recording tools that make traces.

Out of scope, each with its owner: real bitstream bytes for decoder tests (M6 Video bitstream parsers, M7 Client
decode); the encoder request API (Encoder control logic, R28, which replaces `EncoderRequest`); live statistics
(Statistics and diagnostics, R29); variable capture timing from a real desktop capture (M7 Screen capture); the owner's
NVENC traces (register row 4, deferred).

**Timing.** Every source here captures on the constant frame-rate grid that `TestScreen.Due` already gives
(`src/Doment.Core/TestStream/TestScreen.cs:30`): frame k is due k frame intervals after the first. A still desktop
produces small frames on the grid rather than no frames, as an encoder fed at a constant rate does. Desktop and game
timing differ in frame sizes, not in capture instants; capture-instant variation is M7's.

## 2. Where it stands (checked 2026-12-09)

- `ReferenceEncoder` (`src/Doment.Core/TestStream/ReferenceEncoder.cs`) is the only source: a delta or recovery frame
  is `target kbps × 125 / fps` bytes, a key frame four times that, content SplitMix64 from a 16-byte header.
- `ReferenceSink` checks a frame's bytes against its header and nothing else; `MediaPath.Decode` calls it before the
  decoder and a refusal counts `corrupt` (`src/Doment.Client/MediaPath.cs:115`, `MediaClient.cs:474`).
- `MediaLimits.MaxSide` is 256 (`src/Doment.Protocol/Media/MediaMessages.cs:53`), and `TestCapture`, `TestDecoder`
  and `ReferenceEncoder` declare 256 × 256 capabilities, so a 2560 × 1440 stream cannot be requested. Only on-demand
  pixel readback sizes a buffer by width × height (`TestCapture.ReadPixels`, `SyntheticPattern`).
- `listen` builds `TestScreen`, `TestCapture` and `ReferenceEncoder` (`src/Doment.Agent/ListenCommand.cs:115-116`).
- The harness report's stages are `encode`, `send`, `receive`, `decode`, `present` and `endToEnd`
  (`src/Doment.Core/Timing/HarnessReport.cs:108-114`); the harness runs simulation builds on the bench and has carried
  8,000 kbit/s at 60 fps.

## 3. Shape

All new runtime code is release code in `Doment.Core.TestStream`, because release `listen` streams it (media
transport decision 4); the recording tools are build-only under `tools/media-traces/`.

| Unit | Does | Depends on |
|---|---|---|
| `IFrameSizes` | `int Next(FrameKind kind, int budgetBytes)`: the size of the next encoded frame, called once per frame in encode order | - |
| `ConstantSizes` | Today's sizes: budget for delta and recovery, 4 × budget for key | - |
| `ContentModel` | The synthetic source: a seeded model of one content class (section 5) | SplitMix64 |
| `ContentModels` | The fitted `Desktop` and `Game` parameters as C# data | `ContentModel` |
| `Trace`, `TraceReader` | A parsed trace file and its never-throwing reader (sections 4, 8) | - |
| `TraceReplay` | The recorded source: replays a `Trace` scaled to the target (section 6) | `Trace` |
| `ReferenceEncoder` | Unchanged request handling; takes an `IFrameSizes`, writes the frame format of section 7 | `IFrameSizes` |
| `VerifyingSink` | Replaces `ReferenceSink`: integrity, order and timing (section 7) | - |

`ReferenceEncoder` chooses the kind as it does now, asks `IFrameSizes` for the size with budget `target kbps × 125 /
fps`, and clamps it to at least the 24-byte header and at most the ring slot (4 × the budget at the granted maximum
bitrate, `src/Doment.Core/TestStream/ReferenceEncoder.cs` and media transport section 4). Sizes depend on bitrate and
frame rate only; width and height stay capture metadata.

`MediaLimits.MaxSide` becomes 7,680; `TestCapture`, `TestDecoder` and `ReferenceEncoder` declare 7,680 × 7,680
capabilities. Frame rate stays 10 to 120.

## 4. Traces and recording

A trace is a UTF-8 text file with LF line ends. Line 1 is the header:

`doment-trace 1 <content> <width>x<height> <fps> <bitrate kbps> <encoder>`

`<content>` and `<encoder>` match `[a-z0-9-]{1,32}`. Every further line is one frame in encode order:

`<k|d> <bytes> [<segment>]`

`k` is a key frame, `d` any other; `<segment>` (`[a-z0-9-]{1,32}`) names the activity the recorder was showing and is
present on every frame line or on none. The limits and rejections are in section 8. A 30 s trace at 120 fps is 3,600
lines, about 50 KB.

**Recording on this host** (`tools/media-traces/record.sh <desktop|game> --out <trace>`): ffmpeg renders 30 s of
2560 × 1440 at 120 fps from `lavfi` sources and encodes it with libx264 (`-preset veryfast -tune zerolatency -bf 0`,
one key frame at the start, CBR with `-b:v` and `-maxrate` at the content's bitrate and `-bufsize` of one frame
interval, the single-frame buffer low-latency streaming uses), then calls `trace.sh`. The script writes the segment
label of each frame from its own timeline.

- Desktop (30,000 kbit/s): still desktop 8 s (`still`), typing a few characters a second into a text area 6 s
  (`typing`), scrolling a page of text at 120 Hz 6 s (`scroll`), dragging a window across the screen 5 s (`drag`), a
  640 × 360 moving-picture window 5 s (`video`).
- Game (50,000 kbit/s): full-screen motion over detailed texture (`motion`) with a hard scene change every 5 s; the
  frame after a change is labelled `cut`.

The exact filter graphs are the plan's; A3 bounds what they must produce. Synthetic content is not a real desktop or
game, which is why register row 4 keeps the owner's recordings open.

**Converting any recording** (`tools/media-traces/trace.sh <encoded file> --content <label> --bitrate <kbps> --out
<trace> [--segments <file>]`): reads `ffprobe -select_streams v:0 -show_packets` (size, key flag, pts, dts) and writes
the trace. It exits 1 naming the first packet whose pts order differs from its dts order (a reordered stream, such as
one with B-frames, has no single send order), and exits 1 when the stream's frame rate is not a whole number from 10
to 120.

**The owner's recordings** (`tools/media-traces/record-nvenc.sh <desktop|game> --bitrate <kbps> --out <file.mkv>`,
run in Git Bash on the owner's Windows machine): records 30 s with ffmpeg `ddagrab` at 120 fps into `h264_nvenc`
(low-latency CBR, single-frame buffer, no B-frames, 2560 × 1440). This host cannot run it (no Windows, no NVENC), so
it is checked by reading (A18); `tools/media-traces/README.md` gives its use and the conversion step that turns its
output into a trace for register row 4.

The committed traces are `tools/media-traces/desktop-1440p120.trace` and `tools/media-traces/game-1440p120.trace`.
ffmpeg is build-and-test-only tool B4 in `docs/third-party-exceptions.md` (LGPL-2.1-or-later, GPL-2.0-or-later with
libx264; approved 2026-12-09 through decision 2); no shipped binary invokes it.

## 5. Synthetic source

A `ContentModel` is a set of activity states, each with:

- a relative-size distribution: eleven quantiles of size ÷ budget (p0, p10, …, p90, p99, p100 — eleven values, sampled
  by inverse transform with linear interpolation between them);
- a mean dwell in frames (the state lasts a geometric number of frames with that mean);
- the probability of moving to each other state when the dwell ends.

Draws come from one SplitMix64 stream seeded by `--seed`, so a seed and a sequence of `Next` calls give the same sizes.
`Next(Key, budget)` returns the model's key size (the highest p99 among its states, times the budget, and at least the
budget) and advances the state by one frame without drawing a size; `Recovery` and `Delta` draw a size from the
current state and advance it by one frame. Either way a key frame takes the place of one frame of content, as it does
in replay (section 6).

`ContentModels.Desktop` has the states `still`, `typing`, `scroll`, `drag` and `video`; `ContentModels.Game` has
`motion` and `cut` (`cut` has a dwell of one frame). Their numbers are fitted from the committed traces: each state's
quantiles from the frames carrying its segment label, its dwell from the mean run length of the label, its
transitions from the label changes. The fitter is test code (`ContentModelFitTests` in `Doment.Core.Tests`), which
fails when the committed `ContentModels` data differs from what it computes and prints the data that would match.

## 6. Replay source

`TraceReplay` plays a trace from its first frame, wrapping to the first frame after the last. Scale = target kbps ÷
the trace's bitrate, so a desktop trace played at its recorded bitrate reproduces its small still frames.

- **Delta** (no request): the next trace frame's size × scale, whatever its recorded kind; a recorded key frame
  played without a request is a delta of its recorded size.
- **Key** (requested, or the first frame): the trace's key frame sizes in turn × scale, at least the budget; the trace
  position advances by one.
- **Recovery**: the next trace frame's size × scale.

Every size is rounded to the nearest byte, then clamped as section 3 says. The trace is read once at start and replay
allocates nothing per frame.

**Commands.** `listen --content reference|desktop|game` (default `reference`, today's behaviour), `--trace <path>`
(exclusive with `--content`), `--seed <n>` (an unsigned 64-bit number, default 1; only `desktop` and `game` use it).
`listen` prints `content reference`, `content <desktop|game> seed <n>` or `content trace <content label> frames <n>`
once at start. A conflicting or unknown option is a usage error (exit 2); an unreadable or malformed trace prints `trace <path>
line <n>: <reason>` (or `trace <path>: <reason>` for a file error) and exits 2. Simulation builds take the same
options.

## 7. Frame format and verifying sink (R26)

The test-stream frame header grows to 24 bytes: magic `D` `R`, frame u32, reference u32, kind u8, total size u32,
format version u8 (1), capture instant i64 (the host clock's capture timestamp in nanoseconds), all big-endian;
content is SplitMix64 seeded by frame, reference, kind and capture instant. The minimum frame is 24 bytes.

`IFrameSink.Frame` returns a `FrameVerdict` (`Ok`, `Corrupt`, `OrderBroken`, `TimingBroken`) instead of a bool, and
the client calls `IFrameSink.Start(int framesPerSecond)` at StreamAccept. `VerifyingSink` checks each frame, in the
order the client decodes it, in three steps; the first that fails names the verdict:

1. **Integrity** — magic, frame number equal to the transport's, version 1, kind 0 to 2, total size equal to the
   length, and every content byte.
2. **Order** — the first verified frame is a key frame; frame numbers rise; a key frame references itself; a delta
   references the last verified frame; a recovery frame references a lower frame number that the sink verified,
   among the last 64 it verified.
3. **Timing** — capture instants rise with frame number, and each lies within 1 µs of `first capture + (frame − first
   frame) × 10⁹ ÷ fps` ns, the grid of section 1.

A frame that is not `Ok` is refused: it does not reach the decoder, counts `decodeFailed` in the delivery classes as a
refusal does today, and counts in its verdict's counter. The client's timeline also compares each verified frame's
capture instant with the capture instant its Timing message carried, converted to nanoseconds the same way, and
counts a difference as `captureMismatch` when both are known at the end of the run. `connect` exits 1 when `corrupt`,
`orderBroken`, `timingBroken` or `captureMismatch` is above zero.

The JSON summary and the harness report (`doment-harness-report/1`, fields added) gain an object `sink` with
`verified` (frames the sink passed) and those four counters, and the report's `stages` gain `transport`: from the
encoded instant to the received instant of each shown frame whose Timing message arrived (Timing is not protected by
error correction, so at 5% loss some frames have none), with `count`, `p50Ns` and `p99Ns` like the other stages. The
sink allocates nothing per frame.

## 8. Errors and limits

`TraceReader.Read` returns a trace or a rejection naming the line, never throws. A trace is rejected when:

| Rule | Reason |
|---|---|
| the file is missing, unreadable or above 16 MiB | `unreadable` |
| line 1 is not the header of section 4, or its version is not 1 | `header` |
| width or height outside 1 to 7,680, fps outside 10 to 120, or bitrate outside 500 to 100,000 | `header-bounds` |
| a frame line with a kind other than `k` or `d`, a size that is not a decimal number, or a bad segment label | `frame` |
| a size of 0 or above `MediaLimits.MaxFrameBytes` | `frame-bytes` |
| segment labels on some frame lines and not others | `segments` |
| no frame lines, or more than 432,000 | `frame-count` |
| a byte that is not UTF-8, a CR, or a line without its LF | `encoding` |

## 9. Tests and the exit-criterion run

New behaviour is tested in-process: the reader, sources, encoder sizes and sink in `Doment.Core.Tests`; the link-model
runs in `TransportScenario` (media transport section 11), which repeat exactly for a seed. Release-build and tool
checks go in `tests/build/media-sources.acceptance.sh`, added to `REPO_SUITES` in `build/ci.sh` after
`media-transport.acceptance.sh`, so both CI scopes run it (`build/ci.sh:196-199`); it runs `trace.sh`
on clips ffmpeg makes during the test, never `record.sh`'s 30 s renders.

**Exit-criterion scenarios.** `tools/harness/desktop-1440p120-loss<0|1|5>.json` and
`tools/harness/game-1440p120-loss<0|1|5>.json`: both nodes' up queues at 1 ms delay and the named random loss,
`listen --content desktop|game --seed 1`, `connect --frames 1200 --fps 120 --size 2560x1440 --refresh 120` with
`--bitrate` and `--max-bitrate` at 30,000 (desktop) or 50,000 (game). The acceptance script runs all six and checks
A13. The bound is on the `transport` stage less the scenario's 1 ms one-way delay. The delivery share counts frames the
sink verified, not frames shown: on the bench a verified frame can still be `replaced` when its arrival slips past
half a refresh on a loaded host (media transport register row 13), which is presentation, not transport.

## 10. Architecture changes

`docs/architecture.md`: the Module map's `Doment.Core` row (the test stream gains content models, traces, replay and
the verifying sink) and `Doment.Simulation` row ("recorded sources when their epic builds them" is replaced: recorded
sources are release code in `Doment.Core.TestStream`); the Media transport "Test stream" paragraph (24-byte header,
`IFrameSizes`, `VerifyingSink`, `MaxSide` 7,680); the commands paragraph (`listen --content`, `--trace`, `--seed`);
the harness report fields (`sink`, stage `transport`); Rules handed to later epics: Encoder control logic keeps
`IFrameSizes` behind its encoder interface, M6 and M7 own real bitstream replay, M7 owns variable capture timing.
Outside it: `docs/third-party-exceptions.md` row B4; `build/ci.sh`'s suite list gains `media-sources.acceptance.sh`;
the script count in `docs/dforge/gates.md` and `tests/build/gates-declared.acceptance.sh`; the M2 register's row 3.

## Acceptance

A1. [test, neg, high] Each rule of section 8's table rejects its malformed trace with its reason and line number and never throws; `listen --trace` with such a file prints `trace <path> line <n>: <reason>` and exits 2, and a well-formed trace is read in full.
A2. [test, high] `trace.sh` on a 2-second clip that ffmpeg encodes during the test writes a trace whose frame count, key flags and sizes equal that clip's `ffprobe -show_packets`; on a clip with B-frames it exits 1 naming the first reordered packet.
A3. [test, medium] The committed desktop trace (2560 × 1440, 120 fps, 30,000 kbit/s) has its median frame at most 5% of the frame budget and its 99th percentile at least 50%; the committed game trace (50,000 kbit/s) has its median from 50% to 110% of the budget. Q: are these the shape bounds desktop and game content must meet?
A4. [test, high] Replaying a trace at its own bitrate gives the recorded size for every frame after the first, which is a key frame; at half that bitrate each size is half, rounded, and at least 24 bytes; no frame exceeds 4 × the budget at the granted maximum bitrate.
A5. [test, high] Under replay, a key-frame request makes the next frame a key frame sized from the trace's key frames, a recovery request makes it a recovery frame sized as the next trace frame, and a recorded key frame played without a request is a delta frame of its recorded size.
A6. [test, high] `ContentModels.Desktop` and `ContentModels.Game` equal what the fitter computes from the committed traces and their segment labels.
A7. [test, medium] Over 36,000 frames with seed 1 at each trace's bitrate, each synthetic model's sizes at p10, p50, p90 and p99 are within 15% of its trace's (relative, or within 200 bytes for sizes under 1,333 bytes). Q: is 15% close enough for a model of the trace?
A8. [test, high] Two synthetic runs with the same seed produce the same sizes and kinds frame for frame; seeds 1 and 2 produce different sequences.
A9. [test, high] Over the link model with no loss, a 1,200-frame run of each source (reference, desktop, game, each committed trace) at 2560 × 1440 and 120 fps ends with `corrupt`, `orderBroken`, `timingBroken` and `captureMismatch` all 0 and every frame presented.
A10. [test, neg, high] The sink refuses and counts a frame with one changed byte (`corrupt`); a frame number not above the last verified, a delta whose reference is not the last verified frame, a recovery frame whose reference was never verified, and a first frame that is not a key frame (`orderBroken`); a capture instant more than 1 µs off its grid slot or not after the previous one (`timingBroken`). None of them reaches the decoder, and `connect` exits 1.
A11. [test, neg, high] A frame whose header capture instant differs from its Timing message's is counted `captureMismatch`, and `connect` exits 1.
A12. [test, high] Over the link model at 120 fps and 2560 × 1440 for 2,400 frames, game content at 50,000 kbit/s and desktop at 30,000 kbit/s: at 0% and 1% random loss at least 99% of frames are presented, at 5% at least 95%; in every run the `transport` stage less the 1 ms one-way delay is at most 8 ms at p50 and 16 ms at p99, and the sink counters are 0.
A13. [test, high] On the bench, each of the six exit-criterion scenarios of section 9 has the sink verify at least 99% of its 1,200 frames at 0% and 1% loss and at least 95% at 5%, its report's `transport` stage less 1 ms is at most 8 ms at p50 and 16 ms at p99, and its sink counters are 0.
A14. [test, high] `listen --content desktop`, `--content game` with `--seed 7`, and `--trace <committed game trace>` each print their `content` line and stream; `--content` with `--trace`, an unknown content name and a seed that is not an unsigned 64-bit number are usage errors (exit 2); with no option `listen` streams `reference`, and the media transport's A27 (`clean` harness scenario) still passes.
A15. [test, high] A 2560 × 1440 StreamRequest is granted; width or height 7,681 is StreamBusy 2 from the host and a usage error (exit 2) in `connect`.
A16. [test, high] The encoder with each `IFrameSizes`, the replay source and the sink allocate no bytes per frame after the first 120 frames of a 1,200-frame run (`GC.GetAllocatedBytesForCurrentThread`).
A17. [test, high] The harness report and the JSON summary carry the `sink` object with `verified` and its four counters and the `transport` stage with `count`, `p50Ns` and `p99Ns`, and `transport` equals send plus receive for every shown frame in a `--report-frames` report.
A18. [demo, high] `tools/media-traces/record-nvenc.sh` and `tools/media-traces/README.md` give the owner's Windows recording command and the conversion step, `docs/third-party-exceptions.md` lists ffmpeg as B4, `docs/architecture.md` records section 10's changes, and the register rows cite the statements above.

## Riskiest assumption

The client decodes frames in an order the sink's reference rule accepts: under loss, recovery and held frames
(media transport section 4), every delta it passes to the sink references the last frame it verified, and every
recovery frame references a frame it verified. If the client can decode a delta after a frame that is not its
reference, A9, A12 and A13 fail on `orderBroken` until the client's decode order is fixed, which is transport work.
Evidence: unverified — the plan's first task verifies it, by running the sink over the existing link-model loss runs
(media transport A7, A8, A9 and A31) before any source is built.

Bench capacity, the other risk, was measured before the plan (2026-12-09, `tools/harness.sh run` on a copy of
`clean.json` with `connect --fps 120 --refresh 120 --bitrate 50000 --max-bitrate 50000`, reference content, 1,200
frames, load average 10 to 13): at 0% loss and no delay, 1,182 of 1,200 shown (18 `replaced`), `send` p50 3.72 ms and
p99 4.08 ms, `receive` p50 0.05 ms and p99 0.96 ms; at 5% loss on both up queues with 1 ms delay, 1,193 shown (1 lost
in the network, 2 `referenceLost`, 4 `replaced`), 980 frames recovered by parity, `send` p50 3.64 ms and p99 4.29 ms,
`receive` p50 1.16 ms and p99 3.13 ms over the 1,110 frames whose Timing arrived. Content-shaped sizes add scene cuts
and scroll bursts that constant sizes do not, so A13 still has to be run.
