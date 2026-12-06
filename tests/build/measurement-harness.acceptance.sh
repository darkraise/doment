#!/usr/bin/env bash
# Acceptance tests of the measurement harness spec that run outside the test projects, named by its acceptance numbers.
# Usage: bash tests/build/measurement-harness.acceptance.sh [<extended regex on the test name>]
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

OUTSIDE=$(mktemp -d "${TMPDIR:-/tmp}/doment-harness-qa.XXXXXX") && [[ -n $OUTSIDE ]] || {
  echo "cannot create a temporary directory" >&2
  exit 1
}
trap 'rm -rf "$OUTSIDE" "$XDG_DATA_HOME"' EXIT
trap 'exit 143' TERM INT

USAGE='usage: tools/harness.sh run <scenario> --out <dir>'

OUT=
ERR=
RC=
CASE=
FAILS=()

case_() { CASE=$1; }
note() { FAILS+=("[$CASE] $1"); }
eq() { [[ $1 == "$2" ]] || note "expected '$2', got '$1' ($3)"; }

# harness <limit seconds> <arguments...>: runs tools/harness.sh from /tmp, standard output in OUT, standard error in
# ERR and the exit code in RC.
harness() {
  local limit=$1
  shift
  OUT=$(cd /tmp && timeout -k 10 "$limit" bash "$REPO_ROOT/tools/harness.sh" "$@" 2>"$OUTSIDE/err") && RC=0 || RC=$?
  ERR=$(<"$OUTSIDE/err")
}

t_A16() {
  case_ "run clean from outside the checkout"
  harness 1200 run clean --out "$OUTSIDE/clean"
  eq "$RC" 0 "exit code; standard error: $(tail -n 5 <<<"$ERR" | cut -c1-300)"
  local lines
  lines=$(grep -c '' <<<"$OUT")
  eq "$lines" 1 "standard output lines: $OUT"
  eq "$OUT" "$OUTSIDE/clean/nodes/client/report.json" "standard output"
  if [[ $OUT != /* || ! -f $OUT ]]; then
    note "'$OUT' is not the absolute path of a file"
  else
    grep -Fq '"schema":"doment-harness-report/1"' "$OUT" || note "the report holds no schema: $(head -c 300 "$OUT")"
    grep -Fq '"ended":true' "$OUT" || note "the report does not say ended: $(head -c 300 "$OUT")"
  fi

  case_ "a scenario whose client writes no report"
  local scenario=$OUTSIDE/no-report.json
  cat > "$scenario" <<'EOF'
{
  "seed": 1,
  "networks": [{ "name": "lan", "subnet": "10.0.0.0/24" }],
  "nodes": [
    { "name": "agent", "network": "lan", "address": "10.0.0.1", "command": ["sh", "-c", "(i=0; until doment-agent pair --yes --state-dir st; [ \"$?\" -ne 1 ]; do i=$((i + 1)); [ \"$i\" -ge 200 ] && exit 9; sleep 0.05; done) & exec doment-agent listen --port 9300 --state-dir st"] },
    { "name": "client", "network": "lan", "address": "10.0.0.2", "command": ["true"], "wait": true }
  ]
}
EOF
  harness 1200 run "$scenario" --out "$OUTSIDE/no-report"
  eq "$RC" 1 "exit code; standard error: $(tail -n 5 <<<"$ERR" | cut -c1-300)"
  eq "$OUT" "" "standard output"

  local client name
  for client in '["sh", "-c", "echo {} > report.json"]' '["false"]'; do
    name=wrong-schema
    [[ $client == '["false"]' ]] && name=bench-failure
    case_ "a client that writes $name"
    sed "s|\"command\": \[\"true\"\]|\"command\": $client|" "$scenario" > "$OUTSIDE/$name.json"
    grep -Fq "$client" "$OUTSIDE/$name.json" || note "the scenario holds no client command $client"
    harness 1200 run "$OUTSIDE/$name.json" --out "$OUTSIDE/$name"
    eq "$RC" 1 "exit code; standard error: $(tail -n 5 <<<"$ERR" | cut -c1-300)"
    eq "$OUT" "" "standard output"
    local want='harness: no report with schema'
    [[ $name == bench-failure ]] && want='harness: the bench exited 1'
    grep -Fq "$want" <<<"$ERR" || note "standard error holds no '$want': $(tail -n 3 <<<"$ERR" | cut -c1-300)"
  done

  case_ "an unknown scenario"
  harness 60 run nosuch --out "$OUTSIDE/nosuch"
  eq "$RC" 2 "exit code"
  eq "$(tail -n 1 <<<"$ERR")" "$USAGE" "last standard error line"
  eq "$OUT" "" "standard output"
  [[ ! -e $OUTSIDE/nosuch ]] || note "the run wrote $OUTSIDE/nosuch"

  case_ "run with no --out"
  harness 60 run clean
  eq "$RC" 2 "exit code"
  eq "$ERR" "$USAGE" "standard error"
  eq "$OUT" "" "standard output"
}

# ---------------------------------------------------------------------------

declare -A DESC=(
  [A16]="tools/harness.sh runs a scenario from outside the checkout and prints its report's path"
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
