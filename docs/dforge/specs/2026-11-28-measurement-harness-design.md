# Measurement harness — design

**Execution strategy:** sequential — inline execution
**Depth:** full — new-subsystem

## Decisions

1. **Flow.** Asked: fast mode, fast mode for the session, or the full dforge flow. Answer: **"Full dforge flow
   (Recommended)"**.
2. **Clock offset.** Asked: whether the harness estimates and tracks the host-client clock offset now, or compares raw
   ticks on one host and leaves offset tracking to the first epic that measures across two machines (M7). Answer:
   **"Build offset tracking now (Recommended)"**: timestamped probes during the session, the lowest round trip kept,
   re-estimated every second to follow drift, tested on the bench by giving one node a known clock offset through a
   Linux time namespace.
3. **Stamp path.** Asked: whether the host's stage timestamps reach the client on the wire, per frame, or each side
   writes a timeline file that the harness joins after the run. Answer: **"On the wire, per frame (Recommended)"**: one
   Timing datagram after each frame's last fragment; a lost one leaves that frame untimed, and is counted.
4. **Delivery model.** Asked: a display refresh model in the simulated presenter, or a deadline model with immediate
   presentation. Answer: **"Display refresh model (Recommended)"**: the presenter shows the newest decoded frame at each
   refresh; a frame is on time if shown at the first refresh after it was due, late if shown at a later one, dropped
   if never shown; a refresh that repeats the previous refresh's frame while the stream runs is duplicated; end-to-end
   latency runs from capture to the refresh that showed the frame.
5. **Approach.** Asked: (A) the frame timeline, offset tracking, delivery classification and percentiles in
   `Doment.Core`, with `doment connect --report` writing the report and a thin `tools/harness.sh` runner; (B) a
   separate `tools/Doment.Harness` executable that reads raw per-frame records; (C) end-to-end tests only. Answer:
   **"A: Core stats, thin runner (Recommended)"**.
6. **A1's tolerance.** Asked at the spec review: 2 ms above each injected delay, with `receive` from 9.5 ms and its
   upper bound confirmed by the plan's first task. Answer: **"Right"**.
7. **A3's bound.** Asked at the spec review: `maxBoundNs` at most 2 ms, provisional on the first-task measurement.
   Answer: **"Right"**.
8. **A18's bar.** Asked at the spec review: 99% on time; at most 1% `replaced` from the anchor on; at most 1% of
   captured frames lost elsewhere. Answer: **"Right"**.
9. **A20's budget.** Asked at the spec review: 420 s for `build/check.sh test`, 120 s for `Doment.EndToEnd.Tests`.
   Answer: **"Right"**. Amended 2026-11-29 (owner, amendment A12 in `docs/dforge/reviews/2026-11-28-measurement-harness.md`):
   240 s for `Doment.EndToEnd.Tests`.

Finish: merge

Worktree: in-place

Approaches weighed: B keeps statistics out of the product, but R29 (M2) would then rewrite them in `Doment.Core`, and
M7 would need a build-only tool on the Windows client. C leaves nothing a person can run to get a report, which R12
asks for.

## 1. Goal and scope

R12: Every frame carries timestamps for each stage it passes (capture, encode, send, receive, decode, present); the
harness reports p50 and p99 per stage and end to end without a camera, and writes a machine-readable report.

R13: The harness measures frame delivery (late, dropped and duplicated frames) over a timed run.

The M1 exit asks that "the measurement harness reports its latency" for the walking skeleton. The same code measures
SM1 to SM3 from M7 on two Windows machines, so the offset between two clocks is handled now (decision 2), and the
report is produced by the client, not by the bench (decision 5).

The epic also carries what `docs/architecture.md` hands it: it declares `IVideoEncoder`, `IVideoDecoder` and
`IFramePresenter` with simulated implementations and one contract suite each (seam rule 6); it puts `IVideoEncoder`
where the media worker reads pixels back, which ends seam rule 1's exception; and it stamps the stages through
`IMonotonicClock` (seam rule 2), with the stage timestamps in the ring slot header (Worker link contract).

In scope: the three seam signatures and their simulated implementations; the capture timestamp on `CapturedFrame`;
stage timestamps in the in-process ring; three version 0 message types (Timing, Probe, ProbeReply); clock offset
tracking; the frame timeline, the delivery classification, percentiles and the report in `Doment.Core`; the client's
decode and present path; new `listen` and `connect` options in simulation builds; a per-node clock offset in the
bench; `tools/harness.sh` and its scenarios; tests and the architecture record.

Out of scope: real encoders, decoders and presenters (M7); encoder control, partial-frame slots and variable frame
sizes (M2 "Encoder control logic", R25); bitstream parsing (M6); pacing modes (M6, R74); live statistics in a user
interface and the diagnostic bundle (M2 "Statistics and diagnostics", R29-R30); the cross-process slot timestamps (M2
"Local worker link", R176); a latency gate (gates.md: SM1 to SM3 apply from M7); the sharpness measurement (M9, R120);
any of this in a release binary.

## 2. Where it stands (checked 2026-11-28)

- The walking skeleton is complete (`docs/dforge/plans/2026-11-27-walking-skeleton.md`). Its media worker reads pixels
  through `IPixelReadback` into a `MediaRing` slot and refuses a capture without it (`src/Doment.Worker/MediaWorker.cs`,
  `Open`); a lease carries a frame number, a length and the first and last flags, no time
  (`src/Doment.Worker/MediaRing.cs`, `RingLease`).
- `CapturedFrame(long Sequence, int Width, int Height, IFrameSurface Surface)` carries no time
  (`src/Doment.Core/Seams/IFrameCapture.cs`). `SimulatedScreen` knows each sequence's due tick (`Due(n)`,
  `src/Doment.Simulation/SimulatedScreen.cs`).
- The host sender sends a frame's fragments back to back and releases the lease (`src/Doment.Host/HostSession.cs`,
  `Stream`, called by `Send`). The client's receive thread parses, reassembles and hands a complete frame to its `IFrameSink`, which is
  `VerifyingSink` in `doment connect` (`src/Doment.Client/ClientSession.cs`, `Receive`; `src/Doment.Cli/ConnectCommand.cs`).
  The main thread sends a Keepalive every 500 ms and wakes every 10 ms.
- `SystemClock` is `Stopwatch` (`src/Doment.Core/SystemClock.cs`); on Linux its frequency is 1 GHz.
- The bench starts each node as `unshare --net -- sh -c 'read _; exec "$@"' sh <command>`
  (`tools/Doment.Bench/Nodes.cs:207`), inside its launch namespaces (`unshare --user --map-root-user --net --pid --fork
  --mount --mount-proc --kill-child`).
- Probes on this host, 2026-11-28 (kernel 7.0.14-29-pve, util-linux 2.41): `unshare --user --map-root-user --time
  --monotonic 5000 python3 -c 'print(time.clock_gettime(time.CLOCK_MONOTONIC))'` read 5000 s ahead of the same call
  outside; nested as the bench nests it (the launch line above, then `unshare --net --time --monotonic 7`), both as
  root and as `nobody` with `setpriv --reuid=65534`, `/proc/self/timens_offsets` read `monotonic 7`; a .NET 10 program
  printing `Stopwatch.GetTimestamp() / Stopwatch.Frequency` read 5000 s ahead under `unshare --time --monotonic 5000`.
- `docs/dforge/research/2026-11-27-bench-ci-probe.md`: the CI machines run the same kernel and util-linux, with
  unprivileged user namespaces allowed.
- Wire format version 0 is marked unstable and bounds a stream at 100,000 frames, 120 frames per second and 256x256
  (walking skeleton spec, section 4).

## 3. Shape

| Project | Gains |
|---|---|
| `Doment.Core` | `IVideoEncoder`, `IVideoDecoder`, `IFramePresenter` and their value types (`Doment.Core.Seams`); `CapturedFrame.Timestamp`; `Doment.Core.Timing`: `Nanoseconds` (tick conversion), `ClockOffsetEstimator`, `FrameTimeline`, `Percentiles`, `HarnessReport` (the JSON writer) |
| `Doment.Protocol` | Timing, Probe and ProbeReply in wire format version 0: writers, parser cases, rejections (section 6) |
| `Doment.Simulation` | `SimulatedEncoder` (over `SimulatedCapture` frames), `SimulatedDecoder`, `SimulatedPresenter` (a refresh timeline on the injected clock); `SimulatedCapture` sets `Timestamp`; `IPixelReadback` stays for the capture contract tests and M9's sharpness measure |
| `Doment.Worker` | `MediaWorker` takes an encoder factory and a clock, encodes into the slot and stamps it; `MediaRing` slots and `RingLease` carry the capture and encoded ticks, and `MediaRing.Abandon` returns an unpublished slot; `IMediaLink.Start` returns `MediaStartStatus { Ok, Unavailable, Unsupported }` in place of `CaptureStatus` (section 4); `IMediaLink` gains `long EncodeFailures` |
| `Doment.Host` | The sender sends Timing after each frame's last fragment; the receive thread answers Probe |
| `Doment.Client` | `ClientSession` keeps its `IFrameSink` and takes an `IVideoDecoder` factory and an `IFramePresenter` factory; a frame the sink accepts is decoded and submitted: Probe every 200 ms, Timing joined by frame number, decode and submit on the receive thread, a dedicated present thread, the report at the end |
| `Doment.Agent` | Under `DOMENT_SIMULATION`: `listen --encode-ms <n>` wires a `SimulatedEncoder` factory over the session's screen |
| `Doment.Cli` | Under `DOMENT_SIMULATION`: `connect --duration`, `--report`, `--refresh`, `--deadline-ms`, `--decode-ms` (section 9) |
| `Doment.Bench` (tool) | A node's `clockOffsetSeconds` (section 9) |
| `tools/harness.sh`, `tools/harness/*.json` | The runner and its scenarios (section 9) |

Signatures that change (C#):

- `InProcessWorkerLink(Func<IFrameCapture> captures, Func<IVideoEncoder> encoders, IMonotonicClock clock)`.
- `MediaWorker(Func<IFrameCapture> captures, Func<IVideoEncoder> encoders, IMonotonicClock clock, MediaRing ring,
  CaptureFormat format, uint frames)`, whose `Start()` returns `MediaStartStatus`.
- `MediaRing.Publish(in RingSlot slot, uint frameNumber, int length, bool first, bool last, long captureTicks, long
  encodedTicks)`, and `RingLease` gains `CaptureTicks` and `EncodedTicks`; `MediaRing.Abandon(in RingSlot slot)`.
- `SkeletonWriter.WriteEnd(Span<byte> destination, uint session, uint framesSent, uint ringDrops, uint
  encodeFailures, EndReason reason)`.
- `ClientSession(IDatagramSocket socket, IPEndPoint host, StreamParameters requested, IFrameSink sink,
  Func<IVideoDecoder> decoders, Func<IFramePresenter> presenters, PresentOptions present, IMonotonicClock clock,
  TimeSpan timeout)`, with `PresentOptions(int RefreshHz, int DeadlineMs)`; the session creates its own
  `FrameTimeline`, and `ClientResult` gains the report's model.

No project is added and no project gains a reference. `Doment.Host` still reaches the worker only through
`IMediaLink`, and now references no encoder type either.

**Threads.** The worker's capture thread now also encodes; the host's sender thread also sends Timing; the host's
receive thread also answers Probe; the client's receive thread also handles Timing, decodes and submits; the client's
main thread also sends Probe; the client gains one dedicated present thread. Nothing on the frame path uses `async` or
the thread pool, and every thread named here allocates nothing at steady state (A13).

**One clock per side.** The capture, the media worker and the host share the agent's `SystemClock`; the decoder, the
presenter and the client share the client's. The client's receive thread reads its clock once per datagram, right
after the socket returns it, and that reading is the datagram's t4 or its frame's `received`.

Decoding runs on the receive thread. A decode longer than the gap between two frames would delay the next frame's
receive instant, so the simulated decode time is bounded at 8 ms (section 9); M7's hardware decode is asynchronous and
decides its own threading.

## 4. Seams

Declared in `Doment.Core.Seams` under the seam rules. Each later epic named in `docs/architecture.md` completes its
seam; these are the parts the harness consumes.

```csharp
public readonly record struct CapturedFrame(long Sequence, long Timestamp, int Width, int Height, IFrameSurface Surface);

public readonly record struct VideoFormat(int Width, int Height, int FramesPerSecond);

public enum CodecStatus { Ok, InvalidData, DeviceLost, Unavailable, Unsupported }

public interface IVideoEncoder : IDisposable
{
    EncoderCapabilities Capabilities { get; }
    CodecStatus Start(VideoFormat format);
    CodecStatus Encode(in CapturedFrame frame, Span<byte> destination, out int written);
    void Stop();
}

public interface IVideoDecoder : IDisposable
{
    DecoderCapabilities Capabilities { get; }
    CodecStatus Start(VideoFormat format);
    CodecStatus Decode(uint frameNumber, ReadOnlySpan<byte> bitstream, out DecodedFrame frame);
    void Release(in DecodedFrame frame);
    void Stop();
}

public interface IFramePresenter : IDisposable
{
    PresenterCapabilities Capabilities { get; }
    CodecStatus Start(VideoFormat format, int refreshHz);
    void Submit(in DecodedFrame frame);
    PresentStatus WaitRefresh(TimeSpan timeout, CancellationToken stop, out RefreshEvent refresh);
    void Stop();
}

public enum PresentStatus { Ok, Timeout, Stopped, DeviceLost }
public readonly record struct EncoderCapabilities(int MaxWidth, int MaxHeight, int MaxFramesPerSecond);
public readonly record struct DecoderCapabilities(int MaxWidth, int MaxHeight);
public readonly record struct PresenterCapabilities(int MinRefreshHz, int MaxRefreshHz);
public readonly record struct DecodedFrame(uint FrameNumber, int Width, int Height, IFrameSurface Surface);
public readonly record struct RefreshEvent(long Index, long Ticks, uint FrameNumber, bool IsNew);
```

- **Timestamp.** `CapturedFrame.Timestamp` is the instant the frame was captured, in ticks of the capture's clock.
  `SimulatedCapture` sets it to the sequence's due tick on the screen's timeline, so on a `ManualClock` it is exact.
  M7's Desktop Duplication sets it from the frame's present time.
- **Families (seam rule 1).** The encoder takes a `CapturedFrame` whose surface its own family made: `SimulatedEncoder`
  accepts frames of `SimulatedCapture` and returns `Unsupported` for any other surface. It writes
  `SyntheticPattern.Fill` for the frame's sequence, so the bytes on the wire are unchanged and `VerifyingSink` still
  checks every byte. Decoder and presenter are one family: `Submit` passes ownership of a decoded frame to the
  presenter, which releases it when it is replaced or no longer shown; the caller releases only frames it does not
  submit.
- **Status, not exceptions (seam rule 4).** `Start` returns `Unavailable` when the component is absent and
  `Unsupported` for a format beyond its capabilities. `Encode` returns `Unsupported` when `destination` is too small;
  `Decode` returns `InvalidData` for a bitstream it cannot decode. After `DeviceLost` the caller disposes the instance,
  creates one from the same factory and starts it again. A decoded frame's surface belongs to the decoder and presenter
  family, not to the decoder instance, so a frame submitted before its decoder was disposed stays valid until the
  presenter releases it.
- **Failure outcomes.** Each non-`Ok` status has one outcome, and every frame it loses lands in one drop class of
  section 8:
  - The media worker acquires a slot, then encodes into it. When `Encode` returns anything but `Ok`, the worker hands
    the slot back unpublished (`MediaRing.Abandon`, which returns a slot in the writing state to the free list) and
    counts the frame in its `encodeFailed` counter. On `DeviceLost` it also recreates the encoder; three encoder
    `DeviceLost` in a row with no `Ok` encode between end the stream `device-lost`, a count kept apart from the
    capture's and reset only by an `Ok` encode; a recreated encoder whose `Start` is not `Ok` ends the stream
    `device-lost` as well. Encoder recreations add to the worker's recreation count.
  - `IMediaLink.Start` returns `Ok` when the capture and the encoder both start; `Unavailable` (Busy 3) when either
    returns `Unavailable` or `DeviceLost`; `Unsupported` (Busy 2) when either returns `Unsupported`, or the encoder
    `InvalidData`.
  - The client draws its session id, then starts its decoder and presenter at the requested format, before its first
    Hello; a `Start` other than `Ok` exits 6 naming the seam and the status, with no datagram sent.
  - A `Decode` other than `Ok` counts the frame in `decodeFailed`; on `DeviceLost` the client also recreates the
    decoder from its factory. An `Ok` decode resets the count. After three decoder `DeviceLost` in a row, or a recreated
    decoder whose `Start` is not
    `Ok`, the client decodes no more: each later complete frame counts in `decodeFailed`, the session runs to its End,
    and the client exits 6.
  - A `WaitRefresh` returning `DeviceLost` makes the present thread recreate the presenter from its factory; the
    frames the old one held unshown count in `replaced`. The receive thread's `Submit` and the swap take one
    uncontended `Lock`, so `Submit` never reaches a presenter being replaced. An `Ok` refresh resets the count. After three in a row, or a recreated presenter whose `Start` is not `Ok`,
    the client presents no more: each later decoded frame is released unsubmitted and counts in `replaced`, the session
    runs to its End, and the client exits 6.
  - Client exit codes, in this order: 2 usage; 6 decoder or presenter failure (at start, or lost for good); 4; 5; 3;
    1; 0. The walking skeleton's codes keep their meaning, and the standard output line is printed on exit 6 too.
- **Call shape.** `Encode` and `Decode` are synchronous, one whole frame per call, because the harness's simulated
  codecs are. The `encoded` and `decoded` instants are defined as the instant the output became available (section 5),
  which also holds for a pipelined codec. Encoder control logic (M2) and the M7 codecs may reshape both calls into
  submit and collect, and partial-frame output into ring slots is M2's. A reshape keeps the two definitions and
  rewrites the contract classes; until then they are provisional, and `docs/architecture.md` says so.
- **Threads.** The encoder and decoder are called from one thread at a time. On the presenter, `Submit` (from one
  thread) may run at the same time as `WaitRefresh` (from another); `Start`, `Stop` and `Dispose` are called while
  neither runs.
- **Presenter.** `Submit` never blocks. Each refresh shows the highest-numbered frame submitted at or before the
  refresh's instant; a submitted frame numbered at or below the one already shown is released unshown. `WaitRefresh`
  returns one event per refresh, in order: its index from 0, its instant in ticks of the presenter's clock, and the
  frame on screen (`IsNew` false when it is the previous refresh's frame). M7's flip-model presenter reports the actual
  refresh from the swap chain's frame statistics.
- **The simulated refresh grid.** `SimulatedPresenter` stamps each `Submit` on its injected clock, so which frame a
  refresh shows depends on the refresh's instant, not on when the present thread woke. It takes an anchor frame
  number. Its grid starts at the first `Submit`: refresh `i` is at `first + (i + 0.5) * T`, with `T = Frequency /
  refreshHz`, and before the first `Submit` `WaitRefresh` returns `Timeout`. The grid restarts once, defined on the
  timeline: let `S` be the stamp of the `Submit` of the first frame numbered at or above the anchor. First-grid
  refreshes with an instant at or before `S` keep their indices and are returned in order (one at exactly `S` shows
  the anchor frame); those after `S` never occur. With `k` the index of the last one kept (-1 when none), refresh
  `k + 1 + j` is at `S + (j + 0.5) * T`. The gap between refresh `k` and `k + 1` is therefore between `T / 2` and
  `3T / 2`, and the frame before the anchor counts as `replaced` when its first-grid refresh would have fallen after
  `S`. `Submit` takes its stamp under the lock under which `WaitRefresh` resolves a refresh, so a refresh never misses
  a frame stamped before its instant.
- **The anchor.** The contract class's grid case and A7's grid case pass anchor 0, where the two grids coincide;
  `connect` passes `fps / 2` (integer division), half a second of frames, so the phase between frame arrivals and
  refreshes is set by a warm frame, not by the cold first one of a Debug build. Frames before the anchor keep the cold
  phase, and a run shorter than the anchor never restarts, which is intended. A presenter recreated after `DeviceLost`
  is a new instance with the same anchor and an index from 0. It is a simulation choice.
- **Simulated processing time.** `SimulatedEncoder` and `SimulatedDecoder` take a processing time and return that long
  after the call began, waiting on their injected clock, so a test can put a known delay into a stage. Fault options,
  for each of the three: a `Start` status to return; a `Start` status to return after a recreation (set on the factory);
  losing the device once at a given frame number (for the presenter, a given refresh) or on every call. The encoder and
  the decoder can also return `InvalidData` for a range of frame numbers.
- **Contract suites (seam rule 6).** One abstract class per seam in `tests/Doment.Core.Tests`, each taking a factory:
  `Start` beyond `Capabilities` returns `Unsupported`; no call throws for any status; `Dispose` works after each status;
  the hot calls (`Encode`; `Decode` and `Release`; `Submit` and `WaitRefresh`) allocate nothing after warm-up, read on
  the calling thread. The presenter class takes a family factory, which creates a decoder and a presenter of one
  family and counts the decoded frames released, so the class can make frames to submit and check releases. It adds:
  one event per refresh, in index order; the newest submitted frame is
  shown; a refresh with no new frame reports `IsNew` false; a frame submitted at or below the shown one is not shown;
  and `Submit` on one thread and `WaitRefresh` on another, run together for 1,000 refreshes, keep the events in order
  and release every submitted frame exactly once.
  A derived class per seam in `tests/Doment.Simulation.Tests` supplies the simulated implementation and adds the
  timeline, processing-time and fault cases on a `ManualClock`. M7's implementations derive from the same classes.

## 5. The frame timeline

Each frame has six instants, each taken on the clock of the side that takes it and carried in nanoseconds (`ticks *
10^9 / Frequency`, computed without overflow):

| Instant | Taken by | When |
|---|---|---|
| capture | the capture | `CapturedFrame.Timestamp` |
| encoded | the media worker | when the encoded output became available: after `Encode` returns |
| sent | the host sender | after the frame's last fragment is handed to the socket |
| received | the client receive thread | when the datagram that completes the frame has been received |
| decoded | the client receive thread | when the decoded frame became available: after `Decode` returns |
| presented | the client present thread | the instant of the first refresh that showed the frame |

The ring slot header carries capture and encoded as raw ticks of the worker's clock (the in-process link shares the
host's clock); the sender converts them and its own sent instant to nanoseconds for Timing.

Each stage is named by the instant it ends at, and its value for a frame is that instant minus the one before:
`encode` (capture to encoded), `send` (encoded to sent), `receive` (sent to received), `decode` (received to decoded)
and `present` (decoded to presented); `endToEnd` is capture to presented, so a frame's five stages sum to its
`endToEnd` exactly. The capture instant is the frame's present time on the host screen (section 4), the origin SM1
measures from, and the delay until the worker collects the frame falls into `encode`. Host instants are moved onto the client's clock with
the offset estimate (section 7) before any stage that spans the two sides is computed; a stage value can be negative
when the offset error exceeds that stage, and is reported as it is.

`FrameTimeline` holds one record per frame number, preallocated for the requested count at session start, and is
written only by the client's receive and present threads. A Timing may arrive before or after its frame completes; the
first one for a frame number is kept and later ones are ignored. Only frames with all six instants and an offset estimate
(section 7) count in the stage statistics.

**Percentiles** are nearest-rank over the exact values: for `n` sorted values, the `p` quantile is the value at index
`ceil(p * n) - 1`. They are computed once, when the report is written.

## 6. Wire format additions (version 0)

Version 0 stays unstable and keeps its number; both ends are always built together.

| Type | Name | Direction | Body after the header | Total |
|---|---|---|---|---|
| 8 | Timing | host to client | frame number (u32), capture (u64), encoded (u64), sent (u64), each in host nanoseconds | 36 |
| 9 | Probe | client to host | sequence (u32), client send time t1 (u64, client nanoseconds) | 20 |
| 10 | ProbeReply | host to client | sequence (u32), t1 (u64, echoed), host receive time t2 (u64), host send time t3 (u64), host nanoseconds | 36 |
| 5 | End (changed) | host to client | frames sent (u32), ring drops (u32), encode failures (u32), worker end reason (u8) | 21 |

- The parser rejects each of them under `length` when its length is not its total. The client rejects a Timing whose
  frame number is not below the accepted count as `frame-number`. A8's random-bytes case runs over the extended parser.
- End gains the worker's encode-failure count, and the host's close line gains `encodeFailed <n>` after
  `ringDrops <n>`.
- The host sends one Timing for each frame, right after its last fragment. It answers a Probe of the active session
  from its address with one ProbeReply, taking t2 when the Probe was received and t3 just before the reply is sent;
  any other Probe is ignored. A Probe counts like a Keepalive for the 3-second `client-lost` rule.
- The client sends a Probe every 200 ms from the Accept, or the first Fragment, until it ends, on its main thread: it
  publishes the Probe's sequence, takes t1, and sends. t4 is the receive thread's reading for the ProbeReply (section
  3). A ProbeReply whose sequence it has not published, or has already seen, is ignored.
- Timing and ProbeReply are datagrams of the session, so they reset the client's 3-second stall rule; neither starts
  the session, which only an Accept or a Fragment does. `timingsReceived` counts distinct frame numbers.

**Walking skeleton adaptations.** The walking skeleton's suites pass after exactly these changes, and no other:

- End is 21 bytes with the reason at byte 20 in every test that writes, builds or reads an End: `WriterTests`, the
  Protocol acceptance cases (`end-reason`; `length:end of 16` and `length:end of 18` move to 20 and 22 so they still
  bracket End's length), `tests/Doment.Host.Tests/walking-skeleton.acceptance.cs` (`end-reason`),
  `tests/Doment.Client.Tests/walking-skeleton.acceptance.cs` (`EndOf`, `end-reason`, and A26's read of the reason), and
  `tests/Doment.EndToEnd.Tests/walking-skeleton.acceptance.cs` (A20's wait for the End and its read of the reason).
- Every unknown-type case uses type 11, since 8 is Timing and 9 is Probe: the Protocol acceptance cases,
  `tests/Doment.Protocol.Tests/ParserTests.cs`, and the Host and Client acceptance `type` cases (today type 9).
- The Protocol acceptance random-bytes case steers types 0 to 11 and accepts parsed types 1 to 10.
- The close line reads `session <id hex> close peer <addr:port> frames <sent> ringDrops <n> encodeFailed <n> recreated
  <n> rejected <n> end <...> worker <reason>`, in every test that pins it.
- The simulation builds' usage lines read
  `usage: doment-agent [--version | --help] | listen --port <n> [--bind <ipv4>] [--encode-ms <n>]` and
  `usage: doment [--version | --help] | connect <ipv4>:<port> (--frames <n> | --duration <s>) [--fps <n>] [--size <w>x<h>] [--timeout <s>] [--refresh <hz>] [--deadline-ms <n>] [--decode-ms <n>] [--report <path> [--report-frames]]`;
  a release build's lines are unchanged (walking skeleton A16).
- Exit 6 joins the client's exit order (walking skeleton A24; section 4).
- The Busy-2 case for a capture without `IPixelReadback` (walking skeleton A26) and its unit twin,
  `MediaWorkerTests.EndReasons("NoPixelReadback")`, are replaced by A8's encoder cases.
- The walking skeleton's clean and impaired bench runs in `tests/Doment.EndToEnd.Tests/walking-skeleton.acceptance.cs`
  pass `--report` and gain A17's assertions; their existing assertions stay.
- Signature updates with no assertion changed: the fake and slow `IMediaLink` implementations
  (`tests/Doment.Host.Tests/FakeMediaLink.cs`, `tests/Doment.Client.Tests/SlowLink.cs`, and `SlowLink` and `FakeLink` in
  the Client acceptance file) return `MediaStartStatus` and expose `EncodeFailures`, and the Worker tests expect
  `MediaStartStatus` from `link.Start`; every construction of `InProcessWorkerLink`, `MediaWorker` and
  `ClientSession`; every call of `SkeletonWriter.WriteEnd` and `MediaRing.Publish` (section 3 gives the signatures).
- Walking skeleton A15 is superseded by A19, A17 by A13, and A18 by A20.

A12 holds when the walking skeleton's suites pass after exactly these adaptations and signature updates.

## 7. Clock offset tracking

`ClockOffsetEstimator` estimates `offset = host clock - client clock`. For each answered probe:

- `offset sample = ((t2 - t1) + (t3 - t4)) / 2` and `round trip = (t4 - t1) - (t3 - t2)`;
- the true offset lies within half the round trip of the sample (each message takes a non-negative time);
- the estimate in force is the sample with the lowest round trip among the probes sent in the last 2 seconds, and its
  bound is half that round trip; it is evaluated when a frame completes, over the samples then in the window, so drift
  is followed and an old sample leaves the window;
- when the window holds no sample (no reply in the last 2 seconds), the last estimate in force stays in force, with its
  bound, until a new sample enters the window;
- before the first answered probe there is no estimate.

This evaluates a sliding 2-second window at each frame completion where decision 2 said "re-estimated every second":
it follows drift at least as closely, and needs no timer.

The estimator is written and read only by the client's receive thread: it receives the ProbeReply, holds the samples
in a fixed-size array, and evaluates the window at each frame completion. The main thread sends Probes and publishes
only the highest sequence it has sent; t1 comes back in the reply.

Each frame's host instants are moved with the estimate in force when the frame completed at the client; frames
completed before the first estimate use the first one. With no answered probe in the whole run there is no estimate:
no stage has samples and every shown frame counts as `untimed`.

The report's `offsetNs` and `boundNs` are the estimate in force at the last frame completion and its own bound;
`maxBoundNs` is the largest bound applied to any timed frame, the first estimate's included; all three are null with
no estimate. On one host with no time namespace the true offset is 0; a bench node with `clockOffsetSeconds` gives a
known non-zero one.

Known bias: t4 is taken when the receive thread reads the ProbeReply, and that thread also decodes, so a reply that
arrives during a decode waits and lengthens only the return leg. The lowest-round-trip filter discards such samples
when some probes in each window find the thread idle, as they do at the scenarios' settings (60 frames per second,
decode at most 2 ms). Near the top of the allowed range (120 frames per second, `--decode-ms 8`) the thread is busy
about 96% of the time, many windows hold no clean probe, and the bias shows as a larger `boundNs`. A pipelined decoder
in M7 removes the wait from the receive thread.

## 8. Frame delivery

The run's frame interval and refresh rate are the stream's frames per second and the presenter's refresh rate
(`--refresh`, default the frames per second). The deadline `D` is `--deadline-ms` (default 33, SM1's p99 bound).

- **Captured** frames are those the worker took from the capture: End's frames sent plus its ring drops plus its
  encode failures. Frames the capture skipped (it returns only the newest due frame) were never captured and are
  reported as `skipped` (requested minus captured) when the worker ended `done`; after any other end reason `skipped`
  is null, since the never-produced tail is not a capture skip. On a host stop, frames published but not yet sent are
  drained unsent (`HostSession.Close`) yet counted in End's frames sent, so they land in `lostInNetwork`.
- **Shown** frames are those some refresh showed. Frame `k` is due at its capture instant plus `D`, on the client's
  clock. It is **on time** when shown at or before the first refresh at or after that instant, **late** when shown at a
  later refresh, and **untimed** when its capture instant cannot be placed on the client's clock: its Timing never
  arrived, or the run has no offset estimate. On time, late and untimed sum to shown.
- **Dropped** frames are captured minus shown, split into `ringDrops` and `encodeFailed` (from End), `lostInNetwork`
  (End's frames sent minus the frames complete at the client), `decodeFailed` (frames `VerifyingSink` refused as corrupt, which are not
  decoded, and frames whose `Decode` was not `Ok`, section 4), and `replaced` (decoded, never shown:
  superseded by a newer frame before a refresh, submitted at or below the frame already shown, held by a presenter that
  was lost, or decoded after presentation stopped). The five sum to dropped.
- **Duplicated** refreshes are those with `IsNew` false, counted from the refresh that showed the first shown frame
  through the refresh that showed the last one; `refreshes` counts the refreshes of that same range. With a refresh
  rate above the frame rate, repeats are expected and are counted all the same; the harness's scenarios use equal
  rates.
- **Event instants.** `FrameTimeline` decides on time and late from each refresh event's `Ticks`, and never recomputes
  a grid.
- **The end of presentation.** After the receive thread stops, the present thread takes refreshes until one has an
  instant at or after the last `Submit`, then stops; a frame still unshown then counts in `replaced`.

Without an End (the client exits 3), every count that comes from End is null in the report: `captured`, `skipped`,
`dropped`, `ringDrops`, `encodeFailed` and `lostInNetwork`, and `workerEnd`. The other counts stand.

## 9. Commands, the bench and the runner

**`doment-agent listen`** (simulation builds) gains `--encode-ms <n>`, 0 to 100, default 0: the `SimulatedEncoder`'s
processing time. Out of bounds exits 2.

**`doment connect`** (simulation builds) gains:

- `--duration <s>`, 1 to 3,600: requests `s * fps` frames; with `--frames` it is a usage error; the result must lie
  within the frame bounds;
- `--refresh <hz>`, 10 to 360, default the frames per second; `--deadline-ms <n>`, 1 to 1,000, default 33;
  `--decode-ms <n>`, 0 to 8, default 0;
- `--report <path>`: before the first Hello the client creates `<path>.tmp`, and a path that cannot be created exits
  2 naming the error; on every exit but 2 it writes the report to `<path>.tmp` and renames it to `<path>`, so `<path>`
  is either absent or complete. SIGINT ends the session as today and writes the report; a client killed by SIGTERM or
  SIGKILL writes none. A failure to write or rename it prints the error on standard error and leaves the exit code as
  it was. The `connect` command owns the file, the temporary name and the rename; `ClientSession` builds the report's
  model, and `HarnessReport` writes it to a stream;
- `--report-frames`, only with `--report`: the report also holds one record per frame.

Out-of-bounds values exit 2 before any datagram is sent. The standard output line keeps exactly its thirteen fields,
and without `--report` no file is written. A release build keeps today's usage line (walking skeleton A16).

**The report** is one JSON object, written with `Utf8JsonWriter`:

- `schema`: `"doment-harness-report/1"`;
- `session`, `peer`, `width`, `height`, `fps`, `refreshHz`, `deadlineMs`, `requested`, `accepted`, `ended`,
  `exitCode`, `busy` (the Busy reason, null without one), `rejected` (the standard output line's object),
  `timingsReceived`, `workerEnd` (End's worker reason identifier, null without an End);
- `clock`: `offsetNs`, `boundNs`, `maxBoundNs` (each null with no estimate, section 7), `probesSent`,
  `probesAnswered`, `minRoundTripNs` (null with no answer);
- `stages`: an object with `encode`, `send`, `receive`, `decode`, `present` and `endToEnd`, each `count`, `p50Ns`,
  `p99Ns`, `minNs`, `maxNs` (the four null when `count` is 0);
- `delivery`: `captured`, `skipped`, `shown`, `onTime`, `late`, `untimed`, `dropped`, `ringDrops`, `encodeFailed`,
  `lostInNetwork`, `decodeFailed`, `replaced`, `refreshes`, `duplicated` (the End-derived ones null without an End,
  section 8);
- `frames`, only with `--report-frames`: an array in frame-number order of every frame with any instant, each with
  `frame`, the six instants in client-clock nanoseconds (`captureNs`, `encodedNs`, `sentNs`, `receivedNs`,
  `decodedNs`, `presentedNs`, each null when absent or without an estimate), `offsetNs` (the estimate applied, null
  without one) and `class` (`onTime`, `late`, `untimed` or the drop class).

**The bench** gains a node field `clockOffsetSeconds`, an integer from 0 to 1,000,000, default 0. A node with a
non-zero value runs its command under `unshare --net --time --monotonic <n>`, so its monotonic clock reads `n` seconds
ahead of every other node's. Any other value is a scenario error naming its JSON path. When any node has a non-zero
value, the bench's prerequisite check also runs `unshare --time --monotonic 1 true` inside its launch namespaces before
any node starts, and exits 4 naming the time-namespace prerequisite when it fails.

**`tools/harness.sh run <scenario> --out <dir>`** works from any directory. `<scenario>` names a file
`tools/harness/<scenario>.json` (a bench scenario) or is a path to one. It runs `tools/simulation.sh build`, puts its
directory first on `PATH`, and runs `tools/bench.sh run <scenario> --out <dir>`; the scenario's client writes
`report.json` in its node directory. It prints the absolute path of `<dir>/nodes/client/report.json` as its only
standard output line and exits 0 when the bench exited 0 and the report exists and holds
`"schema":"doment-harness-report/1"`, 1 otherwise, 2 on bad usage or an unknown scenario. Like `tools/bench.sh`,
nothing ships it. Scenarios, each with seed 1:

- `clean`: the walking skeleton's clean network, 10 seconds at 60 frames per second, `64x64`, refresh 60;
- `offset`: `clean` with the client's `clockOffsetSeconds` 1000 and 5 seconds.

The impaired network is measured by the walking skeleton's impaired run with `--report` (A17), so no `impaired`
scenario ships.

## 10. Tests, gates and the architecture record

- Unit tests sit beside the projects they test: the estimator, the timeline, the delivery classification, percentiles
  and the report in `tests/Doment.Core.Tests`; the seam contract classes there and their simulated derivations in
  `tests/Doment.Simulation.Tests`; the worker, host and client cases in their test projects over
  `SimulatedDatagramNetwork`; the bench field in `tests/Doment.Bench.Tests`.
- `tests/Doment.EndToEnd.Tests`, through `BenchRun` and its teardown checks, all in the one xUnit collection: the
  walking skeleton's clean and impaired runs gain `--report` and A17's assertions; the attribution run (A1) builds its
  scenario in code as `BenchScenarioTests` does; the offset run (A3) and the delivery run (A18) load the shipped
  `tools/harness/offset.json` and `tools/harness/clean.json`, so the shipped files are the tested ones.
- A new suite, `tests/build/measurement-harness.acceptance.sh`, joins `build/ci.sh acceptance` and runs
  `tools/harness.sh` (A16). The epic changes `build/ci.sh`, so gate 5 applies. No project is added, so the suites that
  pin the project set are unchanged; the suites that pin the acceptance suite list gain the new suite
  (`tests/build/ci-pushed-branches.acceptance.sh`, `tests/build/ci-pushed-branches.qa.acceptance.sh`,
  `tests/build/gates-declared.qa.acceptance.sh`).

**`docs/architecture.md`** changes in the same change:

- The seam table's Video encode, Video decode and Presentation rows point at the declared signatures and say the
  encode and decode call shape is provisional until M2 and M7 (section 4); seam rule 1 loses the walking skeleton's
  read-back exception; seam rule 2 names the capture timestamp.
- The Module map's rule "The test bench and the measurement harness are build-only tools under `tools/`" says that
  the harness's timeline, estimator and report live in `Doment.Core` and `Doment.Client`, and only its runner,
  `tools/harness.sh`, is a build-only tool.
- Worker link, "Built so far": the in-process ring slots carry the capture and encoded ticks; M2 still owes them on the
  cross-process link.
- A new "Measurement harness" section: the six instants and five stages, the three message types, offset tracking,
  the delivery model, the report schema, the new options, `clockOffsetSeconds`, and `tools/harness.sh`.
- The "Walking skeleton" section: ten message types, not seven, with End at 21 bytes; the client's exit 6; the close
  line's `encodeFailed`; its test-time bullet points at A20's figures.
- The "Network test bench" section: the node field `clockOffsetSeconds` and the time-namespace prerequisite.
- The CI section's `acceptance` bullet names `tests/build/measurement-harness.acceptance.sh`.
- "Rules handed to later epics": Encoder control logic (M2) completes `IVideoEncoder` (parameter sets, bitrate,
  partial-frame slots), and a reshape of `Encode` or `Decode` (M2, M7) keeps the "output available" definitions of the
  `encoded` and `decoded` instants and rewrites the contract classes; Media transport (M2) carries Timing and the probe exchange in the format that replaces version
  0, whose 100,000-frame bound limits a timed run to about 14 minutes at 120 frames per second, short of SM1's 30;
  Statistics and diagnostics (M2, R29) exposes `FrameTimeline` live; Local worker link (M2) carries the slot ticks
  across processes; Video bitstream parsers and Frame pacing logic (M6) complete `IVideoDecoder` and `IFramePresenter`,
  and R74's pacing modes build on the presenter's refresh events; Windows host and stream (M7) measures SM1 to SM3
  with this report from real captures and swap-chain statistics.

## Acceptance

A1. [test, confirmed] Through a bench scenario on one clean network, `listen --encode-ms 4` and `connect --frames 600 --fps 60 --decode-ms 2 --report report.json`, with `delayMs` 10 on both of the agent's queues (`up` and `down`, so the probe path is symmetric and the offset estimate unbiased): the client exits 0 and the report's p50 is between 4 and 6 ms for `encode`, between 9.5 and 12 ms for `receive` (the offset error is signed, so it can read slightly under the injected 10 ms), between 2 and 4 ms for `decode`, between 0 and 16.7 ms for `present`, and between 16 and 40 ms for `endToEnd`; each stage's `count` equals `onTime` plus `late`.
A2. [test, high] The report holds exactly the fields of section 9 with their JSON types (`frames` only with `--report-frames`), `schema` `doment-harness-report/1`, and `min <= p50 <= p99 <= max` in every stage with samples; it is written on exits 0, 1, 3, 4, 5 and 6 (a scripted case each over `SimulatedDatagramNetwork`), with `exitCode` equal to the exit, and with `stages` counts 0 and null values when no frame was timed, and with every End-derived count and `workerEnd` null on exit 3 without an End; a client killed with SIGKILL mid-session on loopback leaves no file at the `--report` path.
A3. [test, confirmed] Through the `offset` scenario (`tools/harness/offset.json`: client `clockOffsetSeconds` 1000, clean network): the report's `offsetNs` lies within `boundNs` of -1,000,000,000,000, `maxBoundNs` is at most 2,000,000, and `receive` p50 is between -0.5 and 2 ms.
A4. [test, high] `ClockOffsetEstimator` over scripted probe samples: with symmetric delays the estimate equals the true offset; with an up delay `u` and a down delay `d` its error is `(u - d) / 2` and within the bound; the lowest-round-trip sample in the 2-second window wins; a sample sent more than 2 seconds ago leaves the window; an offset drifting 50 parts per million over 600 seconds is tracked within its bound plus 0.2 ms; with no answered probe there is no estimate; when the window empties after earlier answers, the last estimate and its bound stay in force until a new sample enters.
A5. [test, high] `FrameTimeline` over scripted instants and refresh events: a frame shown at the first refresh at or after capture plus `D` is on time and one shown at the next is late; a frame with no Timing is untimed; with no offset estimate in the whole run every shown frame is untimed and every stage count is 0; a submitted frame superseded before a refresh, and one submitted at or below the frame already shown, count as `replaced`; duplicated counts only repeats between the first and the last shown frame; `onTime + late + untimed = shown` and `ringDrops + encodeFailed + lostInNetwork + decodeFailed + replaced = dropped = captured - shown`; each frame's five stages sum to its `endToEnd`; a Timing arriving before its frame completes, and a second Timing for one frame, give the same result as one Timing after it.
A6. [test, high] Nearest-rank percentiles: for 1 value p50 and p99 are that value; for the values 1 to 100, p50 is 50 and p99 is 99; for 1 to 1,000, p50 is 500 and p99 is 990; negative values sort below zero.
A7. [test, high] The three contract classes pass against `SimulatedEncoder`, `SimulatedDecoder` and `SimulatedPresenter`, with their allocation cases (0 bytes from the hot calls over 1,000 calls after 100 warm-up calls, read on the test thread) and the presenter's two-thread case through a family factory; on a `ManualClock` the presenter returns `Timeout` before the first `Submit` and places refresh `i` at `first + (i + 0.5) * Frequency / refreshHz` after it with anchor 0; with a non-zero anchor it keeps the first-grid refreshes at or before the anchor frame's `Submit` stamp `S`, never returns the later ones, numbers the next refresh `k + 1` and places refresh `k + 1 + j` at `S + (j + 0.5) * T`, and with the anchor frame submitted first behaves as anchor 0; it does not show at a refresh a frame submitted after that refresh's instant, the encoder and decoder return exactly their processing time after the call began, and `SimulatedCapture`'s `Timestamp` equals the screen's due tick for the returned sequence, after a skip as well.
A8. [test, neg, high] The media worker never calls `IPixelReadback`: `Doment.Worker`'s compiled assembly references it nowhere, checked from its metadata; an encoder whose `Start` returns `Unsupported` gives Busy 2 and `Unavailable` Busy 3; an encoder that loses the device once at frame 10 is recreated, the stream ends `done` with every published frame matching `SyntheticPattern`, and the host's close line shows `recreated 1`; an encoder that loses the device on every call ends the stream `device-lost` after three; a recreated encoder whose `Start` is not `Ok` ends it `device-lost`; an encoder returning `InvalidData` for 100 frames leaves the ring's free slot count as it was, and those 100 reach the client as `encodeFailed` through End and the close line's `encodeFailed 100`; `SimulatedEncoder` given a frame of another surface returns `Unsupported`. Amended 2026-12-03 (owner, M1 audit gate run): on a real clock the capture may skip frames of the range (section 8), so there the count that reaches the client is the number of the range's frames captured, 100 when none is skipped; exactly 100 is shown on a manual clock.
A9. [test, high] Every lease from `InProcessWorkerLink` carries the frame's capture and encoded ticks, with encoded at least capture plus the encoder's processing time; over `SimulatedDatagramNetwork` the client receives exactly one Timing per frame sent, whose capture, encoded and sent instants are non-decreasing and equal the lease's ticks in nanoseconds.
A10. [test, neg, high] Timing, Probe and ProbeReply round-trip through their writers and the parser; each one byte shorter or longer is rejected as `length`; a Timing with a frame number at or above the accepted count is rejected as `frame-number` and counted; 100,000 datagrams of seeded random bytes, lengths 0 to 1,300, each return a message or a rejection without throwing.
A11. [test, neg, high] Over `SimulatedDatagramNetwork`: the client sends a Probe every 200 ms (between 4 and 6 in the first second after the Accept); the host answers each Probe of the active session from its address with one ProbeReply echoing its sequence and t1, with t2 at most t3; a Probe of another session or address gets no reply; a client sending only Probes, no Keepalives, is not closed `client-lost`; a ProbeReply with an unknown or repeated sequence changes no estimate.
A12. [test, neg, high] The walking skeleton's suites pass after exactly the adaptations and signature updates section 6 lists, and no other test of theirs changes; without `--report` no file is written; the client's standard output line has exactly its thirteen fields with `--report` given as well.
A13. [test, high] After 100 warm-up frames, the media worker's thread (encoding), the host's sender thread (sending Timing), the client's receive thread (Timing, decode, submit) and the client's present thread (over 1,000 refreshes) each allocate 0 bytes over the next 1,000 frames, and the host's receive thread (answering Probes) and the client's main thread (sending them) allocate 0 bytes over the same span, with `UdpDatagramSocket` on loopback, each read by its own thread.
A14. [test, neg, high] `connect --duration 5 --fps 60` sends a Hello for 300 frames; `--fps 10` with no `--refresh` is accepted with a refresh of 10; `--duration` with `--frames`, `--refresh 9`, `--refresh 361`, `--deadline-ms 0`, `--deadline-ms 1001`, `--decode-ms 9`, `--report-frames` without `--report`, a `--duration` whose frame count passes 100,000, and `--report` to a path in a missing directory each exit 2 before any datagram is sent, the last one naming the error; `listen --encode-ms 101` exits 2.
A15. [test, neg, high] A bench node with `clockOffsetSeconds` 5 runs its command with `/proc/self/timens_offsets` reading `monotonic 5`, and a node without it reads no offset; a scenario with a non-zero offset runs the time-namespace prerequisite before any node starts, and one without does not; `-1`, `1.5`, `"5"` and `1000001` are each a scenario error naming the node's `clockOffsetSeconds` path.
A16. [test, high] Run by `tests/build/measurement-harness.acceptance.sh`: `bash tools/harness.sh run clean --out <dir>`, from outside the checkout, exits 0 and prints exactly one standard output line, the absolute path of a report with `schema` `doment-harness-report/1` and `ended` true; a scenario path whose client writes no report makes it exit 1; `run nosuch --out <dir>` and `run` with no `--out` exit 2.
A17. [test, high] The walking skeleton's clean bench run, with `--report`, writes a report with `captured` equal to the agent's `frames <n>` plus its ring drops and encode failures, `ringDrops + encodeFailed + lostInNetwork + decodeFailed + replaced` equal to `dropped`, `lostInNetwork` 0 and `decodeFailed` 0; its impaired run's report has `lostInNetwork` above 0, `offsetNs` within `boundNs` of 0, and the same sums.
A18. [test, confirmed] In the report of `tools/harness/clean.json` (whose client passes `--report-frames`), run by `tests/Doment.EndToEnd.Tests`, `onTime` is at least 99% of `shown`; at most 1% of the frame records numbered at or above the anchor (`fps / 2`) carry `replaced`; and `ringDrops + encodeFailed + lostInNetwork + decodeFailed` is at most 1% of `captured`.
A19. [test, high] Gates 1 to 4 pass with no new project; `aot` publishes the same three executables with no warning; `Doment.Host`'s compiled assembly references no `IVideoEncoder`, `IFrameCapture`, `InProcessWorkerLink` or `Doment.Simulation` type, checked from its metadata.
A20. [demo, confirmed] On this host `bash build/check.sh test` finishes in under 420 seconds and `Doment.EndToEnd.Tests`' share in under 240 seconds, both measured and recorded (120 s until amendment A12, 2026-11-29).
A21. [demo, high] On the pushed epic branch, the CI `check` job ends `success` on each of the two `doment-linux` machines, re-run until both have run it, each with `skipped: 0`; the `acceptance` job ends `success`. Amended 2026-11-30 (owner, amendment A13 in `docs/dforge/reviews/2026-11-28-measurement-harness.md`): on a machine that refuses unprivileged user namespaces, the tests that start the network test bench are skipped, the `check` job logs the skip warning, and `skipped` equals their count.
A22. [demo, high] `docs/architecture.md` holds every change section 10 lists.
A23. [test, neg, high] Over `SimulatedDatagramNetwork` with the simulated decoder's and presenter's fault options: `InvalidData` for frame 7 leaves frame 7 unshown in `decodeFailed` and the client exits 0; a decoder lost once is recreated, that frame counts in `decodeFailed`, and the client exits 0; a decoder lost on every call stops decoding after three, the session still ends with End, the delivery sums hold, and the client exits 6; a presenter lost once is recreated, the frames it held count in `replaced`, and the client exits 0; a presenter lost on every refresh stops presenting after three, the sums hold, and the client exits 6; a recreated decoder, or a recreated presenter, whose `Start` is not `Ok` makes the client exit 6 with the sums intact; a decoder or presenter whose `Start` returns `Unavailable` makes the client exit 6 naming it, with no datagram sent and a report written.
A24. [test, high] With `--report-frames` the report's `frames` array holds one record per frame with any instant, in frame-number order; the records count exactly to `delivery`'s `onTime`, `late`, `untimed`, `decodeFailed` and `replaced`, at most `lostInNetwork` records carry that class, and none carries `ringDrops` or `encodeFailed`; the `presentedNs - captureNs` values of the `onTime` and `late` records reproduce `stages.endToEnd`'s `count`, `minNs`, `maxNs`, `p50Ns` and `p99Ns`.

## Riskiest assumption

That a bench node given `clockOffsetSeconds` reads a monotonic clock exactly that far ahead through doment's
`SystemClock`, so the offset scenario has a known true offset and A3 tests the correction against it. Evidence, this
host, 2026-11-28: under `unshare --time --monotonic 5000` a .NET 10 program's `Stopwatch` read 5000 s ahead; nested as
the bench nests its nodes, as root and as `nobody`, `/proc/self/timens_offsets` read the configured offset; the CI
machines run the same kernel and util-linux (`docs/dforge/research/2026-11-27-bench-ci-probe.md`). Not yet shown: the
bench's round trip and its asymmetry on a clean network, which set A3's 2 ms bound, and the spread of steady-state
frame arrivals around the warm anchor frame's arrival, which must stay well under half a refresh interval for A18 to
hold, and how many frames before the anchor turn `replaced` — unverified, the plan's first task measures all three
on this host, counting `replaced` before and after the anchor separately.

## Review rulings

From `.dforge/spec-review-2026-11-28-measurement-harness-design-1-report.md` (Fable, round 1), each applied:

- [High] A12 could not hold: section 6 lists every walking skeleton adaptation (End 21 bytes, unknown type 11, close
  line, usage lines, exit 6, the Busy-2 case, superseded statements), and A12 allows exactly those.
- [High] The first-`Submit` anchor tied the refresh phase to the cold first frame: the grid restarts at a warm anchor
  frame (`fps / 2`), with an A7 case and the arrival spread added to the riskiest assumption.
- Without an End, `ringDrops`, `encodeFailed`, `lostInNetwork` and `workerEnd` are null too (sections 8, 9; A2).
- The present thread's end is defined, unshown frames then count in `replaced`, and `refreshes` has a range (section 8).
- `SimulatedPresenter` stamps each `Submit`; a refresh shows only frames submitted at or before its instant (A7).
- A24 restated: exact counts for the classes a record can carry, and the records reproduce `stages.endToEnd`.
- An empty estimator window keeps the last estimate and its bound (section 7; A4).
- `offsetNs` and `boundNs` are the estimate at the last frame completion and its bound; `maxBoundNs` added; A3 bounds
  `maxBoundNs` (sections 7, 9).
- The fault options cover start statuses, start after recreation, `InvalidData` ranges and a presenter lost on every
  refresh, with the missing A23 cases (section 4).
- A recreated encoder whose `Start` fails ends the stream `device-lost` (section 4; A8).
- Presenter recreation runs on the present thread under one uncontended `Lock` shared with `Submit`; an `Ok` decode and
  an `Ok` refresh reset the client's counts (section 4).
- `--refresh` runs from 10, so `--fps 10` keeps working (section 9; A14).
- `workerEnd` joins the report, `skipped` is null unless the worker ended `done`, and frames drained unsent on a host
  stop land in `lostInNetwork` (sections 8, 9).
- Each scenario file names its suite: A3 and A18 load the shipped files in `Doment.EndToEnd.Tests`; the `impaired`
  scenario is dropped, since A17 measures the impaired network (sections 9, 10).
- Section 10 lists the suites that pin the acceptance suite list and the missing `docs/architecture.md` changes.
- The bench checks the time-namespace prerequisite when a node has an offset, exit 4 (section 9; A15).
- The presenter contract class takes a family factory that counts releases (section 4).
- `IMediaLink.Start` returns `MediaStartStatus`, with its mapping to Busy 2 and 3, and `IMediaLink` gains
  `EncodeFailures` (sections 3, 4).
- A13 measures the host's receive thread and the client's main thread too; the present thread counts refreshes.
- The known bias is qualified to the scenarios' settings and shows in `boundNs` (section 7).
- Section 7 states its departure from decision 2's "every second" wording.
- The rule handed to M2 and M7 says a reshape keeps the two instant definitions and rewrites the contract classes.
- Section 2 and 3 references corrected (`SimulatedScreen.Due`, `HostSession.Stream`, what `IPixelReadback` stays for).
- Section 5 says the capture instant is the frame's present time on the host screen.
- A17 asserts the five drop classes sum to `dropped`.
- A20's question no longer claims the existing runs grow.
- Small definitions fixed: one clock reading per datagram, sequence published before the send, Timing and ProbeReply
  reset the stall rule but do not start a session, `timingsReceived` counts frames, one clock per side, the standard
  output line on exit 6, report write failures, and who owns the report file (sections 3, 6, 9).

From `.dforge/spec-review-2026-11-28-measurement-harness-design-2-report.md` (Fable, round 2, checking the two High
answers), each applied:

- [High] The adaptation list was not exact: it now names every test that writes or reads End (reason at byte 20),
  every unknown-type case (type 11, since 9 is Probe too), and the random-bytes case's type range.
- The suites' signature updates are listed, and the four unstated signatures are given in section 3.
- The walking skeleton's two bench runs gaining `--report` are in the adaptation list.
- The Busy-2 bullet names its unit twin in `MediaWorkerTests`.
- Frames before the anchor keep the cold phase: said in section 4, carried into A18 and the riskiest assumption.
- The grid restart is defined on the timeline (kept and dropped first-grid refreshes, the index, the instants), and
  `FrameTimeline` uses each event's `Ticks`.
- A7's restart case passes a non-zero anchor.
- `fps / 2` is integer division, short runs never restart, a recreated presenter keeps the anchor with a fresh index,
  and `Submit` stamps under the refresh lock.

Undecided, asked at the spec review: how A18 treats the frames before the anchor (A18's question).

## Critic findings

From `.dforge/critic-2026-11-28-measurement-harness-design-report.md`: 0 Blocker, 3 High (2 fixed, 1 answered), 6
Medium, 3 Nit.

- [High, fixed] A failed encode leaked its ring slot, an encoder failing every frame was recreated forever, and its
  frames read as `skipped`. `MediaRing.Abandon` hands the slot back, the encoder has its own three-in-a-row count reset
  only by an `Ok` encode, and `encodeFailed` travels in End and the close line into a drop class (sections 4, 6, 8;
  A8).
- [High, fixed] Decoder and presenter failures had no outcome. Section 4 now gives one for each status: start before
  the first Hello with exit 6 on failure, recreation on `DeviceLost`, a limit of three, and the drop class each lost
  frame lands in; the client takes a presenter factory; a decoded surface outlives its decoder instance (A23).
- [High, answered] Synchronous encode and decode calls will be reshaped by M2 and M7. The design stands: the
  architecture record says a seam's signature is written by its first consumer, "because a signature with no consumer
  is a guess", and the harness's only codecs are synchronous simulations. The two instants are defined as "output
  available", which holds for a pipelined codec, and section 4 and `docs/architecture.md` mark the call shape and the
  contract classes as provisional until M2 and M7.
- [Medium, fixed] No outcome without any offset estimate: shown frames count as `untimed` and no stage has samples
  (sections 5, 7; A5).
- [Medium, fixed] The presenter's refresh phase was arbitrary: the simulated timeline is anchored half an interval
  after the first `Submit` (section 4; A7).
- [Medium, fixed] Thread rules were missing: stated for each seam (section 4) and for the estimator, which only the
  receive thread touches (section 7); the presenter contract gains a two-thread case.
- [Medium, fixed] The report lacked debugging data: `exitCode`, `busy`, `rejected`, `timingsReceived`, and an opt-in
  per-frame array (`--report-frames`; A24).
- [Medium, fixed] An empty report could pass the runner: the client writes `<path>.tmp` and renames it, SIGTERM and
  SIGKILL leave no report, and `tools/harness.sh` checks the schema line (sections 9; A2, A16).
- [Medium, answered] t4 is taken on the receive thread, which also decodes. Kept, and stated as a known bias in section
  7: the lowest-round-trip filter discards delayed replies, the simulated decode is bounded at 8 ms, and M7's pipelined
  decode leaves the receive thread.
- [Nit, fixed] The once-a-second re-evaluation was redundant: the window is evaluated at each frame completion.
- [Nit, fixed] `replaced` now covers out-of-order frames submitted at or below the shown one (A5).
- [Nit, fixed] The Module map's "build-only tools" rule is in section 10's list.
