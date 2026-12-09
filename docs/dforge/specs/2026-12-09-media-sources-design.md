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
7. **Spec review** (2026-12-09). U1, which frames the latency percentiles count: **"Every verified frame
   (Recommended)"** — every frame the sink verified whose Timing arrived, shown or `replaced` (section 7). U2, what the
   named bitrates fix: **"The send target (Recommended)"** (section 9). A3 and A7 answered **"Right"**. Approval:
   **"Approve and run unattended"**.

Finish: merge

Worktree: in-place

## 1. Scope

This epic delivers R25 and R26 and runs M2's exit-criterion stream: content-shaped frame sizes from a synthetic model
and from recorded traces, a sink that checks every received frame's bytes, reference order and capture timing, the
1440p120 bench scenarios at 0%, 1% and 5% loss with the owner's 8 ms p50 and 16 ms p99 transport bound, and the
recording tools that make traces.

Out of scope, each with its owner: real bitstream bytes for decoder tests (M6 Video bitstream parsers, M7 Client
decode); the encoder request API (Encoder control logic, R28, which replaces `EncoderRequest`); live statistics
(Statistics and diagnostics, R29); variable capture timing from a real desktop capture (M7 Screen capture); the owner's
NVENC traces (media-sources register row 4, deferred).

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

The limit and format changes rewrite closed epics' tests: the statements that expect width or height 257 refused
(`tests/Doment.Host.Tests/walking-skeleton.acceptance.cs:328-347`,
`tests/Doment.Protocol.Tests/walking-skeleton.acceptance.cs:271-275`, `StreamParametersTests.cs:26-28`,
`HostEndpointTests.cs:234`, `ReferenceEncoderTests.cs:22`) and the fixtures section 7 moves to the 24-byte header. As
in media transport section 2, the plan lists every acceptance file of a closed epic it rewrites, and a rewritten
statement keeps its identifier (257 becomes 7,681).

## 4. Traces and recording

A trace is a UTF-8 text file with LF line ends. Line 1 is the header:

`doment-trace 1 <content> <width>x<height> <fps> <bitrate kbps> <encoder>`

`<content>` and `<encoder>` match `[a-z0-9-]{1,32}`. Every further line is one frame in encode order:

`<k|d> <bytes> [<segment>]`

`k` is a key frame, `d` any other; `<segment>` (`[a-z0-9-]{1,32}`) names the activity the recorder was showing and is
present on every frame line or on none. The limits and rejections are in section 8. A 30 s trace at 120 fps is 3,600
lines, about 50 KB.

**Recording on this host** (`tools/media-traces/record.sh <desktop|game> --out <trace>`): ffmpeg renders 30 s of
2560 × 1440 at 120 fps from `lavfi` sources and encodes it with libx264 into Matroska (`-preset veryfast -tune zerolatency -bf 0`,
one key frame at the start, x264's scene-cut key frames off so that `cut` frames are `d` lines, CBR with `-b:v` and `-maxrate` at the content's bitrate and `-bufsize` of four frame
intervals), then calls `trace.sh`. A one-frame buffer was measured to cap every frame, the key frame included, at
exactly one budget (2026-12-09, 2 s of `mandelbrot` with noise at 50,000 kbit/s: key 1.0 ×, deltas 1.0 ×); a
four-frame buffer gave a key frame of 2.73 × and deltas up to 1.32 ×. Four frames matches the 4 × key-frame bound the
ring slots already assume (media transport section 4), so traces carry key-frame and scene-change bursts. The script writes the segment
label of each frame from its own timeline.

- Desktop (30,000 kbit/s): still desktop 10 s (`still`), typing a few characters a second into a text area 6 s
  (`typing`), scrolling a page of text at 120 Hz 5 s (`scroll`), dragging a window across the screen 4 s (`drag`), a
  640 × 360 moving-picture window 5 s (`video`). Still and typing are more than half the frames, so the median is a
  small frame.
- Game (50,000 kbit/s): full-screen motion over detailed texture (`motion`) with a hard scene change every 5 s; the
  frame after a change is labelled `cut`.

The exact filter graphs are the plan's; A3 bounds what they must produce. Synthetic content is not a real desktop or
game, which is why media-sources register row 4 keeps the owner's recordings open.

**Converting any recording** (`tools/media-traces/trace.sh <encoded file> --content <label> --encoder <label> --fps
<n> --bitrate <kbps> --out <trace> [--segments <file>]`): reads `ffprobe -select_streams v:0 -show_packets` (size,
key flag, pts, dts) and writes the trace; width and height come from ffprobe's stream entry, and the frame rate from
`--fps` (10 to 120), never from the container, whose timebase may not hold 8.33 ms exactly. `record.sh` passes
`--encoder x264`; the README tells the owner `--encoder nvenc`. The `--segments` file holds one label per line, one
line per packet; a different line count exits 1. `trace.sh` exits 1 naming the first packet with no pts or dts, and
the first packet whose pts order differs from its dts order (a reordered stream, such as one with B-frames, has no
single send order). Whether ffprobe reports pts and dts for a raw H.264 stream is unverified; the plan's `trace.sh`
task checks it, and A2 keeps its raw-stream clip only if it does.

**The owner's recordings** (`tools/media-traces/record-nvenc.sh <desktop|game> --bitrate <kbps> --out <file.mkv>`,
run in Git Bash on the owner's Windows machine): records 30 s with ffmpeg `ddagrab` at 120 fps into `h264_nvenc`
(low-latency CBR, a buffer of four frame intervals as `record.sh` uses, no B-frames, 2560 × 1440) into Matroska. This host cannot run it (no Windows, no NVENC), so
it is checked by reading (A18); `tools/media-traces/README.md` gives its use and the conversion step that turns its
output into a trace for media-sources register row 4.

The committed traces are `tools/media-traces/desktop-1440p120.trace` and `tools/media-traces/game-1440p120.trace`.
ffmpeg is build-and-test-only tool B4 in `docs/third-party-exceptions.md` (LGPL-2.1-or-later, GPL-2.0-or-later with
libx264; approved 2026-12-09 through decision 2); no shipped binary invokes it.

## 5. Synthetic source

A `ContentModel` is a set of activity states, each with:

- a relative-size distribution: fourteen quantiles of size ÷ budget (p0, p10, …, p90, p99, p99.5, p99.9, p100 —
  fourteen values, sampled by inverse transform with linear interpolation between them; owner ruling t13-a7,
  2026-12-10, added p99.5 and p99.9 so that a state whose top 1% holds one outlier frame meets A7 whatever the seed);
- a mean dwell in frames (each visit lasts a real number of frames drawn uniformly from 50% (inclusive) to 150%
  (exclusive) of that mean, rounded half up, at least 1; a mean of 1 therefore always gives 1);
- the probability of moving to each other state when the dwell ends.

A model starts in the state of its trace's first frame. With the bounded dwell, one pass through the desktop states ends
within 5,400 frames and `video` is entered by frame 4,500 whatever the seed, and the game model produces a `cut`
within 900 frames.

Draws come from one SplitMix64 stream seeded by `--seed`, so a seed and a sequence of `Next` calls give the same sizes.
`Next(Key, budget)` returns the model's key size (the mean size ÷ budget of the trace's key frames, fitted, times the
budget, and at least the budget) and advances the state by one frame without drawing a size; `Recovery` and `Delta` draw a size from the
current state and advance it by one frame. Either way a key frame takes the place of one frame of content, as it does
in replay (section 6).

`ContentModels.Desktop` has the states `still`, `typing`, `scroll`, `drag` and `video`; `ContentModels.Game` has
`motion` and `cut` (`cut` has a dwell of one frame). Their numbers are fitted from the committed traces: each state's
quantiles from the `d` frames carrying its segment label (`k` frames count toward the dwell and the key size only), its dwell from the mean run length of the label, runs counted in file order and not joined across the wrap; its
transitions from the label changes, counted cyclically (the frame after the last is the first, as replay wraps), so
every state has an exit. The fitter is test code (`ContentModelFitTests` in `Doment.Core.Tests`), which
fails when the committed `ContentModels` data differs from what it computes and prints the data that would match.

## 6. Replay source

`TraceReplay` plays a trace from its first frame, wrapping to the first frame after the last. Scale = budget ÷ the
trace's own budget (its bitrate × 125 ÷ its frame rate), so the stream's frame rate need not equal the trace's, and a
desktop trace played with the encoder's target at its recorded bitrate reproduces its small still frames.

- **Delta** (no request): the next trace frame's size × scale, whatever its recorded kind; a recorded key frame
  played without a request is a delta of its recorded size.
- **Key** (requested, or the first frame): the trace's key frame sizes in turn × scale, at least the budget; the trace
  position advances by one.
- **Recovery**: the next trace frame's size × scale.

Every size is rounded to the nearest byte, then clamped as section 3 says. The trace is read once at start and replay
allocates nothing per frame. Each session starts from trace frame 1, and a synthetic source from its seed.

Two simplifications are deliberate: a recovery frame is sized like the delta it replaces, although a real one carries
more residual; and scaling is linear, so still frames shrink with the bitrate where a real encoder keeps a near-fixed
overhead.

**Commands.** `listen --content reference|desktop|game` (default `reference`, today's behaviour), `--trace <path>`
(exclusive with `--content`), `--seed <n>` (an unsigned 64-bit number, default 1; only `desktop` and `game` use it, and it is accepted and ignored
with `--trace` or `--content reference`).
`listen` prints `content reference`, `content <desktop|game> seed <n>` or `content trace <content label> frames <n>`
once at start. A conflicting or unknown option is a usage error (exit 2); an unreadable or malformed trace prints `trace <path>
line <n>: <reason>` (or `trace <path>: <reason>` for a file error) and exits 2. Simulation builds take the same
options.

## 7. Frame format and verifying sink (R26)

The test-stream frame header grows to 24 bytes: magic `D` `R`, frame u32, reference u32, kind u8, total size u32,
format version u8 (1), capture instant i64 (the host clock's capture timestamp in nanoseconds), all big-endian;
content is SplitMix64 seeded by frame, reference, kind and capture instant. The minimum frame is 24 bytes.
`ReferenceFrames.Write` takes the capture instant, and `TestDecoder` verifies the new format.

`IFrameSink.Frame` returns a `FrameVerdict` (`Ok`, `Corrupt`, `OrderBroken`, `TimingBroken`) instead of a bool, and
the client calls `IFrameSink.Start(int framesPerSecond)` at StreamAccept. `VerifyingSink` takes the checks it runs:
`All`, which every command builds, or `Integrity`, for test fixtures that hand-build frames to exercise something other
than order and timing (about 20 test hosts and call sites build self-referencing key frames or arbitrary references
with no capture grid, for example `tests/Doment.Host.Tests/FakeMediaLink.cs:69`); the plan lists each fixture it
gives `Integrity`, and a fixture that streams from `ReferenceEncoder` keeps `All`. `VerifyingSink` checks each frame, in the
order the client decodes it, in three steps; the first that fails names the verdict. R26's "every received frame" is
every frame the client hands to decode; a complete frame whose reference was lost is counted `referenceLost` and is not
checked.

1. **Integrity** — magic, frame number equal to the transport's, version 1, kind 0 to 2, total size equal to the
   length, and every content byte.
2. **Order** — the first verified frame is a key frame; frame numbers rise; a key frame references itself; a delta
   references the last verified frame; a recovery frame references a lower frame number that the sink verified,
   among the last 64 it verified.
3. **Timing** — capture instants rise with frame number, and each lies within 1 µs of `first capture + (frame − first
   frame) × 10⁹ ÷ fps` ns, the grid of section 1.

A frame that is not `Ok` is refused: it does not reach the decoder, counts `decodeFailed` in the delivery classes as a
refusal does today, and counts in its verdict's counter. Its per-frame class in `--report-frames` is the verdict
(`corrupt`, `orderBroken`, `timingBroken`). The sink keeps the first refusal (frame number, the rule that failed, the
expected and actual values) and `connect` prints it once on standard error as `sink refused frame <n> <rule> expected
<x> actual <y>` and as `firstRefusal` in the JSON summary; a format version other than 1 is rule `version`, not a
content error. The client's timeline also compares each verified frame's
capture instant with the capture instant its Timing message carried, converted to nanoseconds the same way, and
counts a difference as `captureMismatch` when both are known at the end of the run. `connect` exits 1 when `corrupt`,
`orderBroken`, `timingBroken` or `captureMismatch` is above zero. The JSON summary's existing top-level `corrupt` stays
and equals `sink.corrupt`.

The JSON summary and the harness report (`doment-harness-report/1`, fields added) gain an object `sink` with
`verified` (frames the sink passed) and those four counters, and the report's `stages` gain `encodedToReceived` (named so to stay apart from the report's existing top-level `transport`
field): from the encoded instant to the received instant of each frame the sink verified whose Timing message arrived, shown
or `replaced` (review U1, decision 7) (Timing is not protected by
error correction, so at 5% loss some frames have none), with `count`, `p50Ns` and `p99Ns` like the other stages. The
sink allocates nothing per frame.

## 8. Errors and limits

`TraceReader.Read` returns a trace or a rejection, never throws. Lines are checked in file order and the first failing
line is the rejection, `encoding` before the line's own rule; the file-level rules come after the last line. A trace
is rejected when:

| Rule | Reason | Line named |
|---|---|---|
| the file is missing, unreadable or above 32 MiB | `unreadable` | none |
| line 1 is not the header of section 4, or its version is not 1 | `header` | 1 |
| width or height outside 1 to 7,680, fps outside 10 to 120, or bitrate outside 500 to 100,000 | `header-bounds` | 1 |
| a frame line with a kind other than `k` or `d`, a size that is not a decimal number, or a bad segment label | `frame` | its line |
| a decimal size of 0 or above `MediaLimits.MaxFrameBytes`, whatever its digit count | `frame-bytes` | its line |
| segment labels on some frame lines and not others | `segments` | the first frame line whose label presence differs from line 2's |
| more than 432,000 frame lines | `frame-count` | 432,002 |
| no frame lines | `frame-count` | none |
| no `k` frame line | `no-key` | none |
| a byte that is not UTF-8, a CR, or a line without its LF | `encoding` | its line |

A rejection with a line prints `trace <path> line <n>: <reason>`; one without prints `trace <path>: <reason>`.

## 9. Tests and the exit-criterion run

New behaviour is tested in-process: the reader, sources, encoder sizes and sink in `Doment.Core.Tests`; the link-model
runs in `TransportScenario` (media transport section 11), which repeat exactly for a seed. Release-build and tool
checks go in `tests/build/media-sources.acceptance.sh`, added to `REPO_SUITES` in `build/ci.sh` after
`media-transport.acceptance.sh`, so both CI scopes run it (`build/ci.sh:196-199`); it runs `trace.sh`
on clips ffmpeg makes during the test, never `record.sh`'s 30 s renders.

`media-sources.acceptance.sh` first fails with `ffmpeg missing on the runner` when `ffmpeg` or `ffprobe` is absent,
or names `libx264` when ffmpeg lacks that encoder, and `build/ci.sh verify` gains `ffmpeg:ffmpeg` and
`ffprobe:ffmpeg` in its tool list (`build/ci.sh:73-74`). From the first push that carries the `verify` change, every
CI job fails on a runner without ffmpeg, so the owner's step of adding ffmpeg to ghr's managed packages on the runner
host is a named owner action in the plan, placed before that push.

**Exit-criterion scenarios.** `tools/harness/desktop-1440p120-loss<0|1|5>.json` and
`tools/harness/game-1440p120-loss<0|1|5>.json`: both nodes' up queues at 1 ms delay and the named random loss,
`listen --content desktop|game --seed 1`, `connect --frames <5400 desktop, 1200 game> --fps 120 --size 2560x1440
--refresh 120` with `--bitrate` and `--max-bitrate` at 30,000 (desktop) or 50,000 (game). The bound is on the
`encodedToReceived` stage less the scenario's 1 ms one-way delay. Desktop runs 5,400 frames (45 s) so that one pass
through its states fits (section 5). The three desktop scenario files set `timeoutSeconds` to 120; the game files keep
the bench's default 60 (`tools/Doment.Bench/Scenario.cs:73`).

The named bitrate is the send target (media transport section 11's convention, review U2, decision 7): `--bitrate` and
`--max-bitrate` equal cap what the controller sends, and the encoder's target is what fits under it after parity and
envelopes (`HostTransport.cs:364-381`, `Packetiser.cs:84-102`), about 43,000 kbit/s for the 50,000 runs at 0% and 1%
loss and about 40,000 at 5% (inference from r = 0.10 and 0.20). Trace sizes scale to that encoder target.

The repository keeps wall-clock bounds out of gating CI: the ghr runners miss them under their 3-CPU quota, and CI runs
them in the reported `timing` step (`build/ci.sh:112-116`, `:190`; bench register row 36). So the gating proof of the
8 ms and 16 ms bound is A12, on the virtual clock; A13 is the M2 exit-criterion record. The acceptance script runs the
six scenarios and always checks their functional parts (each run completes, sink counters 0, the report carries
`sink` and `encodedToReceived`); it reads `DOMENT_CHECK_TIMING_TESTS` into a variable of its own before the `unset` line every acceptance script
carries (`tests/build/ci-pushed-branches.acceptance.sh:595-607`), and checks A13's delivery shares and percentiles
when it was unset or `run`, as on a local run; under `skip` (every gating CI step) it prints them as a `::notice::`
instead. Whether a 3-CPU runner completes the 30,000 and 50,000 kbit/s runs is unverified; a run that does not complete
there becomes a register row with a floor, as media transport rows 10 and 11 did, not a removed check. A13 is
recorded by a local run on this host: the plan's last task writes its numbers into the M2 register's row 3, and the
milestone close runs it again. The delivery share counts frames the
sink verified, not frames shown: on the bench a verified frame can still be `replaced` when its arrival slips past
half a refresh on a loaded host (media transport register row 13), which is presentation, not transport.

## 10. Architecture changes

`docs/architecture.md`: the Module map's `Doment.Core` row (the test stream gains content models, traces, replay and
the verifying sink) and `Doment.Simulation` row ("recorded sources when their epic builds them" is replaced: recorded
sources are release code in `Doment.Core.TestStream`); the Media transport "Test stream" paragraph (24-byte header,
`IFrameSizes`, `VerifyingSink`, `MaxSide` 7,680); the commands paragraph (`listen --content`, `--trace`, `--seed`);
the harness report fields (`sink`, stage `encodedToReceived`); the Runners paragraph's package list (`:950`) and the
`build/ci.sh` section (`:984-989`: "nine scripts", the list, "its last five under `quick`"); Rules handed to later epics: Encoder control logic keeps
`IFrameSizes` behind its encoder interface and re-bases `VerifyingSink`'s grid when a frame-rate request changes the
rate mid-stream; M6 and M7 own real bitstream replay; M7 owns variable capture timing and the trace format version
that records it.
Outside it: `docs/third-party-exceptions.md` row B4; `build/ci.sh verify`'s tool list (ffmpeg, ffprobe) and what
mirrors it: `CI_TOOLS` and the package map of `tests/build/ci-pushed-branches.acceptance.sh` (`:83`, `:311-318`),
`CI_TOOLS` of `tests/build/network-test-bench.acceptance.sh:90` and the tool loop of
`tests/build/ci-pushed-branches.qa.acceptance.sh:678`; `build/ci.sh`'s suite list gains `media-sources.acceptance.sh`;
the script count in `docs/dforge/gates.md`; the M2 register's row 3.

## Acceptance

A1. [test, neg, high] Each rule of section 8's table rejects its malformed trace with its reason, and its line number where section 8 gives one, and never throws; `listen --trace` with such a file prints `trace <path> line <n>: <reason>` and exits 2, and a well-formed trace is read in full.
A2. [test, high] `trace.sh` on a 2-second clip that ffmpeg encodes during the test, once as a raw H.264 stream and once as 120 fps Matroska muxed as `record-nvenc.sh` muxes, writes a trace whose frame count, key flags and sizes equal that clip's `ffprobe -show_packets`; on a clip with B-frames it exits 1 naming the first reordered packet.
A3. [test, confirmed] The committed desktop trace (2560 × 1440, 120 fps, 30,000 kbit/s) has its median frame at most 5% of the frame budget and its 99th percentile at least 50%; the committed game trace (50,000 kbit/s) has its median from 50% to 110% of the budget; in both traces the key frame is at least 2 × the budget and no frame exceeds 4 ×, and every `cut` frame of the game trace is at least 1.5 × the budget.
A4. [test, high] Replaying a trace at its own bitrate gives the recorded size for every frame after the first, which is a key frame; at half that bitrate each size is half, rounded, and at least 24 bytes; no frame exceeds 4 × the budget at the granted maximum bitrate.
A5. [test, high] Under replay, a key-frame request makes the next frame a key frame sized from the trace's key frames, a recovery request makes it a recovery frame sized as the next trace frame, and a recorded key frame played without a request is a delta frame of its recorded size.
A6. [test, high] `ContentModels.Desktop` and `ContentModels.Game` equal what the fitter computes from the committed traces and their segment labels.
A7. [test, confirmed] Over 432,000 frames with seed 1 at each trace's bitrate, the sizes each state draws are within 15% of the trace frames carrying that state's label at p10, p50, p90 and p99 (relative, or within 200 bytes for sizes under 1,333 bytes), key frames left out on both sides, and each state's share of frames is within 5 percentage points of its share of the trace.
A8. [test, high] Two synthetic runs with the same seed produce the same sizes and kinds frame for frame; seeds 1 and 2 produce different sequences; with seed 1, `ContentModels.Desktop` enters all five states within 5,400 frames and `ContentModels.Game` yields a `cut` within 1,200.
A9. [test, high] Over the link model with no loss, at 2560 × 1440 and 120 fps with `--bitrate` and `--max-bitrate` at each content's bitrate (reference at 50,000), a run of each source (5,400 frames of synthetic desktop, 3,600 of each committed trace, 1,200 of reference and of synthetic game) ends with `corrupt`, `orderBroken`, `timingBroken` and `captureMismatch` all 0 and `lostInNetwork`, `referenceLost` and `decodeFailed` 0; frames skipped for congestion are allowed and counted.
A10. [test, neg, high] The sink refuses and counts a frame with one changed byte (`corrupt`); a frame number not above the last verified, a delta whose reference is not the last verified frame, a recovery frame whose reference was never verified, and a first frame that is not a key frame (`orderBroken`); a capture instant more than 1 µs off its grid slot or not after the previous one (`timingBroken`). None of them reaches the decoder, and `connect` exits 1.
A11. [test, neg, high] A frame whose header capture instant differs from its Timing message's is counted `captureMismatch`, and `connect` exits 1.
A12. [test, high] Over the link model at 120 fps and 2560 × 1440, with `ContentModels.Game` (seed 1) and the game trace's replay, each 2,400 frames at 50,000 kbit/s, and `ContentModels.Desktop` (seed 1) and the desktop trace's replay, each 5,400 frames at 30,000 kbit/s, each at 0%, 1% and 5% random loss (twelve runs): at 0% and 1% at least 99% of frames are presented, at 5% at least 95%; in every run, over every presented frame, the instant the client could decode it less its encoded instant (a list `TransportScenario` records, equal to its `CaptureToReceive` because its encoder takes no virtual time), less the 1 ms one-way delay, is at most 8 ms at p50 and 16 ms at p99, and the sink counters are 0. This is the gating proof of the transport bound (section 9).
A13. [test, high] On the bench, each of the six exit-criterion scenarios of section 9 has the sink verify at least 99% of its frames at 0% and 1% loss and at least 95% at 5%, its report's `encodedToReceived` stage less 1 ms is at most 8 ms at p50 and 16 ms at p99, and its sink counters are 0, in a local run on this host recorded in the M2 register's row 3 (section 9: gating CI checks only the functional parts).
A14. [test, high] `listen --content desktop`, `--content game` with `--seed 7`, and `--trace <committed game trace>` each print their `content` line and stream; `--content` with `--trace`, an unknown content name and a seed that is not an unsigned 64-bit number are usage errors (exit 2); with no option `listen` streams `reference`, and the media transport's A27 (`clean` harness scenario) still passes.
A15. [test, high] A 2560 × 1440 StreamRequest is granted; width or height 7,681 is StreamBusy 2 from the host and a usage error (exit 2) in `connect`.
A16. [test, high] The encoder with each `IFrameSizes`, the replay source and the sink allocate no bytes per frame after the first 120 frames of a 1,200-frame run (5,400 frames for `ContentModels.Desktop` and for the desktop trace's replay, so a state change and the replay's wrap are measured) (`GC.GetAllocatedBytesForCurrentThread`).
A17. [test, high] The harness report and the JSON summary carry the `sink` object with `verified` and its four counters and the `encodedToReceived` stage with `count`, `p50Ns` and `p99Ns`; `encodedToReceived` equals send plus receive for every shown frame in a `--report-frames` report; a refused frame's per-frame class is its verdict, and `connect` prints the first refusal with its frame number and rule.
A18. [demo, high] `tools/media-traces/record-nvenc.sh` and `tools/media-traces/README.md` give the owner's Windows recording command and the conversion step, `docs/third-party-exceptions.md` lists ffmpeg as B4, `docs/architecture.md` records section 10's changes, and the register rows cite the statements above.
A19. [test, neg, high] A synthetic model whose fitted states run in a line keeps cycling through every state over 36,000 frames, and a trace with no key frame is rejected `no-key` before `listen` streams.

## Riskiest assumption

The client decodes frames in an order the sink's reference rule accepts: under loss, recovery and held frames
(media transport section 4), every delta it passes to the sink references the last frame it verified, and every
recovery frame references a frame it verified. If the client can decode a delta after a frame that is not its
reference, A9, A12 and A13 fail on `orderBroken` until the client's decode order is fixed, which is transport work.
Evidence: unverified — the plan's first task verifies it, by running the sink over the existing link-model loss runs
(media transport A7, A8, A9 and A31) before any source is built. If it finds the client handing the sink a frame out
of reference order, work stops and the finding goes to the owner as a media-transport register row; the Order rule is
not loosened and the client's decode order is not changed here without that ruling. If A12 misses the bound or a
delivery share, the same applies: media transport's constants move only through a recorded ruling (its section 6),
and the traces, models and seed are not changed to pass.

Bench capacity, the other risk, was measured before the plan (2026-12-09, `tools/harness.sh run` on a copy of
`clean.json` with `connect --fps 120 --refresh 120 --bitrate 50000 --max-bitrate 50000`, reference content, 1,200
frames, load average 10 to 13): at 0% loss and no delay, 1,182 of 1,200 shown (18 `replaced`), `send` p50 3.72 ms and
p99 4.08 ms, `receive` p50 0.05 ms and p99 0.96 ms; at 5% loss on both up queues with 1 ms delay, 1,193 shown (1 lost
in the network, 2 `referenceLost`, 4 `replaced`), 980 frames recovered by parity, `send` p50 3.64 ms and p99 4.29 ms,
`receive` p50 1.16 ms and p99 3.13 ms over the 1,110 frames whose Timing arrived. Content-shaped sizes add scene-change
and scroll bursts above one budget (with the four-frame buffer of section 4) where reference content has every delta
at exactly one budget, so A13 still has to be run.

## Critic findings

From `.dforge/critic-2026-12-09-media-sources-design-report.md` (0 Blocker, 3 High, 7 Medium, 6 Nit):

- High, A13 puts wall-clock percentiles in a gating CI suite — fixed: A12 on the virtual clock is the gating proof;
  the acceptance script checks A13's shares and percentiles only on local runs and reports them as a notice under CI's
  `DOMENT_CHECK_TIMING_TESTS=skip`; A13 is recorded by a local run in the M2 register's row 3 and rerun at the
  milestone close (section 9; A12, A13).
- High, CI needs ffmpeg and nothing checks for it — fixed: `build/ci.sh verify` lists ffmpeg and ffprobe, the script
  fails first with `ffmpeg missing on the runner`, and the owner adds the package to ghr's runner host (sections 9,
  10).
- High, a one-frame buffer removes every burst — confirmed by measurement (key 1.0 × budget) and fixed: recordings use
  a four-frame buffer (key 2.73 × measured), A3 bounds the key frame at 2 × or more and every frame at 4 × or less, and
  the synthetic key size is fitted from the trace's key frames (sections 4, 5; A3; Riskiest assumption).
- Medium, fitted transitions are degenerate and the last state has no exit — fixed: transitions are counted
  cyclically (section 5; A19).
- Medium, a trace with no key frame — fixed: rejected `no-key` (section 8; A19).
- Medium, the frame-rate source of `trace.sh` and the untestable owner recording — fixed: `--fps` on the command line,
  and A2 converts a 120 fps Matroska clip muxed as `record-nvenc.sh` muxes (section 4; A2).
- Medium, hand-built test frames break under the new header and rules — fixed: `ReferenceFrames.Write` takes the
  capture instant, `TestDecoder` moves to the new format, and `VerifyingSink` has an `Integrity` mode for fixtures,
  each listed by the plan (section 7).
- Medium, a frame-rate change mid-stream would break the timing rule — answered: handed to Encoder control logic,
  which re-bases the grid (section 10).
- Medium, a refusal leaves no detail — fixed: the per-frame class is the verdict and the first refusal is printed with
  its frame, rule and values; a version mismatch is rule `version` (section 7; A17).
- Medium, the trace format drops recorded timing — answered, design stands: every source captures on the grid
  (section 1), so a timing column would be written and never read; the header carries a format version, and M7, which
  owns variable capture timing, adds it as version 2 (section 10).
- Nit, A3's desktop median against the script's proportions — fixed: still and typing are 16 of 30 s (section 4).
- Nit, stage `transport` collides with the top-level `transport` field — fixed: `encodedToReceived` (section 7).
- Nit, "register row 4" is ambiguous — fixed: "media-sources register row 4".
- Nit, recovery frames sized like deltas, and linear scaling of still frames — stated as deliberate simplifications
  (section 6).
- Nit, whether a session restarts the seed and trace — fixed: each session starts from trace frame 1 and the seed
  (section 6).

## Review rulings

From `.dforge/spec-review-2026-12-09-media-sources-design-1-report.md` (24 rulings; U1 and U2 go to the owner):

- R25 — met once F1, F3 and F13 are applied. R26 — met; F16 defines "every received frame".
- M2 exit criterion — the game half met; the desktop half needed F1; F4 and F6 make the gating statements checkable.
- Decisions 1, 2, 5, 6 — met as written; decision 3 met word for word, which U1 questions; decision 4 met under media
  transport section 11's convention, which U2 questions.
- Critic High answers (gating, ffmpeg, buffer) — sound; completed by F7, F8 and F9. Critic Medium "trace timing" —
  the answer holds.
- F1 [High] desktop runs shorter than the first state — model starts in the trace's first state, bounded uniform
  dwell, desktop runs 5,400 frames, A8 checks every state is entered (sections 5, 9; A8, A9, A12, A13).
- F2 A7 compares per-state quantiles and state shares over 432,000 frames (A7).
- F3 the fit leaves key frames out of state quantiles (section 5).
- F4 A12 names its sources and measures decodable-instant less encoded instant in `TransportScenario` (A12).
- F5 the named bitrate is the send target; the encoder target and trace scaling follow (section 9).
- F6 A9 names its bitrates and allows congestion skips (A9).
- F7 the script reads `DOMENT_CHECK_TIMING_TESTS` before its `unset` line; a runner miss becomes a floor row (section 9).
- F8 the mirrors of `verify`'s tool list and the architecture record's CI paragraphs join the change list; the owner's
  package step comes before the `verify` push (sections 9, 10).
- F9 scene-cut key frames off, A3 bounds `cut` frames at 1.5 × or more (section 4; A3).
- F10 section 10 names the stage `encodedToReceived`.
- F11 section 8 states which rejections name a line and the check order (section 8; A1).
- F12 `trace.sh` takes `--encoder`, reads width and height from ffprobe, defines `--segments`, rejects packets without
  pts or dts; `record.sh` writes Matroska (section 4).
- F13 replay scales by budget ratio, so the frame rate need not match (section 6).
- F14 closed epics' tests rewritten under media transport section 2's rule (section 3).
- F15 a miss in the first task or in A12 goes to the owner; nothing is loosened to pass (Riskiest assumption).
- F16 small definitions: R26's "received", `--seed` ignored where unused, top-level `corrupt` kept, 32 MiB file limit
  (sections 6, 7, 8).
- Round 2 (`.dforge/spec-review-2026-12-09-media-sources-design-2-report.md`, 12 rulings): F1 closed. The drawn dwell
  is rounded half up, not its bounds; run lengths are not joined across the wrap; A12's replay runs carry the frame
  counts of their content; the desktop scenario files set `timeoutSeconds` 120; A16 runs 5,400 frames for desktop.
