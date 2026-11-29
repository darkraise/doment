#!/usr/bin/env bash
# Runs a measurement scenario on the network test bench against the simulation builds:
# bash tools/harness.sh run <scenario> --out <dir>, from any directory. <scenario> names tools/harness/<scenario>.json
# or is a path to a bench scenario. Standard output is the one line naming the client's report; the builds and the
# bench write to standard error.
set -uo pipefail

ROOT=$(cd "$(dirname "$0")/.." && pwd -P)
USAGE='usage: tools/harness.sh run <scenario> --out <dir>'

if [[ $# -ne 4 || $1 != run || $3 != --out || -z $4 ]]; then
  echo "$USAGE" >&2
  exit 2
fi

scenario=$2
out=$4
if [[ $scenario != */* && -f $ROOT/tools/harness/$scenario.json ]]; then
  scenario=$ROOT/tools/harness/$scenario.json
elif [[ ! -f $scenario ]]; then
  echo "harness: no scenario $scenario" >&2
  echo "$USAGE" >&2
  exit 2
fi

if ! bin=$(timeout 1200 bash "$ROOT/tools/simulation.sh" build); then
  echo "harness: tools/simulation.sh build failed" >&2
  exit 1
fi
export PATH="$bin:$PATH"

timeout -k 10 900 bash "$ROOT/tools/bench.sh" run "$scenario" --out "$out" >&2
bench=$?
if [[ $bench -ne 0 ]]; then
  echo "harness: the bench exited $bench" >&2
  exit 1
fi

report=$(cd "$out" && pwd)/nodes/client/report.json
if [[ ! -f $report ]] || ! grep -Fq '"schema":"doment-harness-report/1"' "$report"; then
  echo "harness: no report with schema doment-harness-report/1 at $report" >&2
  exit 1
fi
echo "$report"
