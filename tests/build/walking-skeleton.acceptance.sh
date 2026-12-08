#!/usr/bin/env bash
# Acceptance tests of the walking skeleton spec that run outside the test projects, named by its acceptance numbers.
# Usage: bash tests/build/walking-skeleton.acceptance.sh [<extended regex on the test name>]
set -uo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd -P)
FILTER=${1:-}

# The CI job's own values must never reach a case.
unset DOMENT_CI_SCOPE DOMENT_CHECK_TEST_MODULES DOMENT_CHECK_TIMING_TESTS ACCEPT_CHECK_LOG \
  DOMENT_GATE_PIN_ON_MASTER DOMENT_GATE_NO_FETCH GITHUB_ACTIONS

# The agents these suites start keep their state out of $HOME until each passes its own --state-dir.
export XDG_DATA_HOME="$(mktemp -d)"
[[ -n $XDG_DATA_HOME ]] || {
  echo "cannot create a temporary directory" >&2
  exit 1
}

OUTSIDE=$(mktemp -d "${TMPDIR:-/tmp}/doment-skeleton-qa.XXXXXX") && [[ -n $OUTSIDE ]] || {
  echo "cannot create a temporary directory" >&2
  exit 1
}
LISTEN_PID=
trap '[[ -z $LISTEN_PID ]] || kill "$LISTEN_PID" 2> /dev/null; rm -rf "$OUTSIDE" "$XDG_DATA_HOME"' EXIT
trap 'exit 143' TERM INT

# The apphosts run here start on the runtime of the dotnet on PATH, as build/check.sh's do.
DOTNET_ROOT=$(dirname "$(readlink -f "$(command -v dotnet)")")
export DOTNET_ROOT

AGENT_USAGE='usage: doment-agent [--version | --help] | listen --port <n> [--bind <ipv4>] [--encode-ms <n>] [--state-dir <dir>]
       | pair [--timeout <s>] [--yes] [--state-dir <dir>] | devices [revoke <id>] [--state-dir <dir>]'
CLI_USAGE='usage: doment [--version | --help] | connect <ipv4>:<port> (--frames <n> | --duration <s>) [--fps <n>] [--size <w>x<h>] [--timeout <s>] [--refresh <hz>] [--deadline-ms <n>] [--decode-ms <n>] [--transport auto|udp|tcp] [--bitrate <kbps>] [--max-bitrate <kbps>] [--fixed-bitrate <kbps>] [--report <path> [--report-frames]] [--host <id>] [--state-dir <dir>]
       | pair <ipv4>:<port> [--name <text>] [--yes] [--state-dir <dir>] | hosts [remove <id>] [--state-dir <dir>]'

OUT=
ERR=
RC=
ELAPSED_MS=
CASE=
FAILS=()

case_() { CASE=$1; }
note() { FAILS+=("[$CASE] $1"); }
eq() { [[ $1 == "$2" ]] || note "expected '$2', got '$1' ($3)"; }

# timed <limit seconds> <command...>: standard output in OUT, standard error in ERR, the exit code in RC and the
# wall time in ELAPSED_MS.
timed() {
  local limit=$1 start end
  shift
  start=${EPOCHREALTIME/./}
  OUT=$(timeout -k 5 "$limit" "$@" 2>"$OUTSIDE/err") && RC=0 || RC=$?
  end=${EPOCHREALTIME/./}
  ERR=$(<"$OUTSIDE/err")
  ELAPSED_MS=$(((end - start) / 1000))
}

# usage_error <release usage> <executable> <arguments...>: the command prints the usage line and exits 2.
usage_error() {
  local usage=$1
  shift
  timed 10 "$@"
  eq "$RC" 2 "exit code"
  eq "$ERR" "$usage" "standard error"
  eq "$OUT" "" "standard output"
  ((ELAPSED_MS <= 1000)) || note "answered after ${ELAPSED_MS} ms"
}

t_A16() {
  local proj name dir agent cli state port i
  for proj in src/Doment.Agent/Doment.Agent.csproj src/Doment.Cli/Doment.Cli.csproj; do
    name=doment-agent
    [[ $proj == src/Doment.Cli/* ]] && name=doment
    case_ "release build of $name"
    dir=$OUTSIDE/release-$name
    if ! (cd "$REPO_ROOT" && timeout 900 dotnet build "$proj" -c Release -o "$dir" --disable-build-servers -nologo -v q) \
      > "$OUTSIDE/build.log" 2>&1; then
      note "the release build of $proj failed: $(tail -n 5 "$OUTSIDE/build.log" | cut -c1-300)"
      return
    fi
  done
  agent=$OUTSIDE/release-doment-agent/doment-agent
  cli=$OUTSIDE/release-doment/doment
  state=$OUTSIDE/release-state

  # A31: --yes stays in simulation builds, and the release usage line does not name it.
  case_ "release doment-agent pair --yes"
  usage_error "${AGENT_USAGE/'[--yes] '/}" "$agent" pair --yes
  case_ "release doment-agent --yes"
  usage_error "${AGENT_USAGE/'[--yes] '/}" "$agent" --yes
  case_ "release doment pair 127.0.0.1:1 --yes"
  usage_error "${CLI_USAGE/'[--yes] '/}" "$cli" pair 127.0.0.1:1 --yes
  case_ "release doment --yes"
  usage_error "${CLI_USAGE/'[--yes] '/}" "$cli" --yes

  case_ "release doment-agent listen"
  # A background command of a script ignores SIGINT unless its disposition is put back.
  env --default-signal=INT "$agent" listen --port 0 --bind 127.0.0.1 --state-dir "$state/agent" 2> "$OUTSIDE/listen.err" &
  LISTEN_PID=$!
  for ((i = 0; i < 150; i++)); do
    grep -q '^dscp ' "$OUTSIDE/listen.err" 2> /dev/null && break
    kill -0 "$LISTEN_PID" 2> /dev/null || break
    sleep 0.1
  done
  port=$(sed -n 's/^listening 127\.0\.0\.1:\([0-9]*\)$/\1/p' "$OUTSIDE/listen.err")
  [[ -n $port ]] || note "no listening line: $(head -n 5 "$OUTSIDE/listen.err" | cut -c1-300)"
  grep -Eq '^dscp (34|off (unsupported|failed))$' "$OUTSIDE/listen.err" \
    || note "no dscp line: $(head -n 5 "$OUTSIDE/listen.err" | cut -c1-300)"

  if [[ -n $port ]]; then
    case_ "release doment connect to a host that is not paired"
    timed 20 "$cli" connect "127.0.0.1:$port" --frames 1 --state-dir "$state/client"
    eq "$RC" 7 "exit code; standard error: $ERR"
    [[ $OUT == '{"session":'* ]] || note "standard output is not the summary: $OUT"
    [[ $ERR == "untrusted host 127.0.0.1:$port key "* ]] || note "standard error: $ERR"

    case_ "release doment pair with no pairing window"
    timed 20 "$cli" pair "127.0.0.1:$port" --state-dir "$state/client" < /dev/null
    eq "$RC" 5 "exit code; standard error: $ERR"
    eq "$ERR" "127.0.0.1:$port is not accepting pairings" "standard error"
  fi

  case_ "release doment-agent devices"
  timed 20 "$agent" devices --state-dir "$state/agent"
  eq "$RC" 0 "exit code; standard error: $ERR"
  eq "$OUT" "" "standard output"

  case_ "release doment-agent listen until SIGINT"
  if kill -0 "$LISTEN_PID" 2> /dev/null; then
    kill -INT "$LISTEN_PID"
    wait "$LISTEN_PID" && RC=0 || RC=$?
    eq "$RC" 0 "exit code; standard error: $(tail -n 3 "$OUTSIDE/listen.err" | cut -c1-300)"
  else
    wait "$LISTEN_PID" && RC=0 || RC=$?
    note "listen ended by itself with exit code $RC: $(tail -n 3 "$OUTSIDE/listen.err" | cut -c1-300)"
  fi
  LISTEN_PID=

  case_ "release doment-agent pair with no agent"
  timed 20 "$agent" pair --state-dir "$state/none" < /dev/null
  eq "$RC" 1 "exit code; standard error: $ERR"
  eq "$ERR" "no agent answers on $state/none/control.sock" "standard error"

  case_ "release doment hosts"
  timed 20 "$cli" hosts --state-dir "$state/client"
  eq "$RC" 0 "exit code; standard error: $ERR"
  eq "$OUT" "" "standard output"
}

t_A19() {
  local bin=$REPO_ROOT/artifacts/simulation/bin
  case_ "tools/simulation.sh build from outside the checkout"
  OUT=$(cd "$OUTSIDE" && timeout 900 bash "$REPO_ROOT/tools/simulation.sh" build 2>"$OUTSIDE/simulation.err") && RC=0 || RC=$?
  eq "$RC" 0 "exit code; standard error: $(tail -n 5 "$OUTSIDE/simulation.err" | cut -c1-300)"
  eq "$OUT" "$bin" "standard output"
  local name usage
  for name in doment-agent doment; do
    case_ "$name --help"
    [[ -x $bin/$name ]] || {
      note "$bin/$name is not an executable"
      continue
    }
    usage=$AGENT_USAGE
    [[ $name == doment ]] && usage=$CLI_USAGE
    timed 30 "$bin/$name" --help
    eq "$RC" 0 "exit code; standard error: $ERR"
    eq "$OUT" "$usage" "standard output"
  done
}

# ---------------------------------------------------------------------------

declare -A DESC=(
  [A16]="a release build runs listen, pair, devices, connect and hosts and answers --yes with its usage line"
  [A19]="tools/simulation.sh build from outside the checkout"
)

RESULT_FAIL=0
RESULT_PASS=0
for fn in $(declare -F | awk '{print $3}' | grep -E '^t_A[0-9]+$' | sort -t A -k2 -n); do
  n=${fn#t_}
  [[ -z $FILTER || $n =~ $FILTER ]] || continue
  FAILS=()
  CASE=
  "$fn"
  if [[ ${#FAILS[@]} -eq 0 ]]; then
    echo "ok   $n: ${DESC[$n]}"
    RESULT_PASS=$((RESULT_PASS + 1))
  else
    echo "FAIL $n: ${DESC[$n]}"
    printf '       %s\n' "${FAILS[@]}"
    RESULT_FAIL=$((RESULT_FAIL + 1))
  fi
done
echo "$RESULT_PASS passed, $RESULT_FAIL failed"
[[ $RESULT_FAIL -eq 0 ]]
