#!/usr/bin/env bash
# Independent acceptance tests of the media-transport spec at the spec's own bounds (A27, A28).
# Usage: bash tests/build/media-transport-qa.acceptance.sh [<extended regex on the test name>]
set -uo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd -P)
FILTER=${1:-}

unset DOMENT_CI_SCOPE DOMENT_CHECK_TEST_MODULES DOMENT_CHECK_TIMING_TESTS ACCEPT_CHECK_LOG \
  DOMENT_GATE_PIN_ON_MASTER DOMENT_GATE_NO_FETCH GITHUB_ACTIONS

SCRATCH=$(mktemp -d "${TMPDIR:-/tmp}/doment-media-qa2.XXXXXX") && [[ -n $SCRATCH ]] || exit 1
trap 'rm -rf "$SCRATCH"' EXIT
DOTNET_ROOT=$(dirname "$(readlink -f "$(command -v dotnet)")")
export DOTNET_ROOT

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

harness() {
  local rc
  timeout 600 bash "$REPO_ROOT/tools/harness.sh" run "$1" --out "$2" >"$SCRATCH/harness.stdout" 2>"$SCRATCH/harness.stderr" && rc=0 || rc=$?
  [[ $rc -eq 0 ]] || { fail "harness run $1 exited $rc: $(tail -n 3 "$SCRATCH/harness.stderr" | cut -c1-300)"; return 1; }
  [[ -f $2/nodes/client/report.json ]] || { fail "harness run $1 left no client report"; return 1; }
}

a27_clean_scenario_shows_600_requested_shown_and_on_time_with_the_new_fields() {
  harness clean "$SCRATCH/clean" || return 1
  python3 -I - "$SCRATCH/clean/nodes/client/report.json" <<'PY' || { fail "A27: $(cat "$SCRATCH/a27.why" 2>/dev/null)"; return 1; }
import json, os, sys

report = json.load(open(sys.argv[1], encoding="utf-8"))
delivery = report["delivery"]
why = [f"requested {report['requested']}, shown {delivery['shown']}, onTime {delivery['onTime']}"]
ok = report["requested"] == 600 and delivery["shown"] == 600 and delivery["onTime"] == 600
for field in ("transport", "keyFrames", "recoveryFrames", "fecRecoveredFrames", "referenceLost", "congestionSkips"):
    if field not in report:
        why.append(f"no {field}")
        ok = False
open(os.path.join(os.path.dirname(sys.argv[1]), "..", "..", "..", "a27.why"), "w").write("; ".join(why))
print("A27 measured:", "; ".join(why), file=sys.stderr)
sys.exit(0 if ok else 1)
PY
}

a28_impaired_scenario_presents_at_least_95_percent_of_300_frames() {
  harness impaired "$SCRATCH/impaired" || return 1
  python3 -I - "$SCRATCH/impaired/nodes/client/report.json" <<'PY' || { fail "A28: $(cat "$SCRATCH/a28.why" 2>/dev/null)"; return 1; }
import json, os, sys

report = json.load(open(sys.argv[1], encoding="utf-8"))
shown = report["delivery"]["shown"]
open(os.path.join(os.path.dirname(sys.argv[1]), "..", "..", "..", "a28.why"), "w").write(f"requested {report['requested']}, shown {shown}, need 285")
print("A28 measured: requested", report["requested"], "shown", shown, file=sys.stderr)
sys.exit(0 if report["requested"] == 300 and shown >= 285 else 1)
PY
}

# A27 is deferred at a floor of 591 of 600 (register row 10 of docs/dforge/registers/2026-12-06-media-transport.md,
# confirmed by the owner on 2026-12-09): skipped until that row is resolved.
echo "skip a27_clean_scenario_shows_600_requested_shown_and_on_time_with_the_new_fields (register row 10)"
# A28 is deferred by the owner (register row 11 of docs/dforge/registers/2026-12-06-media-transport.md): skipped
# until that row is resolved.
echo "skip a28_impaired_scenario_presents_at_least_95_percent_of_300_frames (register row 11)"

[[ $FAILED -eq 0 ]]
