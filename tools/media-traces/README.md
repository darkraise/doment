# Media traces

A trace lists the size and key flag of every frame of an encoded recording, one line per frame in encode order. The
test stream replays it (`listen --trace <file>`), and the synthetic content models are fitted to it. The format and
its rules are in `docs/dforge/specs/2026-12-09-media-sources-design.md`, sections 4 and 8. ffmpeg and ffprobe are
build-and-test-only tool B4 in `docs/third-party-exceptions.md`; no shipped binary runs them.

| File | What it is |
|---|---|
| `desktop-1440p120.trace` | 30 s of synthetic desktop content, 2560 × 1440, 120 fps, x264 at 30,000 kbit/s |
| `game-1440p120.trace` | 30 s of synthetic game content, 2560 × 1440, 120 fps, x264 at 50,000 kbit/s |
| `record.sh` | Renders and encodes the synthetic content and writes its trace (Linux, libx264) |
| `record-nvenc.sh` | Records the real screen with NVENC (Windows, Git Bash, NVIDIA GPU) |
| `trace.sh` | Converts any encoded recording into a trace |

## Synthetic traces (this repository's host)

Needs ffmpeg with libx264, ffprobe and a monospace font (`fc-match monospace`). Each run takes a few minutes:

```bash
bash tools/media-traces/record.sh desktop --out tools/media-traces/desktop-1440p120.trace
bash tools/media-traces/record.sh game --out tools/media-traces/game-1440p120.trace
```

The desktop trace shows a still desktop (`still`, 10 s), typing (`typing`, 6 s), a scrolling page (`scroll`, 5 s), a
dragged window (`drag`, 4 s) and a moving-picture window (`video`, 5 s). The game trace is six 5 s scenes of
full-screen motion with noise (`motion`); the first frame of each scene after the first is `cut`. Every frame line
carries its segment label.

The encode is libx264 CBR at the content's bitrate (`-b:v` = `-maxrate`) with a buffer of four frame intervals, no
B-frames, one key frame and scene-cut key frames off, plus a quantizer floor (`-qmin 10`). Without the floor, x264's
rate control lowers the quantizer to about 4 on the still desktop and spends about 6.6 KB on every unchanged frame; with
it an unchanged frame is a few hundred bytes. The floor was added by session ruling t12-a3 on 2026-12-09, pending the
owner's NVENC recording (media-sources register row 4), and extends the encoder settings in the spec's section 4.

## The owner's recordings (Windows)

Media-sources register row 4 adds traces of a real desktop and a real game. In Git Bash on a Windows machine with an
NVIDIA GPU, a 2560 × 1440 primary screen and ffmpeg on the `PATH` (a build with `ddagrab` and `h264_nvenc`):

1. Show the content full screen on the primary display, then record 30 s of it:

   ```bash
   bash tools/media-traces/record-nvenc.sh desktop --bitrate 30000 --out desktop-nvenc.mkv
   bash tools/media-traces/record-nvenc.sh game --bitrate 50000 --out game-nvenc.mkv
   ```

   The recording is low-latency CBR at the given bitrate with a buffer of four frame intervals, no B-frames, one key
   frame at the start, in Matroska.

2. Convert each recording into a trace, with the same bitrate and `--encoder nvenc`:

   ```bash
   bash tools/media-traces/trace.sh desktop-nvenc.mkv --content desktop --encoder nvenc --fps 120 --bitrate 30000 \
     --out tools/media-traces/desktop-nvenc-1440p120.trace
   bash tools/media-traces/trace.sh game-nvenc.mkv --content game --encoder nvenc --fps 120 --bitrate 50000 \
     --out tools/media-traces/game-nvenc-1440p120.trace
   ```

   `--segments <file>` adds a label to every frame: a file with one label (`[a-z0-9-]{1,32}`) per line and one line
   per frame (3,600 for 30 s). A real recording has no labels unless you write them.

3. Check that the stream reads the trace: `listen --trace tools/media-traces/desktop-nvenc-1440p120.trace` prints
   `content trace desktop frames 3600`.

`trace.sh` exits 1 naming the first packet that has no pts or dts, or that is out of order (a stream with B-frames),
and exits 2 on a usage error.
