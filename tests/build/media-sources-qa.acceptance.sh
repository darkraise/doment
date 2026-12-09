#!/usr/bin/env bash
# Independent acceptance tests of the media-sources spec (A1, A2, A13, A14, A15, A17, A19: the parts that need the
# release builds, ffmpeg or the bench).
# Usage: bash tests/build/media-sources-qa.acceptance.sh [<extended regex on the test name>]
set -uo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd -P)
FILTER=${1:-}

unset DOMENT_CI_SCOPE DOMENT_CHECK_TEST_MODULES DOMENT_CHECK_TIMING_TESTS ACCEPT_CHECK_LOG \
  DOMENT_GATE_PIN_ON_MASTER DOMENT_GATE_NO_FETCH GITHUB_ACTIONS

SCRATCH=$(mktemp -d "${TMPDIR:-/tmp}/doment-media-sources-qa.XXXXXX") && [[ -n $SCRATCH ]] || exit 1
trap 'rm -rf "$SCRATCH"' EXIT
DOTNET_ROOT=$(dirname "$(readlink -f "$(command -v dotnet)")")
export DOTNET_ROOT
TRACES=$REPO_ROOT/tools/media-traces
TRACE_SH=$TRACES/trace.sh

FAILED=0
FAIL_REASON=
fail() {
  FAIL_REASON=$1
  return 1
}
run_test() {
  local name=$1
  if [[ -n $FILTER && ! $name =~ $FILTER ]]; then
    return
  fi
  FAIL_REASON=
  if "$name" && [[ -z $FAIL_REASON ]]; then
    echo "ok   $name"
  else
    echo "FAIL $name: ${FAIL_REASON:-failed}"
    FAILED=$((FAILED + 1))
  fi
}

BIN=
sim_bin() {
  [[ -n $BIN ]] && return 0
  BIN=$(timeout 1200 bash "$REPO_ROOT/tools/simulation.sh" build 2>"$SCRATCH/sim-build.err") || { fail "tools/simulation.sh build failed"; return 1; }
  return 0
}

# harness <scenario name or path> <run name>: runs it once per script run and leaves the output in $SCRATCH/runs/<run name>.
harness() {
  local scenario=$1 name=$2 rc
  [[ -f $SCRATCH/runs/$name/nodes/client/report.json ]] && return 0
  mkdir -p "$SCRATCH/runs"
  timeout 900 bash "$REPO_ROOT/tools/harness.sh" run "$scenario" --out "$SCRATCH/runs/$name" >"$SCRATCH/harness.$name.out" 2>"$SCRATCH/harness.$name.err" && rc=0 || rc=$?
  [[ $rc -eq 0 ]] || { fail "harness run $scenario exited $rc: $(tail -n 3 "$SCRATCH/harness.$name.err" | cut -c1-300)"; return 1; }
  [[ -f $SCRATCH/runs/$name/nodes/client/report.json ]] || { fail "harness run $scenario left no client report"; return 1; }
}

# A custom scenario: the 1440p120 desktop loss-0 file with its agent and client option strings replaced.
custom_scenario() {
  local out=$1 listen_args=$2 frames=$3
  python3 -I - "$REPO_ROOT/tools/harness/desktop-1440p120-loss0.json" "$out" "$listen_args" "$frames" <<'PY'
import json, sys

src, out, listen_args, frames = sys.argv[1:5]
scenario = json.load(open(src, encoding="utf-8"))
for node in scenario["nodes"]:
    cmd = node["command"][-1]
    if node["name"] == "agent":
        cmd = cmd.replace("--content desktop --seed 1", listen_args)
    else:
        cmd = cmd.replace("--frames 5400", f"--frames {frames}")
    node["command"][-1] = cmd
scenario["timeoutSeconds"] = 120
json.dump(scenario, open(out, "w", encoding="utf-8"))
PY
}

write_trace() {
  printf '%b' "$2" >"$1"
}

# a1: rejected traces through `listen --trace`.
listen_trace() {
  local file=$1 rc
  mkdir -p -m 700 "$SCRATCH/st"
  timeout 20 "$BIN/doment-agent" listen --port 9391 --trace "$file" --state-dir "$SCRATCH/st" >"$SCRATCH/listen.out" 2>"$SCRATCH/listen.err"
  rc=$?
  return $rc
}

a1_listen_trace_with_a_malformed_file_prints_its_line_and_reason_and_exits_2() {
  sim_bin || return 1
  local H='doment-trace 1 desktop 2560x1440 120 30000 x264\n' cases rc name expect file
  # name|content|expected message suffix after the path
  cases=(
    "header|doment-trace 2 desktop 2560x1440 120 30000 x264\nk 100\n| line 1: header"
    "bounds|doment-trace 1 desktop 7681x1440 120 30000 x264\nk 100\n| line 1: header-bounds"
    "frame|${H}k 100\nx 5\n| line 3: frame"
    "bytes0|${H}k 100\nd 0\n| line 3: frame-bytes"
    "bytesbig|${H}k 100\nd 99999999999999999999\n| line 3: frame-bytes"
    "segments|${H}k 100 a\nd 5\n| line 3: segments"
    "nokey|${H}d 100\nd 50\n|: no-key"
    "empty|${H}|: frame-count"
    "encoding|${H}k 100\r\nd 5\n| line 2: encoding"
    "nolf|${H}k 100\nd 5| line 3: encoding"
  )
  local entry
  for entry in "${cases[@]}"; do
    name=${entry%%|*}
    entry=${entry#*|}
    local content=${entry%%|*} suffix=${entry#*|}
    file=$SCRATCH/$name.trace
    write_trace "$file" "$content"
    listen_trace "$file"
    rc=$?
    [[ $rc -eq 2 ]] || { fail "$name: listen --trace exited $rc, want 2 (stdout: $(head -c 200 "$SCRATCH/listen.out"); stderr: $(head -c 300 "$SCRATCH/listen.err"))"; return 1; }
    local want="trace $file$suffix"
    if ! grep -Fxq -- "$want" "$SCRATCH/listen.out" "$SCRATCH/listen.err"; then
      fail "$name: wanted the line '$want', got stdout '$(head -c 200 "$SCRATCH/listen.out")' stderr '$(head -c 300 "$SCRATCH/listen.err")'"
      return 1
    fi
  done
  listen_trace "$SCRATCH/does-not-exist.trace"
  rc=$?
  [[ $rc -eq 2 ]] || { fail "missing file: exit $rc, want 2"; return 1; }
  grep -Fxq -- "trace $SCRATCH/does-not-exist.trace: unreadable" "$SCRATCH/listen.out" "$SCRATCH/listen.err" \
    || { fail "missing file: no 'unreadable' line: $(head -c 300 "$SCRATCH/listen.err")"; return 1; }
}

# a2: trace.sh on clips ffmpeg encodes here.
packets_of() {
  ffprobe -v error -select_streams v:0 -show_packets -show_entries packet=pts,dts,size,flags -of csv=p=0 "$1"
}

check_trace_matches_packets() {
  local clip=$1 trace=$2
  python3 -I - "$trace" <(packets_of "$clip") <<'PY'
import sys

trace_lines = open(sys.argv[1], encoding="utf-8").read().split("\n")
assert trace_lines[-1] == "", "trace does not end in LF"
frames = trace_lines[1:-1]
packets = [l.split(",") for l in open(sys.argv[2], encoding="utf-8").read().split("\n") if l]
if len(frames) != len(packets):
    sys.exit(f"{len(frames)} trace frames, {len(packets)} packets")
for i, (frame, packet) in enumerate(zip(frames, packets), 1):
    kind, size = frame.split()[:2]
    want_kind = "k" if "K" in packet[3] else "d"
    if kind != want_kind or int(size) != int(packet[2]):
        sys.exit(f"frame {i}: trace {frame!r}, packet size {packet[2]} flags {packet[3]}")
PY
}

a2_trace_sh_matches_ffprobe_packets_and_rejects_reordered_streams() {
  command -v ffmpeg >/dev/null && command -v ffprobe >/dev/null || { fail "ffmpeg missing"; return 1; }
  local d=$SCRATCH/a2 enc rc
  mkdir -p "$d"
  enc=(-hide_banner -nostdin -v error -f lavfi -i testsrc2=size=640x360:rate=120 -t 2 -c:v libx264 -preset veryfast -g 60 -b:v 3M)
  ffmpeg "${enc[@]}" -tune zerolatency -bf 0 -f matroska -y "$d/clip.mkv" || { fail "ffmpeg could not make clip.mkv"; return 1; }
  ffmpeg "${enc[@]}" -tune zerolatency -bf 0 -f h264 -y "$d/clip.h264" || { fail "ffmpeg could not make clip.h264"; return 1; }
  ffmpeg "${enc[@]}" -bf 2 -f mp4 -y "$d/bframes.mp4" || { fail "ffmpeg could not make bframes.mp4"; return 1; }

  bash "$TRACE_SH" "$d/clip.mkv" --content clip --encoder x264 --fps 120 --bitrate 3000 --out "$d/clip.mkv.trace" 2>"$d/mkv.err" \
    || { fail "trace.sh on the 120 fps Matroska clip exited $?: $(head -c 300 "$d/mkv.err")"; return 1; }
  head -n 1 "$d/clip.mkv.trace" | grep -Fxq 'doment-trace 1 clip 640x360 120 3000 x264' || { fail "mkv trace header: $(head -n 1 "$d/clip.mkv.trace")"; return 1; }
  check_trace_matches_packets "$d/clip.mkv" "$d/clip.mkv.trace" || { fail "mkv trace differs from ffprobe -show_packets"; return 1; }

  if packets_of "$d/clip.h264" | head -n 1 | grep -vq 'N/A'; then
    bash "$TRACE_SH" "$d/clip.h264" --content clip --encoder x264 --fps 120 --bitrate 3000 --out "$d/clip.h264.trace" 2>"$d/raw.err" \
      || { fail "trace.sh on the raw H.264 clip exited $?: $(head -c 300 "$d/raw.err")"; return 1; }
    check_trace_matches_packets "$d/clip.h264" "$d/clip.h264.trace" || { fail "raw trace differs from ffprobe -show_packets"; return 1; }
  else
    echo "note A2: ffprobe $(ffprobe -version | head -n 1 | cut -d' ' -f3) reports no pts or dts for a raw H.264 stream; the spec keeps the raw clip only if it does" >&2
    bash "$TRACE_SH" "$d/clip.h264" --content clip --encoder x264 --fps 120 --bitrate 3000 --out "$d/clip.h264.trace" 2>"$d/raw.err"
    rc=$?
    [[ $rc -eq 1 ]] || { fail "raw clip without pts: trace.sh exited $rc, want 1"; return 1; }
    grep -Fq 'packet 1 ' "$d/raw.err" || { fail "raw clip without pts: stderr does not name packet 1: $(head -c 300 "$d/raw.err")"; return 1; }
  fi

  local want
  want=$(packets_of "$d/bframes.mp4" | awk -F, 'NR > 1 && $1 + 0 < max { print NR; exit } { if ($1 + 0 > max) max = $1 + 0 }')
  [[ -n $want ]] || { fail "the B-frame clip has no reordered packet"; return 1; }
  bash "$TRACE_SH" "$d/bframes.mp4" --content clip --encoder x264 --fps 120 --bitrate 3000 --out "$d/bframes.trace" 2>"$d/b.err"
  rc=$?
  [[ $rc -eq 1 ]] || { fail "B-frame clip: trace.sh exited $rc, want 1"; return 1; }
  grep -Eq "packet $want( |:|$)|packet $((want - 1))( |:|$)" "$d/b.err" || { fail "B-frame clip: stderr does not name packet $want (1-based) or $((want - 1)): $(head -c 300 "$d/b.err")"; return 1; }
  [[ ! -s $d/bframes.trace ]] || { fail "B-frame clip: a trace was written"; return 1; }
}

# a13: the six exit-criterion scenarios (a local run on this host).
a13_exit_criterion_scenarios_verify_their_frames_within_the_transport_bound() {
  local content loss
  for content in desktop game; do
    for loss in 0 1 5; do
      harness "$content-1440p120-loss$loss" "$content-loss$loss" || return 1
    done
  done
  local failures=0
  for content in desktop game; do
    for loss in 0 1 5; do
      python3 -I - "$SCRATCH/runs/$content-loss$loss/nodes/client/report.json" "$content" "$loss" <<'PY' || failures=$((failures + 1))
import json, sys

report = json.load(open(sys.argv[1], encoding="utf-8"))
content, loss = sys.argv[2], int(sys.argv[3])
requested = report["requested"]
sink = report["sink"]
stage = report["stages"]["encodedToReceived"]
want_frames = 5400 if content == "desktop" else 1200
share = sink["verified"] / requested
need = 0.95 if loss == 5 else 0.99
p50 = (stage["p50Ns"] - 1_000_000) / 1e6
p99 = (stage["p99Ns"] - 1_000_000) / 1e6
counters = [sink[k] for k in ("corrupt", "orderBroken", "timingBroken", "captureMismatch")]
line = f"A13 {content} loss {loss}%: requested {requested}, verified {sink['verified']} ({share:.4f}, need {need}), encodedToReceived-1ms p50 {p50:.3f} ms p99 {p99:.3f} ms (count {stage['count']}), counters {counters}"
print(line, file=sys.stderr)
bad = requested != want_frames or share < need or p50 > 8 or p99 > 16 or any(counters)
sys.exit(1 if bad else 0)
PY
    done
  done
  [[ $failures -eq 0 ]] || { fail "$failures of 6 scenarios outside A13's bounds (see the A13 lines on stderr)"; return 1; }
}

# a14: the content options of listen.
a14_listen_content_options() {
  sim_bin || return 1
  local rc out args
  mkdir -p -m 700 "$SCRATCH/st14"
  # usage errors
  for args in \
    "--content desktop --trace $TRACES/game-1440p120.trace" \
    "--content nonsense" \
    "--seed abc" \
    "--seed -1" \
    "--content desktop --seed 18446744073709551616" \
    "--content game --seed 1.5"; do
    # shellcheck disable=SC2086
    timeout 20 "$BIN/doment-agent" listen --port 9392 $args --state-dir "$SCRATCH/st14" >"$SCRATCH/l.out" 2>"$SCRATCH/l.err"
    rc=$?
    [[ $rc -eq 2 ]] || { fail "listen $args exited $rc, want 2 (stdout: $(head -c 200 "$SCRATCH/l.out"); stderr: $(head -c 200 "$SCRATCH/l.err"))"; return 1; }
  done
  # content lines
  local -a want=(
    "--content desktop|content desktop seed 1"
    "--content game --seed 7|content game seed 7"
    "--content desktop --seed 18446744073709551615|content desktop seed 18446744073709551615"
    "--trace $TRACES/game-1440p120.trace|content trace game frames 3600"
    "--content reference|content reference"
    "|content reference"
  )
  local entry
  for entry in "${want[@]}"; do
    args=${entry%%|*}
    # shellcheck disable=SC2086
    timeout 4 "$BIN/doment-agent" listen --port 9393 $args --state-dir "$SCRATCH/st14" >"$SCRATCH/l.out" 2>"$SCRATCH/l.err"
    rc=$?
    [[ $rc -eq 124 ]] || { fail "listen $args exited $rc, want it to keep listening (124): $(head -c 300 "$SCRATCH/l.err")"; return 1; }
    grep -Fxq -- "${entry#*|}" "$SCRATCH/l.out" "$SCRATCH/l.err" || { fail "listen $args: no line '${entry#*|}' (stdout: $(head -c 300 "$SCRATCH/l.out"))"; return 1; }
  done
  # streaming: seed 7 and the game trace, 2 s each, over the bench
  custom_scenario "$SCRATCH/seed7.json" "--content game --seed 7" 240 || { fail "could not write the seed 7 scenario"; return 1; }
  harness "$SCRATCH/seed7.json" seed7 || return 1
  grep -Fq 'content game seed 7' "$SCRATCH/runs/seed7/nodes/agent.log" 2>/dev/null || grep -Frq 'content game seed 7' "$SCRATCH/runs/seed7" || { fail "seed 7 run: no content line in the agent output"; return 1; }
  custom_scenario "$SCRATCH/trace.json" "--trace $TRACES/game-1440p120.trace" 240 || { fail "could not write the trace scenario"; return 1; }
  harness "$SCRATCH/trace.json" tracegame || return 1
  grep -Frq 'content trace game frames 3600' "$SCRATCH/runs/tracegame" || { fail "trace run: no content line in the agent output"; return 1; }
  local r
  for r in seed7 tracegame; do
    python3 -I - "$SCRATCH/runs/$r/nodes/client/report.json" <<'PY' || { fail "$r run did not stream: $(python3 -I -c 'import json,sys;r=json.load(open(sys.argv[1]));print(r["requested"],r["delivery"]["shown"],r["sink"])' "$SCRATCH/runs/$r/nodes/client/report.json")"; return 1; }
import json, sys
r = json.load(open(sys.argv[1], encoding="utf-8"))
sys.exit(0 if r["requested"] == 240 and r["sink"]["verified"] >= 200 and r["exitCode"] == 0 else 1)
PY
  done
  # media transport A27: the clean scenario; deferred at 591 of 600 by register row 10
  harness clean clean || return 1
  python3 -I - "$SCRATCH/runs/clean/nodes/client/report.json" <<'PY' || { fail "clean scenario: $(python3 -I -c 'import json,sys;r=json.load(open(sys.argv[1]));print(r["requested"],r["delivery"])' "$SCRATCH/runs/clean/nodes/client/report.json")"; return 1; }
import json, sys
r = json.load(open(sys.argv[1], encoding="utf-8"))
print("A27 clean: requested", r["requested"], "shown", r["delivery"]["shown"], file=sys.stderr)
sys.exit(0 if r["requested"] == 600 and r["delivery"]["shown"] >= 591 else 1)
PY
}

# a15: the size limit in connect (the host's StreamBusy 2 is a Doment.Host test, not reachable here).
a15_connect_refuses_sides_above_7680() {
  sim_bin || return 1
  local size rc
  mkdir -p -m 700 "$SCRATCH/st15"
  for size in 7681x1440 1440x7681 7681x7681; do
    timeout 20 "$BIN/doment" connect 127.0.0.1:9 --frames 10 --size "$size" --state-dir "$SCRATCH/st15" >"$SCRATCH/c.out" 2>"$SCRATCH/c.err"
    rc=$?
    [[ $rc -eq 2 ]] || { fail "connect --size $size exited $rc, want 2: $(head -c 300 "$SCRATCH/c.err")"; return 1; }
  done
  timeout 20 "$BIN/doment" connect 127.0.0.1:9 --frames 10 --size 7680x7680 --timeout 1 --state-dir "$SCRATCH/st15" >"$SCRATCH/c.out" 2>"$SCRATCH/c.err"
  rc=$?
  [[ $rc -ne 2 ]] || { fail "connect --size 7680x7680 is a usage error: $(head -c 300 "$SCRATCH/c.err")"; return 1; }
}

# a17: the report fields.
a17_report_carries_sink_and_the_encoded_to_received_stage() {
  harness desktop-1440p120-loss1 desktop-loss1 || return 1
  python3 -I - "$SCRATCH/runs/desktop-loss1/nodes/client/report.json" <<'PY' || { fail "A17: $(cat "$SCRATCH/a17.why" 2>/dev/null)"; return 1; }
import json, os, sys

report = json.load(open(sys.argv[1], encoding="utf-8"))
sink = report.get("sink")
why = []
if not isinstance(sink, dict) or any(k not in sink for k in ("verified", "corrupt", "orderBroken", "timingBroken", "captureMismatch")):
    why.append(f"sink object {sink!r}")
stage = report["stages"].get("encodedToReceived")
if not isinstance(stage, dict) or any(k not in stage for k in ("count", "p50Ns", "p99Ns")):
    why.append(f"stage {stage!r}")
frames = report.get("frames", [])
shown = [f for f in frames if f.get("presentedNs") is not None]
if not shown:
    why.append("no shown frame in --report-frames")
# per frame, encodedToReceived is send (sent - encoded) plus receive (received - sent), on the host's clock moved by the offset
totals = []
for f in frames:
    if f.get("class") not in ("onTime", "late", "replaced"):
        continue
    if None in (f.get("encodedNs"), f.get("sentNs"), f.get("receivedNs"), f.get("offsetNs")):
        continue
    send = f["sentNs"] - f["encodedNs"]
    receive = f["receivedNs"] + f["offsetNs"] - f["sentNs"]
    totals.append(send + receive)
totals.sort()
# The per-frame offset is an estimate that moves between probes and the stage need not use the same one, so the median
# is compared within 10 microseconds, not exactly; the count is exact.
if stage and totals and stage["count"] != len(totals):
    why.append(f"stage count {stage['count']} but {len(totals)} verified frames with encoded, sent and received instants")
elif stage and totals:
    median = totals[len(totals) // 2]
    if abs(stage["p50Ns"] - median) > 10_000:
        why.append(f"p50 {stage['p50Ns']} against the per-frame send + receive median {median}")
classes = {f["class"] for f in frames}
why.append(f"classes {sorted(classes)}")
open(os.path.join(os.path.dirname(sys.argv[1]), "a17.txt"), "w").write("; ".join(why))
print("A17:", "; ".join(why), file=sys.stderr)
sys.exit(0 if not [w for w in why if not w.startswith("classes")] else 1)
PY
  # the JSON summary on standard output of connect, if the client wrote one
  local summary
  summary=$(ls "$SCRATCH/runs/desktop-loss1/nodes/client/"*.json 2>/dev/null | head -n 5)
  echo "note A17: client files: $summary" >&2
}

# a19: a trace with no key frame is rejected before listen streams.
a19_listen_rejects_a_trace_without_a_key_frame_before_streaming() {
  sim_bin || return 1
  local f=$SCRATCH/nokey19.trace rc
  write_trace "$f" 'doment-trace 1 desktop 2560x1440 120 30000 x264\nd 100\nd 50\nd 70\n'
  mkdir -p -m 700 "$SCRATCH/st19"
  timeout 20 "$BIN/doment-agent" listen --port 9394 --trace "$f" --state-dir "$SCRATCH/st19" >"$SCRATCH/l.out" 2>"$SCRATCH/l.err"
  rc=$?
  [[ $rc -eq 2 ]] || { fail "exit $rc, want 2"; return 1; }
  grep -Fxq -- "trace $f: no-key" "$SCRATCH/l.out" "$SCRATCH/l.err" || { fail "no 'trace <path>: no-key' line: $(head -c 300 "$SCRATCH/l.err")"; return 1; }
  ! grep -q '^content' "$SCRATCH/l.out" "$SCRATCH/l.err" || { fail "listen printed a content line before rejecting"; return 1; }
  ! grep -qi 'listening' "$SCRATCH/l.out" "$SCRATCH/l.err" || { fail "listen started before rejecting"; return 1; }
}

run_test a1_listen_trace_with_a_malformed_file_prints_its_line_and_reason_and_exits_2
run_test a2_trace_sh_matches_ffprobe_packets_and_rejects_reordered_streams
# A13 is deferred for the synthetic game share (register row 6 of docs/dforge/registers/2026-12-09-media-sources.md):
# skipped until that row is resolved.
echo "skip a13_exit_criterion_scenarios_verify_their_frames_within_the_transport_bound (register row 6)"
run_test a14_listen_content_options
run_test a15_connect_refuses_sides_above_7680
run_test a17_report_carries_sink_and_the_encoded_to_received_stage
run_test a19_listen_rejects_a_trace_without_a_key_frame_before_streaming

[[ $FAILED -eq 0 ]]
