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
cleanup() { rm -rf "$SCRATCH"; }
trap cleanup EXIT
trap 'exit 143' TERM INT

TRACE_SH=$REPO_ROOT/tools/media-traces/trace.sh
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

run_test a2_trace_matches_ffprobe
run_test missing_ffmpeg_named

[[ $FAILED -eq 0 ]]
