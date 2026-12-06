#!/usr/bin/env bash
# Independent acceptance tests (A16, A19) of the measurement harness spec, written from the spec text.
# Usage: bash tests/build/measurement-harness.qa.acceptance.sh [<extended regex on the test name>]
# The A19 gate cases run gates 1 to 4 of the repository (about 15 minutes in all).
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

OUTSIDE=$(mktemp -d "${TMPDIR:-/tmp}/doment-harness-qa-acc.XXXXXX") && [[ -n $OUTSIDE ]] || {
  echo "cannot create a temporary directory" >&2
  exit 1
}
trap 'rm -rf "$OUTSIDE" "$XDG_DATA_HOME"' EXIT
trap 'exit 143' TERM INT

DOTNET_ROOT=$(dirname "$(readlink -f "$(command -v dotnet)")")
export DOTNET_ROOT

OUT=
ERR=
RC=0
CASE=
FAILS=()

case_() { CASE=$1; }
note() { FAILS+=("[$CASE] $1"); }
eq() { [[ $1 == "$2" ]] || note "expected '$2', got '$1' ($3)"; }

# harness <seconds> <arguments...>: runs tools/harness.sh from /tmp; standard output in OUT, standard error in ERR and
# the exit code in RC.
harness() {
  local limit=$1
  shift
  OUT=$(cd /tmp && timeout -k 10 "$limit" bash "$REPO_ROOT/tools/harness.sh" "$@" 2>"$OUTSIDE/err") && RC=0 || RC=$?
  ERR=$(<"$OUTSIDE/err")
}

# json_field <file> <top-level key>: the key's value in the JSON object, Python-formatted (True, False).
json_field() {
  python3 -I - "$1" "$2" <<'PY'
import json, sys
print(json.load(open(sys.argv[1]))[sys.argv[2]])
PY
}

t_A16() {
  local lines report
  case_ "A16: run clean from outside the checkout"
  harness 1500 run clean --out "$OUTSIDE/clean"
  eq "$RC" 0 "exit code; standard error tail: $(tail -n 5 <<<"$ERR" | cut -c1-300)"
  lines=$(grep -c '' <<<"$OUT")
  eq "$lines" 1 "number of standard output lines: $OUT"
  report=$OUT
  [[ $report == /* ]] || note "the printed path is not absolute: $report"
  if [[ -f $report ]]; then
    eq "$(json_field "$report" schema)" "doment-harness-report/1" "schema"
    eq "$(json_field "$report" ended)" "True" "ended"
    eq "$report" "$OUTSIDE/clean/nodes/client/report.json" "the client's report path"
  else
    note "'$report' is not a file"
  fi

  case_ "A16: a scenario whose client writes no report exits 1"
  cat >"$OUTSIDE/no-report.json" <<'EOF'
{
  "seed": 1,
  "networks": [{ "name": "lan", "subnet": "10.0.0.0/24" }],
  "nodes": [
    { "name": "agent", "network": "lan", "address": "10.0.0.1", "command": ["sh", "-c", "(i=0; until doment-agent pair --yes --state-dir st; [ \"$?\" -ne 1 ]; do i=$((i + 1)); [ \"$i\" -ge 200 ] && exit 9; sleep 0.05; done) & exec doment-agent listen --port 9300 --state-dir st"] },
    { "name": "client", "network": "lan", "address": "10.0.0.2", "command": ["true"], "wait": true }
  ]
}
EOF
  harness 1500 run "$OUTSIDE/no-report.json" --out "$OUTSIDE/no-report"
  eq "$RC" 1 "exit code; standard error tail: $(tail -n 5 <<<"$ERR" | cut -c1-300)"

  case_ "A16: an unknown scenario exits 2"
  harness 120 run nosuch --out "$OUTSIDE/nosuch"
  eq "$RC" 2 "exit code"
  eq "$OUT" "" "standard output"

  case_ "A16: run with no --out exits 2"
  harness 120 run clean
  eq "$RC" 2 "exit code"
  eq "$OUT" "" "standard output"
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

t_A19_projects() {
  local base
  case_ "A19: no project is added to doment.slnx"
  base=$(git -C "$REPO_ROOT" merge-base HEAD master 2>/dev/null) || {
    note "no merge base with master"
    return
  }
  local before after
  before=$(git -C "$REPO_ROOT" show "$base:doment.slnx" | grep -Eo 'Path="[^"]+"' | sort)
  after=$(grep -Eo 'Path="[^"]+"' "$REPO_ROOT/doment.slnx" | sort)
  eq "$after" "$before" "the solution's project paths against $base"
  local added
  added=$(git -C "$REPO_ROOT" diff --name-status --diff-filter=A "$base" HEAD -- '*.csproj' '*.fsproj')
  eq "$added" "" "project files added since $base"
}

t_A19_gate1() { gate "A19: gate 1 build and portable" '^check: 2 steps run, 0 failed$' 1800 bash build/check.sh build portable; }

t_A19_gate3() {
  local started dir name
  started=$(date +%s)
  gate "A19: gate 3 NativeAOT publish" '^check: 1 steps run, 0 failed$' 2400 bash build/check.sh aot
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

t_A19_gate4() {
  gate "A19: gate 4 exception register" '^gate: [0-9]+ projects checked, [0-9]+ packages seen, 0 violations$' 900 \
    env DOMENT_GATE_NO_FETCH=1 bash build/gate.sh
}

TESTS=(t_A16 t_A19_projects t_A19_gate4 t_A19_gate1 t_A19_gate3)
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
echo "measurement-harness.qa: $TOTAL_FAILED failed"
[[ $TOTAL_FAILED -eq 0 ]]
