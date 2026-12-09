#!/usr/bin/env bash
# Acceptance tests of the media sources spec that run outside the test projects.
# Usage: bash tests/build/media-sources.acceptance.sh [<extended regex on the test name>]
set -uo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd -P)
FILTER=${1:-}
TIMING_TESTS=${DOMENT_CHECK_TIMING_TESTS-}

unset DOMENT_CI_SCOPE DOMENT_CHECK_TEST_MODULES DOMENT_CHECK_TIMING_TESTS ACCEPT_CHECK_LOG \
  DOMENT_GATE_PIN_ON_MASTER DOMENT_GATE_NO_FETCH GITHUB_ACTIONS

# ffmpeg is build-and-test-only tool B4; without it no statement here can run, so its absence is named first.
command -v ffmpeg > /dev/null 2>&1 || { echo "ffmpeg missing on the runner"; exit 1; }
command -v ffprobe > /dev/null 2>&1 || { echo "ffprobe missing on the runner"; exit 1; }
# Captured first: with pipefail, grep -q closing the pipe early would fail the pipeline through ffmpeg's SIGPIPE.
ENCODERS=$(timeout 60 ffmpeg -hide_banner -encoders 2> /dev/null)
grep -q libx264 <<< "$ENCODERS" || { echo "libx264 missing on the runner"; exit 1; }

SCRATCH=$(mktemp -d "${TMPDIR:-/tmp}/doment-sources-qa.XXXXXX") && [[ -n $SCRATCH ]] || {
  echo "cannot create a temporary directory" >&2
  exit 1
}
LISTEN_PID=
cleanup() {
  [[ -z $LISTEN_PID ]] || kill "$LISTEN_PID" 2>/dev/null
  rm -rf "$SCRATCH"
}
trap cleanup EXIT
trap 'exit 143' TERM INT

# The apphosts run here start on the runtime of the dotnet on PATH, as build/check.sh's do.
DOTNET_ROOT=$(dirname "$(readlink -f "$(command -v dotnet)")")
export DOTNET_ROOT

TRACE_SH=$REPO_ROOT/tools/media-traces/trace.sh
GAME_TRACE=$REPO_ROOT/tools/media-traces/game-1440p120.trace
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

# wait_for <pattern> <file> <process id>: until a line of the file matches, the process ends or 20 s pass.
wait_for() {
  local i
  for ((i = 0; i < 200; i++)); do
    grep -Eq -- "$1" "$2" 2>/dev/null && return 0
    kill -0 "$3" 2>/dev/null || return 1
    sleep 0.1
  done
  return 1
}

# Release doment-agent and doment, built once into $AGENT and $CLI.
BIN=$SCRATCH/bin
AGENT=$BIN/agent/doment-agent
CLI=$BIN/cli/doment
BUILD_STATE=
release_bins() {
  [[ $BUILD_STATE == done ]] && return 0
  [[ -z $BUILD_STATE ]] || { fail "the release build failed in an earlier test"; return 1; }
  BUILD_STATE=failed
  local proj out
  mkdir -p "$BIN"
  for proj in Agent Cli; do
    out=$BIN/agent
    [[ $proj == Cli ]] && out=$BIN/cli
    (cd "$REPO_ROOT" && timeout 900 dotnet build "src/Doment.$proj/Doment.$proj.csproj" -c Release -o "$out" \
      --disable-build-servers -nologo -v q) > "$BIN/build.log" 2>&1 ||
      { fail "the release build of Doment.$proj failed: $(tail -n 5 "$BIN/build.log" | cut -c1-300)"; return 1; }
  done
  BUILD_STATE=done
}

# listen_once <directory> <listen options...>: starts release listen on a loopback port, stops it once it listens or
# ends, and leaves its standard error in <directory>/err and its exit status in <directory>/rc.
listen_once() {
  local d=$1
  shift
  mkdir -p "$d"
  # A background command of a script ignores SIGINT unless its disposition is put back.
  env --default-signal=INT timeout 60 "$AGENT" listen --port 0 --bind 127.0.0.1 --state-dir "$d/state" "$@" 2> "$d/err" &
  LISTEN_PID=$!
  wait_for '^listening ' "$d/err" "$LISTEN_PID" && kill -INT "$LISTEN_PID" 2> /dev/null
  wait "$LISTEN_PID"
  echo $? > "$d/rc"
  LISTEN_PID=
}

USAGE_FIRST='usage: doment-agent [--version | --help] | listen --port <n> '

# clip <out.mkv> <ffmpeg x264 options...>: 2 s of testsrc2 at 320 × 180 and 120 fps, encoded with libx264 into
# Matroska as record-nvenc.sh muxes.
clip() {
  local out=$1
  shift
  timeout 120 ffmpeg -v error -y -f lavfi -i testsrc2=size=320x180:rate=120 -t 2 -c:v libx264 "$@" -f matroska "$out"
}

# The raw H.264 clip of A2 is left out: ffprobe reports no pts or dts for a raw stream (N/A on this host,
# 2026-12-09), so trace.sh refuses it by design (spec section 4, F12).
a2_trace_matches_ffprobe() {
  local d=$SCRATCH/a2
  mkdir -p "$d"
  clip "$d/plain.mkv" -bf 0 || { fail "ffmpeg could not encode the clip"; return 1; }
  bash "$TRACE_SH" "$d/plain.mkv" --content t --encoder x264 --fps 120 --bitrate 2000 --out "$d/plain.trace" \
    2> "$d/plain.err" || { fail "trace.sh failed on the clip: $(cat "$d/plain.err")"; return 1; }
  [[ $(head -1 "$d/plain.trace") == "doment-trace 1 t 320x180 120 2000 x264" ]] ||
    { fail "header '$(head -1 "$d/plain.trace")'"; return 1; }
  timeout 120 ffprobe -v error -select_streams v:0 -show_entries packet=size,flags -of csv=p=0 "$d/plain.mkv" |
    awk -F, '{ print (substr($2, 1, 1) == "K" ? "k" : "d") " " $1 }' > "$d/expected"
  tail -n +2 "$d/plain.trace" > "$d/actual"
  [[ $(wc -l < "$d/expected") -ge 240 ]] || { fail "ffprobe listed $(wc -l < "$d/expected") packets"; return 1; }
  cmp -s "$d/expected" "$d/actual" || { fail "frame lines differ from ffprobe: $(diff "$d/expected" "$d/actual" | head -3)"; return 1; }

  # MPEG-TS, not Matroska: Matroska gives the first B-frame packets no dts, which trace.sh refuses as missing before
  # any reordering shows.
  timeout 120 ffmpeg -v error -y -f lavfi -i testsrc2=size=320x180:rate=120 -t 2 -c:v libx264 -bf 2 -f mpegts \
    "$d/reordered.ts" || { fail "ffmpeg could not encode the B-frame clip"; return 1; }
  local first
  first=$(timeout 120 ffprobe -v error -select_streams v:0 -show_entries packet=pts -of csv=p=0 "$d/reordered.ts" |
    awk 'NR > 1 && $1 + 0 < top { print NR; exit } NR == 1 || $1 + 0 > top { top = $1 + 0 }')
  [[ -n $first ]] || { fail "the -bf 2 clip has no reordered packet"; return 1; }
  bash "$TRACE_SH" "$d/reordered.ts" --content t --encoder x264 --fps 120 --bitrate 2000 --out "$d/reordered.trace" \
    2> "$d/reordered.err"
  local rc=$?
  [[ $rc -eq 1 ]] || { fail "trace.sh exited $rc on the -bf 2 clip"; return 1; }
  grep -q "^packet $first is reordered" "$d/reordered.err" ||
    { fail "trace.sh did not name packet $first: $(cat "$d/reordered.err")"; return 1; }

  local packets
  packets=$(wc -l < "$d/expected")
  yes still | head -n $((packets - 1)) > "$d/short.segments"
  bash "$TRACE_SH" "$d/plain.mkv" --content t --encoder x264 --fps 120 --bitrate 2000 --out "$d/short.trace" \
    --segments "$d/short.segments" 2> "$d/short.err"
  rc=$?
  [[ $rc -eq 1 ]] || { fail "trace.sh exited $rc with a segments file one line short"; return 1; }
}

missing_ffmpeg_named() {
  local bin=$SCRATCH/nobin t
  mkdir -p "$bin"
  for t in bash dirname mktemp rm; do ln -sf "$(command -v "$t")" "$bin/$t"; done
  local out rc
  out=$(env -i PATH="$bin" HOME="$SCRATCH" bash "$REPO_ROOT/tests/build/media-sources.acceptance.sh" '^$' 2>&1)
  rc=$?
  [[ $rc -ne 0 ]] || { fail "the script passed without ffmpeg"; return 1; }
  [[ $(head -1 <<< "$out") == "ffmpeg missing on the runner" ]] || { fail "first line '$(head -1 <<< "$out")'"; return 1; }
}

a14_content_options() {
  release_bins || return 1
  local d=$SCRATCH/a14 run rc
  local -A lines=(
    [desktop]="content desktop seed 1"
    [game7]="content game seed 7"
    [trace]="content trace game frames 3600"
    [none]="content reference"
    [reference7]="content reference"
  )
  listen_once "$d/desktop" --content desktop
  listen_once "$d/game7" --content game --seed 7
  listen_once "$d/trace" --trace "$GAME_TRACE"
  listen_once "$d/none"
  listen_once "$d/reference7" --seed 7 --content reference
  for run in desktop game7 trace none reference7; do
    [[ $(<"$d/$run/rc") == 0 ]] || { fail "listen ($run) exited $(<"$d/$run/rc"): $(head -n 3 "$d/$run/err" | cut -c1-300)"; return 1; }
    grep -q '^listening ' "$d/$run/err" || { fail "listen ($run) did not listen: $(head -n 3 "$d/$run/err" | cut -c1-300)"; return 1; }
    [[ $(grep -c '^content ' "$d/$run/err") == 1 ]] && grep -Fxq "${lines[$run]}" "$d/$run/err" ||
      { fail "listen ($run) content lines: $(grep '^content ' "$d/$run/err" | tr '\n' ';')"; return 1; }
  done

  local -a bad
  for run in conflict film negative; do
    case $run in
      conflict) bad=(--content desktop --trace x) ;;
      film) bad=(--content film) ;;
      negative) bad=(--seed -1) ;;
    esac
    timeout 20 "$AGENT" listen --port 0 --state-dir "$d/$run" "${bad[@]}" > /dev/null 2> "$d/$run.err"
    rc=$?
    [[ $rc -eq 2 ]] || { fail "listen ${bad[*]} exited $rc"; return 1; }
    [[ $(head -n 1 "$d/$run.err") == "$USAGE_FIRST"* ]] || { fail "listen ${bad[*]} printed '$(head -n 1 "$d/$run.err")'"; return 1; }
  done
}

a1_bad_trace_exits_2() {
  release_bins || return 1
  local d=$SCRATCH/a1 rc
  mkdir -p "$d"
  printf 'doment-trace 1 t 320x180 120 2000 x264\nk 100\nx 10\nd 50\n' > "$d/frame.trace"
  printf 'doment-trace 1 t 320x180 120 2000 x264\nd 100\nd 50\n' > "$d/nokey.trace"
  timeout 20 "$AGENT" listen --port 0 --state-dir "$d/state" --trace "$d/frame.trace" > /dev/null 2> "$d/frame.err"
  rc=$?
  [[ $rc -eq 2 ]] || { fail "listen with a bad frame line exited $rc"; return 1; }
  grep -Fxq "trace $d/frame.trace line 3: frame" "$d/frame.err" || { fail "bad frame line printed '$(head -n 2 "$d/frame.err")'"; return 1; }
  timeout 20 "$AGENT" listen --port 0 --state-dir "$d/state" --trace "$d/nokey.trace" > /dev/null 2> "$d/nokey.err"
  rc=$?
  [[ $rc -eq 2 ]] || { fail "listen with no key frame exited $rc"; return 1; }
  grep -Fxq "trace $d/nokey.trace: no-key" "$d/nokey.err" || { fail "no key frame printed '$(head -n 2 "$d/nokey.err")'"; return 1; }
  ! grep -q '^listening ' "$d/frame.err" "$d/nokey.err" || { fail "listen listened with a rejected trace"; return 1; }
}

a2_converted_trace_is_accepted() {
  release_bins || return 1
  local d=$SCRATCH/a2-listen
  mkdir -p "$d"
  clip "$d/plain.mkv" -bf 0 || { fail "ffmpeg could not encode the clip"; return 1; }
  bash "$TRACE_SH" "$d/plain.mkv" --content t --encoder x264 --fps 120 --bitrate 2000 --out "$d/plain.trace" \
    2> "$d/trace.err" || { fail "trace.sh failed on the clip: $(cat "$d/trace.err")"; return 1; }
  listen_once "$d/run" --trace "$d/plain.trace"
  [[ $(<"$d/run/rc") == 0 ]] || { fail "listen exited $(<"$d/run/rc"): $(head -n 3 "$d/run/err" | cut -c1-300)"; return 1; }
  grep -Fxq "content trace t frames 240" "$d/run/err" || { fail "content lines: $(grep '^content ' "$d/run/err" | tr '\n' ';')"; return 1; }
  grep -q '^listening ' "$d/run/err" || { fail "listen did not listen: $(head -n 3 "$d/run/err" | cut -c1-300)"; return 1; }
}

# A Windows ffprobe under Git Bash ends its lines with CR LF (the owner's NVENC conversion path): a stand-in ffprobe
# that appends CR to every line must give the same trace as the real one.
trace_strips_carriage_returns() {
  local d=$SCRATCH/crlf real
  mkdir -p "$d/bin"
  clip "$d/plain.mkv" -bf 0 || { fail "ffmpeg could not encode the clip"; return 1; }
  real=$(command -v ffprobe)
  printf '#!/usr/bin/env bash\n"%s" "$@" | sed '"'"'s/$/\\r/'"'"'\nexit "${PIPESTATUS[0]}"\n' "$real" > "$d/bin/ffprobe"
  chmod +x "$d/bin/ffprobe"
  bash "$TRACE_SH" "$d/plain.mkv" --content t --encoder x264 --fps 120 --bitrate 2000 --out "$d/lf.trace" \
    2> "$d/lf.err" || { fail "trace.sh failed on LF output: $(cat "$d/lf.err")"; return 1; }
  PATH="$d/bin:$PATH" bash "$TRACE_SH" "$d/plain.mkv" --content t --encoder x264 --fps 120 --bitrate 2000 \
    --out "$d/crlf.trace" 2> "$d/crlf.err" || { fail "trace.sh failed on CR LF output: $(cat "$d/crlf.err")"; return 1; }
  cmp -s "$d/lf.trace" "$d/crlf.trace" || { fail "the CR LF trace differs from the LF trace"; return 1; }
  ! grep -q $'\r' "$d/crlf.trace" || { fail "the CR LF trace holds a CR"; return 1; }
}

# stream_source <directory> <listen options...>: release listen with the options, a pairing answered on standard input
# and a 600-frame 2560 × 1440 connect at 120 fps over loopback; fails unless every sink counter but verified is 0 and
# the sink verified every complete frame. Fewer than 600 may complete: the host's congestion control skips frames of
# the game sources at connect's default target (11 of 600 for game seed 7, 2026-12-10).
stream_source() {
  local d=$1 port pair_pid rc
  shift
  mkdir -p "$d"
  env --default-signal=INT timeout 300 "$AGENT" listen --port 0 --bind 127.0.0.1 --state-dir "$d/agent" "$@" 2> "$d/listen.err" &
  LISTEN_PID=$!
  wait_for '^listening ' "$d/listen.err" "$LISTEN_PID" || { fail "listen $* did not listen: $(head -n 3 "$d/listen.err" | cut -c1-300)"; return 1; }
  port=$(sed -n 's/^listening 127\.0\.0\.1:\([0-9]*\)$/\1/p' "$d/listen.err")
  (echo y | timeout 60 "$AGENT" pair --timeout 30 --state-dir "$d/agent" > "$d/agent-pair.out" 2>&1) &
  pair_pid=$!
  wait_for 'waiting for a device' "$d/agent-pair.out" "$pair_pid" || { fail "doment-agent pair opened no window: $(head -n 3 "$d/agent-pair.out" | cut -c1-300)"; return 1; }
  echo y | timeout 60 "$CLI" pair "127.0.0.1:$port" --name qa --state-dir "$d/client" > "$d/client-pair.out" 2>&1 ||
    { fail "doment pair exited $?: $(tail -n 3 "$d/client-pair.out" | cut -c1-300)"; return 1; }
  wait "$pair_pid" || { fail "doment-agent pair exited $?"; return 1; }
  timeout 120 "$CLI" connect "127.0.0.1:$port" --frames 600 --size 2560x1440 --fps 120 --state-dir "$d/client" \
    > "$d/connect.out" 2> "$d/connect.err"
  rc=$?
  kill -INT "$LISTEN_PID" 2> /dev/null
  wait "$LISTEN_PID"
  LISTEN_PID=
  [[ $rc -eq 0 ]] || { fail "connect to listen $* exited $rc: $(tail -n 3 "$d/connect.err" | cut -c1-300)"; return 1; }
  python3 -I -c '
import json, sys
s = json.loads(open(sys.argv[1]).read().splitlines()[-1])
sink = s.get("sink") or {}
why = []
for k in ("corrupt", "orderBroken", "timingBroken", "captureMismatch"):
    if sink.get(k) != 0:
        why.append("sink.%s %s" % (k, sink.get(k)))
if not s.get("complete") or sink.get("verified") != s.get("complete"):
    why.append("complete %s sink.verified %s" % (s.get("complete"), sink.get("verified")))
print("; ".join(why), "(congestionSkips %s)" % s.get("congestionSkips"))
sys.exit(1 if why else 0)
' "$d/connect.out" > "$d/why" 2>&1 || { fail "listen $*: $(cut -c1-300 "$d/why")"; return 1; }
}

a14_release_listen_streams_each_source() {
  release_bins || return 1
  local d=$SCRATCH/a14-stream
  stream_source "$d/desktop" --content desktop || return 1
  stream_source "$d/game" --content game --seed 7 || return 1
  stream_source "$d/trace" --trace "$GAME_TRACE" || return 1
  # With no option listen streams reference: media transport's A27 case, rerun as it stands.
  timeout 1800 bash "$REPO_ROOT/tests/build/media-transport.acceptance.sh" '^a27_' > "$d/a27.out" 2>&1 ||
    { fail "media transport's a27 failed: $(grep -E '^(FAIL|ok)' "$d/a27.out" | cut -c1-300)"; return 1; }
}

# harness <scenario> <directory>: runs the scenario on the bench; the client's report is <directory>/nodes/client/report.json.
harness() {
  local rc
  timeout 1800 bash "$REPO_ROOT/tools/harness.sh" run "$1" --out "$2" > "$2.stdout" 2> "$2.stderr" && rc=0 || rc=$?
  [[ $rc -eq 0 ]] || { fail "tools/harness.sh run $1 exited $rc: $(tail -n 5 "$2.stderr" | cut -c1-300)"; return 1; }
  [[ -f $2/nodes/client/report.json ]] || { fail "tools/harness.sh run $1 left no client report"; return 1; }
}

# The six M2 exit-criterion scenarios (A13). The share and latency bounds are wall-clock bounds: under
# DOMENT_CHECK_TIMING_TESTS=skip they are printed as notices, not asserted. A floor above 0 replaces the share: verified
# at least the floor and verified plus congestion skips at least the share (media-sources register row 6, Fable ruling
# t15-a12: game loss 0 and 1 verified 1,187 of 1,200 with 13 congestion skips in every local run, 2026-12-10).
a13_exit_scenarios() {
  local d=$SCRATCH/a13 content loss name floor bounds=assert
  [[ $TIMING_TESTS == skip ]] && bounds=notice
  mkdir -p "$d"
  for content in desktop game; do
    for loss in 0 1 5; do
      name=$content-1440p120-loss$loss
      floor=0
      [[ $content == game && $loss != 5 ]] && floor=1187
      harness "$name" "$d/$name" || return 1
      python3 -I -c '
import json, sys
name, loss, bounds, floor = sys.argv[2], int(sys.argv[3]), sys.argv[4], int(sys.argv[5])
report = json.load(open(sys.argv[1], encoding="utf-8"))
why = []
sink = report.get("sink")
stage = (report.get("stages") or {}).get("encodedToReceived")
if sink is None or stage is None:
    print("%s: the report has no %s" % (name, "sink" if sink is None else "stages.encodedToReceived"))
    sys.exit(1)
for k in ("corrupt", "orderBroken", "timingBroken", "captureMismatch"):
    if sink.get(k) != 0:
        why.append("sink.%s %s" % (k, sink.get(k)))
requested = report["requested"]
share = 95 if loss == 5 else 99
ms = 1000000
p50, p99 = stage["p50Ns"] - ms, stage["p99Ns"] - ms
skips = report["congestionSkips"]
if floor > 0:
    shared = sink["verified"] >= floor and 100 * (sink["verified"] + skips) >= share * requested
else:
    shared = 100 * sink["verified"] >= share * requested
values = "verified %d of %d (at least %d%%, floor %d), congestionSkips %d, encodedToReceived less 1 ms p50 %d ns, p99 %d ns" % (
    sink["verified"], requested, share, floor, skips, p50, p99)
if bounds == "notice":
    print("::notice::a13 %s: %s" % (name, values))
elif not shared or p50 > 8 * ms or p99 > 16 * ms:
    why.append(values)
if why:
    print("%s: %s" % (name, "; ".join(why)))
    sys.exit(1)
' "$d/$name/nodes/client/report.json" "$name" "$loss" "$bounds" "$floor" > "$d/$name.why" 2>&1 ||
        { fail "$(cut -c1-400 "$d/$name.why")"; return 1; }
      grep '^::notice::' "$d/$name.why" || true
    done
  done
}

run_test a2_trace_matches_ffprobe
run_test missing_ffmpeg_named
run_test a14_content_options
run_test a1_bad_trace_exits_2
run_test a2_converted_trace_is_accepted
run_test trace_strips_carriage_returns
run_test a14_release_listen_streams_each_source
run_test a13_exit_scenarios

[[ $FAILED -eq 0 ]]
