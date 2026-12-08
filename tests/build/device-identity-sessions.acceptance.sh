#!/usr/bin/env bash
# Acceptance tests of the device-identity-sessions spec that run outside the test projects (A29, A30, A37).
# Usage: bash tests/build/device-identity-sessions.acceptance.sh [<extended regex on the test name>]
set -uo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd -P)
FILTER=${1:-}

unset DOMENT_CI_SCOPE DOMENT_CHECK_TEST_MODULES DOMENT_CHECK_TIMING_TESTS ACCEPT_CHECK_LOG \
  DOMENT_GATE_PIN_ON_MASTER DOMENT_GATE_NO_FETCH GITHUB_ACTIONS

SCRATCH=$(mktemp -d "${TMPDIR:-/tmp}/doment-identity-qa.XXXXXX") && [[ -n $SCRATCH ]] || {
  echo "cannot create a temporary directory" >&2
  exit 1
}
WORKTREE=
cleanup() {
  if [[ -n $WORKTREE ]]; then
    git -C "$REPO_ROOT" worktree remove --force "$WORKTREE" >/dev/null 2>&1
    git -C "$REPO_ROOT" worktree prune
  fi
  rm -rf "$SCRATCH"
}
trap cleanup EXIT
trap 'exit 143' TERM INT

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

listing() {
  if [[ -d $1 ]]; then
    find "$1" -mindepth 0 -printf '%p %s %T@\n' | sort
  else
    echo absent
  fi
}

# A checkout of HEAD, ready to build, in which a test may add files without touching the working tree.
make_worktree() {
  [[ -n $WORKTREE ]] && return 0
  local dir=$SCRATCH/wt
  git -C "$REPO_ROOT" worktree add --detach "$dir" HEAD >/dev/null 2>&1 || {
    fail "cannot create a worktree at HEAD"
    return 1
  }
  WORKTREE=$dir
  (cd "$WORKTREE" && bash tools/framework.sh sync >/dev/null 2>&1 && dotnet tool restore >/dev/null 2>&1) || {
    fail "the worktree setup (tools/framework.sh sync and dotnet tool restore) failed"
    return 1
  }
}

build_protocol() {
  OUT=$(cd "$WORKTREE" && timeout 900 dotnet build src/Doment.Protocol/Doment.Protocol.csproj -c Release -nologo -v q "$@" 2>&1) && RC=0 || RC=$?
}

# A29 ---------------------------------------------------------------------------------------------------------

a29_the_build_rejects_banned_references_in_doment_protocol_and_the_repository_builds_clean() {
  make_worktree || return 1
  local file=$WORKTREE/src/Doment.Protocol/QaBanned.cs row name body
  local rows=(
    'Unsafe|public static object Get(object value) => System.Runtime.CompilerServices.Unsafe.As<object>(value);'
    'MemoryMarshal|public static int Get(System.ReadOnlySpan<int> span) => System.Runtime.InteropServices.MemoryMarshal.GetReference(span);'
    'Marshal|public static int Get() => System.Runtime.InteropServices.Marshal.SizeOf<int>();'
    'NativeMemory|public static System.Type Get() => typeof(System.Runtime.InteropServices.NativeMemory);'
    'CollectionsMarshal|public static int Get(System.Collections.Generic.List<int> list) => System.Runtime.InteropServices.CollectionsMarshal.AsSpan(list).Length;'
    'LoadUnsafe|public static System.Runtime.Intrinsics.Vector128<byte> Get(ref byte source) => System.Runtime.Intrinsics.Vector128.LoadUnsafe(ref source);'
  )
  build_protocol
  [[ $RC -eq 0 ]] || { fail "the unmodified Doment.Protocol does not build (rc $RC): $(tail -n 5 <<<"$OUT")"; return 1; }
  if grep -q DOMENT034 <<<"$OUT"; then fail "the unmodified Doment.Protocol reports DOMENT034"; return 1; fi
  for row in "${rows[@]}"; do
    name=${row%%|*}
    body=${row#*|}
    printf 'namespace Doment.Protocol;\n\npublic static class QaBanned\n{\n    %s\n}\n' "$body" > "$file"
    build_protocol
    rm -f "$file"
    [[ $RC -ne 0 ]] || { fail "a Doment.Protocol that uses $name builds"; return 1; }
    grep -Eq "error DOMENT034: Doment\.Protocol references [A-Za-z0-9_.]*$name\b" <<<"$OUT" ||
      { fail "no DOMENT034 for $name: $(grep -E 'error' <<<"$OUT" | head -n 3)"; return 1; }
  done
  build_protocol -p:AllowUnsafeBlocks=true
  [[ $RC -ne 0 ]] || { fail "a Doment.Protocol with AllowUnsafeBlocks true builds"; return 1; }
  grep -Eq 'error DOMENT034: Doment\.Protocol sets AllowUnsafeBlocks to true' <<<"$OUT" ||
    { fail "no DOMENT034 for AllowUnsafeBlocks: $(grep -E 'error' <<<"$OUT" | head -n 3)"; return 1; }

  OUT=$(cd "$REPO_ROOT" && timeout 2400 bash build/check.sh build portable 2>&1) && RC=0 || RC=$?
  [[ $RC -eq 0 ]] || { fail "build/check.sh build portable exited $RC: $(tail -n 5 <<<"$OUT")"; return 1; }
  grep -Fxq 'check: 2 steps run, 0 failed' <<<"$OUT" || { fail "no 'check: 2 steps run, 0 failed' line: $(tail -n 3 <<<"$OUT")"; return 1; }
}

# A30 and A37 ---------------------------------------------------------------------------------------------------

a30_a37_the_suites_pass_the_harness_delivers_and_the_home_state_directories_are_left_alone() {
  local home_dir=${HOME:-}/.local/share/doment data_dir=${XDG_DATA_HOME:-}/doment
  local home_before data_before
  home_before=$(listing "$home_dir")
  data_before=$([[ -n ${XDG_DATA_HOME:-} ]] && listing "$data_dir" || echo absent)

  OUT=$(cd "$REPO_ROOT" && DOMENT_CHECK_TIMING_TESTS=skip timeout 3000 bash build/check.sh test 2>&1) && RC=0 || RC=$?
  [[ $RC -eq 0 ]] || { fail "the test command exited $RC: $(tail -n 15 <<<"$OUT")"; return 1; }
  grep -Fxq 'check: 1 steps run, 0 failed' <<<"$OUT" || { fail "no 'check: 1 steps run, 0 failed' line: $(tail -n 3 <<<"$OUT")"; return 1; }

  local out=$SCRATCH/harness
  timeout 1800 bash "$REPO_ROOT/tools/harness.sh" run clean --out "$out" >"$SCRATCH/harness.stdout" 2>"$SCRATCH/harness.stderr" && RC=0 || RC=$?
  [[ $RC -eq 0 ]] || { fail "tools/harness.sh run clean exited $RC: $(tail -n 5 "$SCRATCH/harness.stderr")"; return 1; }
  python3 -I - "$out/nodes/client/report.json" <<'PY' || { fail "the clean report misses the delivery bar of the measurement-harness spec (A18)"; return 1; }
import json, sys

report = json.load(open(sys.argv[1]))
delivery = report["delivery"]
anchor = report["fps"] // 2
frames = [f for f in report["frames"] if f["frame"] >= anchor]
replaced = sum(1 for f in frames if f["class"] == "replaced")
loss = delivery["ringDrops"] + delivery["encodeFailed"] + delivery["lostInNetwork"] + delivery["decodeFailed"] + report["referenceLost"]
ok = (
    report["exitCode"] == 0
    and delivery["shown"] > 0
    and delivery["onTime"] >= 0.99 * delivery["shown"]
    and replaced <= 0.01 * max(len(frames), 1)
    and loss <= 0.01 * delivery["captured"]
)
sys.exit(0 if ok else 1)
PY

  [[ $(listing "$home_dir") == "$home_before" ]] || { fail "$home_dir changed during the run"; return 1; }
  if [[ -n ${XDG_DATA_HOME:-} ]]; then
    [[ $(listing "$data_dir") == "$data_before" ]] || { fail "$data_dir changed during the run"; return 1; }
  fi
}

run_test a29_the_build_rejects_banned_references_in_doment_protocol_and_the_repository_builds_clean
run_test a30_a37_the_suites_pass_the_harness_delivers_and_the_home_state_directories_are_left_alone

[[ $FAILED -eq 0 ]]
