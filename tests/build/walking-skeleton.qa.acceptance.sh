#!/usr/bin/env bash
# Independent acceptance tests (A16, A19 and A21) of the walking skeleton spec, written from the spec text.
# Usage: bash tests/build/walking-skeleton.qa.acceptance.sh [<extended regex on the test name>]
# The A21 cases run the repository's gates 1 to 4 (about 15 minutes in all).
set -uo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd -P)
FILTER=${1:-}

unset DOMENT_CI_SCOPE DOMENT_CHECK_TEST_MODULES DOMENT_CHECK_TIMING_TESTS ACCEPT_CHECK_LOG \
  DOMENT_GATE_PIN_ON_MASTER DOMENT_GATE_NO_FETCH DOMENT_CI_PIN_ON_MASTER GITHUB_ACTIONS

# The agents these suites start keep their state out of $HOME until each passes its own --state-dir.
export XDG_DATA_HOME="$(mktemp -d)"
[[ -n $XDG_DATA_HOME ]] || {
  echo "cannot create a temporary directory" >&2
  exit 1
}

OUTSIDE=$(mktemp -d "${TMPDIR:-/tmp}/doment-skeleton-qa-acc.XXXXXX") && [[ -n $OUTSIDE ]] || {
  echo "cannot create a temporary directory" >&2
  exit 1
}
LISTEN_PID=
trap '[[ -z $LISTEN_PID ]] || kill "$LISTEN_PID" 2>/dev/null; rm -rf "$OUTSIDE" "$XDG_DATA_HOME"' EXIT
trap 'exit 143' TERM INT

DOTNET_ROOT=$(dirname "$(readlink -f "$(command -v dotnet)")")
export DOTNET_ROOT

OUT=
ERR=
RC=0
ELAPSED_MS=0
CASE=
FAILS=()

case_() { CASE=$1; }
note() { FAILS+=("[$CASE] $1"); }
eq() { [[ $1 == "$2" ]] || note "expected '$2', got '$1' ($3)"; }

# timed <seconds> <command...>: standard output in OUT, standard error in ERR, the exit code in RC and the wall time
# in ELAPSED_MS.
timed() {
  local limit=$1 start end
  shift
  start=${EPOCHREALTIME/./}
  OUT=$(timeout -k 5 "$limit" "$@" 2>"$OUTSIDE/err") && RC=0 || RC=$?
  end=${EPOCHREALTIME/./}
  ERR=$(<"$OUTSIDE/err")
  ELAPSED_MS=$(((end - start) / 1000))
}

# runs <exit code> <command...>: the command exits with that code and does not answer with a usage line.
runs() {
  local code=$1
  shift
  timed 20 "$@" </dev/null
  eq "$RC" "$code" "exit code of $*; standard error: $ERR"
  [[ $ERR != usage:* ]] || note "$* answered with its usage line"
}

t_A16() {
  local line proj name dir agent cli port i
  local -a args
  for line in "src/Doment.Agent/Doment.Agent.csproj doment-agent" "src/Doment.Cli/Doment.Cli.csproj doment"; do
    read -r proj name <<<"$line"
    case_ "A16: release build of $name"
    dir=$OUTSIDE/release-$name
    if ! (cd "$REPO_ROOT" && timeout 900 dotnet build "$proj" -c Release -o "$dir" --disable-build-servers -nologo -v q) \
      >"$OUTSIDE/build.log" 2>&1; then
      note "the release build of $proj failed: $(tail -n 5 "$OUTSIDE/build.log" | cut -c1-300)"
      return
    fi
  done
  agent=$OUTSIDE/release-doment-agent/doment-agent
  cli=$OUTSIDE/release-doment/doment

  for line in "$agent pair --yes" "$agent --yes" "$cli pair 127.0.0.1:1 --yes" "$cli --yes"; do
    read -r -a args <<<"$line"
    name=$(basename "${args[0]}")
    case_ "A16: release $name ${args[*]:1}"
    timed 10 "${args[@]}"
    eq "$RC" 2 "exit code"
    [[ $ERR == "usage: $name [--version | --help] | "* ]] || note "standard error is not the usage line: $ERR"
    [[ $ERR != *--yes* ]] || note "the release usage line names --yes: $ERR"
    eq "$OUT" "" "standard output"
    ((ELAPSED_MS < 1000)) || note "$name ${args[*]:1} took $ELAPSED_MS ms"
  done

  case_ "A16: release listen, connect, pair, devices and hosts"
  # A background command of a script ignores SIGINT unless its disposition is put back.
  env --default-signal=INT "$agent" listen --port 0 --bind 127.0.0.1 --state-dir "$OUTSIDE/a16-agent" 2>"$OUTSIDE/listen.err" &
  LISTEN_PID=$!
  for ((i = 0; i < 150; i++)); do
    grep -q '^dscp ' "$OUTSIDE/listen.err" 2>/dev/null && break
    kill -0 "$LISTEN_PID" 2>/dev/null || break
    sleep 0.1
  done
  port=$(sed -n 's/^listening 127\.0\.0\.1:\([0-9]*\)$/\1/p' "$OUTSIDE/listen.err")
  grep -Eq '^dscp (34|off (unsupported|failed))$' "$OUTSIDE/listen.err" || note "listen printed no dscp line"
  if [[ -n $port ]]; then
    # Nothing is paired: the host is untrusted (7), and no pairing window is open (5).
    runs 7 "$cli" connect "127.0.0.1:$port" --frames 1 --state-dir "$OUTSIDE/a16-client"
    [[ $OUT == '{'*'}' ]] || note "connect printed no summary: $OUT"
    runs 5 "$cli" pair "127.0.0.1:$port" --state-dir "$OUTSIDE/a16-client"
  else
    note "listen printed no listening line: $(head -n 5 "$OUTSIDE/listen.err" | cut -c1-300)"
  fi
  runs 0 "$agent" devices --state-dir "$OUTSIDE/a16-agent"
  runs 0 "$cli" hosts --state-dir "$OUTSIDE/a16-client"
  runs 1 "$agent" pair --state-dir "$OUTSIDE/a16-none"
  kill -INT "$LISTEN_PID" 2>/dev/null || note "listen did not keep running"
  wait "$LISTEN_PID" && RC=0 || RC=$?
  LISTEN_PID=
  eq "$RC" 0 "exit code of listen after SIGINT; standard error: $(tail -n 3 "$OUTSIDE/listen.err" | cut -c1-300)"
}

t_A19() {
  local bin expected name
  case_ "A19: tools/simulation.sh build from outside the checkout"
  expected=$REPO_ROOT/artifacts/simulation/bin
  cd "$OUTSIDE" || return
  timed 1200 bash "$REPO_ROOT/tools/simulation.sh" build
  cd "$REPO_ROOT" || return
  eq "$RC" 0 "exit code"
  eq "$(wc -l <<<"$OUT" | tr -d ' ')" 1 "number of standard output lines"
  eq "$OUT" "$expected" "standard output"
  [[ $OUT == /* ]] || note "the printed path is not absolute: $OUT"
  bin=$OUT
  for name in doment-agent doment; do
    [[ -x $bin/$name ]] || {
      note "$bin/$name is missing or not executable"
      continue
    }
    timed 20 "$bin/$name" --help
    local both="$OUT"$'\n'"$ERR"
    case $name in
      doment-agent) grep -Eq '(^|[^[:alnum:]-])listen([^[:alnum:]-]|$)' <<<"$both" || note "$name --help does not list listen: $both" ;;
      doment) grep -Eq '(^|[^[:alnum:]-])connect([^[:alnum:]-]|$)' <<<"$both" || note "$name --help does not list connect: $both" ;;
    esac
  done
}

# gate <name> <green regex> <seconds> <command...>: runs a gate from the repository root.
gate() {
  local name=$1 green=$2 limit=$3
  shift 3
  case_ "$name"
  (cd "$REPO_ROOT" && timeout -k 10 "$limit" "$@") >"$OUTSIDE/gate.out" 2>&1 && RC=0 || RC=$?
  OUT=$(<"$OUTSIDE/gate.out")
  eq "$RC" 0 "exit code of $*"
  grep -Eq -- "$green" <<<"$OUT" || note "no line matches /$green/; tail: $(tail -n 8 <<<"$OUT" | cut -c1-300)"
}

t_A21_gate1() { gate "A21: gate 1 build and portable" '^check: 2 steps run, 0 failed$' 1800 bash build/check.sh build portable; }

t_A21_gate2() { gate "A21: gate 2 tests" '^check: 1 steps run, 0 failed$' 1500 bash build/check.sh test; }

t_A21_gate3() {
  local started dir name
  started=$(date +%s)
  gate "A21: gate 3 NativeAOT publish" '^check: 1 steps run, 0 failed$' 2400 bash build/check.sh aot
  ! grep -Eq '(^|[: ])warning [A-Z]+[0-9]+:' <<<"$OUT" || note "the aot step printed a warning: $(grep -E 'warning [A-Z]+[0-9]+:' <<<"$OUT" | head -n 3)"
  local -a dirs
  mapfile -t dirs < <(cd "$REPO_ROOT/artifacts/publish" && ls -1)
  eq "${dirs[*]}" "doment doment-agent doment-server" "the published executables"
  for name in doment doment-agent doment-server; do
    dir=$REPO_ROOT/artifacts/publish/$name/linux-x64
    [[ -x $dir/$name ]] || {
      note "$dir/$name is missing"
      continue
    }
    (($(stat -c %Y "$dir/$name") >= started)) || note "$dir/$name was not published by this run"
  done
}

t_A21_gate4() {
  gate "A21: gate 4 exception register" '^gate: [0-9]+ projects checked, [0-9]+ packages seen, 0 violations$' 900 \
    env DOMENT_GATE_NO_FETCH=1 bash build/gate.sh
}

t_A21_projects() {
  local base project name platform
  local -a before after
  case_ "A21: new projects in doment.slnx and the only new linux project"
  for name in Client EndToEnd Host Protocol Simulation Worker; do
    grep -Fq "tests/Doment.$name.Tests/Doment.$name.Tests.csproj" "$REPO_ROOT/doment.slnx" || note "doment.slnx lacks Doment.$name.Tests"
  done
  base=$(git -C "$REPO_ROOT" merge-base HEAD master 2>/dev/null) || {
    note "no merge base with master"
    return
  }
  mapfile -t before < <(git -C "$REPO_ROOT" show "$base:build/Doment.Platform.targets" | grep -F '>linux<' | grep -Eo "MSBuildProjectName\)' == '[A-Za-z.]+'" | grep -Eo "'[A-Za-z.]+'$" | tr -d "'" | sort -u)
  after=()
  for project in $(tr '\\' '/' <"$REPO_ROOT/doment.slnx" | grep -Eo 'Path="[^"]+proj"' | sed -E 's/Path="(.*)"/\1/'); do
    platform=$(cd "$REPO_ROOT" && timeout 120 dotnet msbuild "$project" -nologo -getProperty:DomentPlatform -p:Configuration=Release 2>/dev/null | tail -n 1)
    [[ ${platform,,} == linux ]] && after+=("$(basename "$project" .csproj)")
  done
  mapfile -t after < <(printf '%s\n' "${after[@]}" | sort -u)
  local new
  new=$(comm -13 <(printf '%s\n' "${before[@]}") <(printf '%s\n' "${after[@]}") | tr '\n' ' ')
  eq "$new" "Doment.EndToEnd.Tests " "linux projects added by the epic (before: ${before[*]}; after: ${after[*]})"
}

TESTS=(t_A16 t_A19 t_A21_projects t_A21_gate4 t_A21_gate1 t_A21_gate3 t_A21_gate2)
TOTAL_FAILED=0
for t in "${TESTS[@]}"; do
  if [[ -n $FILTER ]] && ! [[ ${t#t_} =~ $FILTER ]]; then
    continue
  fi
  FAILS=()
  "$t"
  if [[ ${#FAILS[@]} -eq 0 ]]; then
    echo "ok   ${t#t_}"
  else
    echo "FAIL ${t#t_}"
    printf '       %s\n' "${FAILS[@]}"
    TOTAL_FAILED=$((TOTAL_FAILED + 1))
  fi
done
echo "walking-skeleton.qa: $TOTAL_FAILED failed"
[[ $TOTAL_FAILED -eq 0 ]]
