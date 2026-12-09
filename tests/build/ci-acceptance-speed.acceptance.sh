#!/usr/bin/env bash
# Acceptance tests of the CI acceptance speed spec (docs/dforge/specs/2026-12-01-ci-acceptance-speed-design.md),
# named by its acceptance numbers and written from the spec's statements.
# Usage: bash tests/build/ci-acceptance-speed.acceptance.sh [<extended regex on the test name>]
# A9, A10 (the suite cases) run the two repository-build suites for real and take well over an hour; A11 and A12 read
# GitHub through `gh` (read-only) and the bench register.
set -uo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd -P)
FILTER=${1:-}
# The commit before the spec's code changes (the dispatch's base).
BASE_SHA=8d4658c7af748005163e8149a104466a81100d3c
# The commit that completed the plan. A13 checks the plan's own changes to tests/Doment.*, base to here, so a later
# test change under its own ruling does not change what A13 tests.
END_SHA=80f7c8682cfe86f9871dc84eed056be85d903b55
REGISTER=$REPO_ROOT/docs/dforge/registers/2026-11-27-network-test-bench.md
# A11 and A12 check the runs recorded as their evidence in bench register row 36, not the latest runs, so a later run
# of CI does not change what they test.
A11_RUNS=(46857360177 46868814080 46878259096)
A12_RUN=46857361269
EVIDENCE_DATE=2026-12-02 # the day all four started; the run lists read only that day
BASH_BIN=$(command -v bash)

unset DOMENT_CI_SCOPE DOMENT_CHECK_TEST_MODULES DOMENT_CHECK_TIMING_TESTS DOMENT_CHECK_CALL_LOG DOMENT_CHECK_TIMEOUT \
  ACCEPT_CHECK_LOG DOMENT_RECORD_MARK GITHUB_ACTIONS DOMENT_CI_PIN_ON_MASTER DOMENT_CI_ZLIB_INCLUDE DOMENT_CI_MIN_FREE_GB \
  DOMENT_CI_FRAMEWORK RUNNER_TEMP DOMENT_CI_TUN DOMENT_GATE_NO_FETCH DOMENT_GATE_PIN_ON_MASTER
export GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1 GIT_LFS_SKIP_SMUDGE=1
export GIT_AUTHOR_NAME=acceptance GIT_AUTHOR_EMAIL=acceptance@doment.invalid
export GIT_COMMITTER_NAME=acceptance GIT_COMMITTER_EMAIL=acceptance@doment.invalid

OUTSIDE=$(mktemp -d "${TMPDIR:-/tmp}/doment-ci-speed.XXXXXX")
trap 'rm -rf "$OUTSIDE"' EXIT
trap 'exit 143' TERM INT

OUT=
RC=0
CASE=
FAILS=()

case_() { CASE=$1; }
note() { FAILS+=("[$CASE] $1"); }
tail_out() { tail -n 12 <<<"$OUT" | cut -c1-400; }
rc_is() { [[ $RC -eq $1 ]] || note "expected exit $1, got $RC; output: $(tail_out)"; }
has() { grep -Eq -- "$1" <<<"$OUT" || note "no output line matches /$1/; output: $(tail_out)"; }
hasnt() { ! grep -Eq -- "$1" <<<"$OUT" || note "an output line matches /$1/: $(grep -E -- "$1" <<<"$OUT" | head -n 2 | cut -c1-300)"; }
line_is() { grep -Fxq -- "$1" <<<"$OUT" || note "no output line is '$1'; output: $(tail_out)"; }
eq() { [[ $1 == "$2" ]] || note "expected '$2', got '$1' ($3)"; }
count_is() {
  local n
  n=$(grep -Ec -- "$1" <<<"$OUT" || true)
  [[ $n -eq $2 ]] || note "expected $2 lines matching /$1/, got $n; output: $(tail_out)"
}

# ---------------------------------------------------------------- build/check.sh on a stand-in tree with a stub dotnet

CK_ENV=()
# ck_tree <name>: $TREE holds a copy of build/check.sh and a `dotnet` that logs its arguments to $TREE/dn.log.
ck_tree() {
  TREE=$OUTSIDE/$1
  mkdir -p "$TREE/build" "$TREE/bin"
  cp "$REPO_ROOT/build/check.sh" "$TREE/build/check.sh"
  {
    echo "#!$BASH_BIN"
    echo "printf '%s\\n' \"\$*\" >> $(printf %q "$TREE/dn.log")"
    echo "if [[ \${1-} == test ]]; then printf 'Test run summary: Passed!\\n  total: 1\\n  failed: 0\\n  succeeded: 1\\n  skipped: 0\\n'; fi"
    echo "exit 0"
  } > "$TREE/bin/dotnet"
  chmod +x "$TREE/bin/dotnet"
  : > "$TREE/dn.log"
}
ck() { # ck <check.sh args...>: runs the stand-in's build/check.sh with CK_ENV
  : > "$TREE/dn.log"
  OUT=$(cd "$TREE" && env "PATH=$TREE/bin:$PATH" "${CK_ENV[@]}" timeout -k 10 120 bash build/check.sh "$@" 2>&1) && RC=0 || RC=$?
}
dn_calls() { grep -c . "$TREE/dn.log" 2> /dev/null || true; }
test_line() { grep -m1 '^test ' "$TREE/dn.log" 2> /dev/null; }
test_values() { test_line | awk -v f="$1" '{ for (i = 1; i < NF; i++) if ($i == f) print $(i + 1) }' | paste -sd, -; }
test_filters() { # the filter and ignore-exit-code arguments of the test call, one "<flag> <value>" per line, sorted
  test_line | awk '{ for (i = 1; i < NF; i++) if ($i ~ /^--filter/ || $i == "--ignore-exit-code") print $i " " $(i + 1) }' | LC_ALL=C sort
}

t_A1() {
  ck_tree a1
  local row v want
  for row in "unset 3" "empty 3" "1 1" "2 2" "12 12"; do
    v=${row% *}
    want=${row#* }
    case_ "DOMENT_CHECK_TEST_MODULES $v"
    CK_ENV=()
    [[ $v == empty ]] && CK_ENV=(DOMENT_CHECK_TEST_MODULES=)
    [[ $v =~ ^[0-9]+$ ]] && CK_ENV=("DOMENT_CHECK_TEST_MODULES=$v")
    ck test
    eq "$(test_values --max-parallel-test-modules)" "$want" "--max-parallel-test-modules values on the dotnet test call"
  done
}

t_A2() {
  ck_tree a2
  local v args
  for v in 0 -1 two; do
    for args in "" test "build aot"; do
      case_ "DOMENT_CHECK_TEST_MODULES=$v, steps '${args:-all}'"
      CK_ENV=("DOMENT_CHECK_TEST_MODULES=$v")
      # shellcheck disable=SC2086
      ck $args
      rc_is 2
      line_is "check: DOMENT_CHECK_TEST_MODULES must be a whole number of at least 1, got '$v'"
      eq "$(dn_calls)" 0 "dotnet calls before the refusal"
      hasnt '^check: (dotnet |build |portable |aot |test |[0-9]+ steps run)'
    done
  done
  case_ "a valid value is not refused"
  CK_ENV=(DOMENT_CHECK_TEST_MODULES=10)
  ck test
  rc_is 0
  hasnt 'must be a whole number'
}

ENTRIES=(Ns.A.One Ns.B.Two Ns.C.Three)
LIST_MIXED=$'# a comment\n\nNs.A.One\n# another comment\nNs.B.Two\n\nNs.C.Three\n'
expected_pairs() { # expected_pairs <flag> <names...>: sorted "<flag> <name>" lines
  local flag=$1 n
  shift
  for n in "$@"; do echo "$flag $n"; done | LC_ALL=C sort
}
t_A15() {
  ck_tree a15
  printf '%s' "$LIST_MIXED" > "$TREE/build/timing-tests.txt"
  local mode
  for mode in unset empty run; do
    case_ "DOMENT_CHECK_TIMING_TESTS $mode passes no filter"
    CK_ENV=()
    [[ $mode == empty ]] && CK_ENV=(DOMENT_CHECK_TIMING_TESTS=)
    [[ $mode == run ]] && CK_ENV=(DOMENT_CHECK_TIMING_TESTS=run)
    ck test
    [[ -n $(test_line) ]] || note "no dotnet test call was made; output: $(tail_out)"
    eq "$(test_filters)" "" "filter arguments"
  done
  case_ "skip: one --filter-not-method per entry, comments and blank lines are not entries"
  CK_ENV=(DOMENT_CHECK_TIMING_TESTS=skip)
  ck test
  eq "$(test_filters)" "$(expected_pairs --filter-not-method "${ENTRIES[@]}")" "filter arguments"
  case_ "only: one --filter-method per entry and --ignore-exit-code 8"
  CK_ENV=(DOMENT_CHECK_TIMING_TESTS=only)
  ck test
  eq "$(test_filters)" "$({
    expected_pairs --filter-method "${ENTRIES[@]}"
    echo "--ignore-exit-code 8"
  } | LC_ALL=C sort)" "filter arguments"

  case_ "the repository's own list, skip and only"
  cp "$REPO_ROOT/build/timing-tests.txt" "$TREE/build/timing-tests.txt"
  local real
  mapfile -t real < <(grep -Ev '^$|^#' "$REPO_ROOT/build/timing-tests.txt")
  [[ ${#real[@]} -gt 0 ]] || note "build/timing-tests.txt holds no entry"
  CK_ENV=(DOMENT_CHECK_TIMING_TESTS=skip)
  ck test
  eq "$(test_filters)" "$(expected_pairs --filter-not-method "${real[@]}")" "skip filters of the real list"
  CK_ENV=(DOMENT_CHECK_TIMING_TESTS=only)
  ck test
  eq "$(test_filters)" "$({
    expected_pairs --filter-method "${real[@]}"
    echo "--ignore-exit-code 8"
  } | LC_ALL=C sort)" "only filters of the real list"
}

# The statement says "blank lines"; a line of spaces is blank on one reading and an entry on the other.
t_A15_spaces() {
  ck_tree a15s
  case_ "skip: a line of spaces is blank"
  printf 'Ns.A.One\n   \nNs.B.Two\n' > "$TREE/build/timing-tests.txt"
  CK_ENV=(DOMENT_CHECK_TIMING_TESTS=skip)
  ck test
  eq "$(test_filters)" "$(expected_pairs --filter-not-method Ns.A.One Ns.B.Two)" "filter arguments"
}

t_A16() {
  ck_tree a16
  printf '%s' "$LIST_MIXED" > "$TREE/build/timing-tests.txt"
  local args mode
  for args in "" test "build aot"; do
    case_ "bogus, steps '${args:-all}'"
    CK_ENV=(DOMENT_CHECK_TIMING_TESTS=bogus)
    # shellcheck disable=SC2086
    ck $args
    rc_is 2
    line_is "check: DOMENT_CHECK_TIMING_TESTS must be run, skip or only, got 'bogus'"
    eq "$(dn_calls)" 0 "dotnet calls before the refusal"
    hasnt '^check: (dotnet |build |portable |aot |test |[0-9]+ steps run)'
  done
  local contents
  for contents in missing comments blanks; do
    for mode in skip only; do
      case_ "$mode with a list that is $contents"
      case $contents in
        missing) rm -f "$TREE/build/timing-tests.txt" ;;
        comments) printf '# one\n# two\n' > "$TREE/build/timing-tests.txt" ;;
        blanks) printf '# one\n\n# two\n\n' > "$TREE/build/timing-tests.txt" ;;
      esac
      CK_ENV=("DOMENT_CHECK_TIMING_TESTS=$mode")
      ck test
      rc_is 2
      line_is "check: build/timing-tests.txt lists no test"
      eq "$(dn_calls)" 0 "dotnet calls before the refusal"
      hasnt '^check: (dotnet |test |[0-9]+ steps run)'
    done
  done
  case_ "run with no list is not refused"
  rm -f "$TREE/build/timing-tests.txt"
  CK_ENV=(DOMENT_CHECK_TIMING_TESTS=run)
  ck test
  rc_is 0
  hasnt 'lists no test'
}

# ---------------------------------------------------------------- build/ci.sh on a stand-in tree

SUITES=(repository-build.acceptance.sh repository-build-nativeaot.acceptance.sh run.sh architecture-decisions.acceptance.sh
  ci-pushed-branches.acceptance.sh gates-declared.acceptance.sh walking-skeleton.acceptance.sh measurement-harness.acceptance.sh
  media-transport.acceptance.sh media-sources.acceptance.sh)
REPO7=(repository-build.acceptance.sh repository-build-nativeaot.acceptance.sh ci-pushed-branches.acceptance.sh
  gates-declared.acceptance.sh walking-skeleton.acceptance.sh measurement-harness.acceptance.sh
  media-transport.acceptance.sh media-sources.acceptance.sh)
QUICK5=(ci-pushed-branches.acceptance.sh gates-declared.acceptance.sh walking-skeleton.acceptance.sh
  measurement-harness.acceptance.sh media-transport.acceptance.sh media-sources.acceptance.sh)
FIX2=(run.sh architecture-decisions.acceptance.sh)
MODES=(verify check timing acceptance acceptance-repo acceptance-fixtures)

STUB_BODY='
echo "stub @REL@ args=[$*] MODULES=${DOMENT_CHECK_TEST_MODULES-unset} TIMING=${DOMENT_CHECK_TIMING_TESTS-unset}"
if [[ -n ${ACCEPT_CHECK_LOG-} ]]; then
  echo "record $ACCEPT_CHECK_LOG exists=$([[ -e $ACCEPT_CHECK_LOG ]] && echo yes || echo no) dir=$([[ -d ${ACCEPT_CHECK_LOG%/*} ]] && echo yes || echo no)" >> "@TREE@/seen.log"
  echo exit=0 > "$ACCEPT_CHECK_LOG"
  : > "$ACCEPT_CHECK_LOG.left"
fi
rc=0
[[ -f "@TREE@/rc/@NAME@" ]] && rc=$(<"@TREE@/rc/@NAME@")
exit "$rc"'

# ci_tree <name>: $TREE holds a copy of build/ci.sh, stubs of check.sh, gate.sh and the ten acceptance scripts, a
# clean stand-in framework, and tool directories: $TREE/stub (stub tools, a logging `timeout` and `df`) before $TREE/sys.
ci_tree() {
  TREE=$OUTSIDE/$1
  mkdir -p "$TREE/build" "$TREE/tests/build" "$TREE/rc" "$TREE/sys" "$TREE/stub" "$TREE/zlib" "$TREE/tmp" "$TREE/runner" "$TREE/fw/src"
  cp "$REPO_ROOT/build/ci.sh" "$TREE/build/ci.sh"
  local rel body t
  for rel in build/check.sh build/gate.sh "${SUITES[@]/#/tests/build/}"; do
    body=${STUB_BODY//@REL@/$rel}
    body=${body//@TREE@/$TREE}
    body=${body//@NAME@/${rel##*/}}
    printf '#!%s\n%s\n' "$BASH_BIN" "$body" > "$TREE/$rel"
  done
  for t in bash dirname git find grep awk mktemp rm sort nproc; do ln -s "$(command -v "$t")" "$TREE/sys/$t"; done
  for t in clang jq file ps pgrep flock ip unshare nsenter setpriv ffmpeg ffprobe; do
    printf '#!/bin/sh\nexit 0\n' > "$TREE/stub/$t"
    chmod +x "$TREE/stub/$t"
  done
  printf '#!%s\necho "timeout $*" >> %q\nexec %q "$@"\n' "$BASH_BIN" "$TREE/timeout.log" "$(command -v timeout)" > "$TREE/stub/timeout"
  printf '#!%s\necho "df MODULES=${DOMENT_CHECK_TEST_MODULES-unset} TIMING=${DOMENT_CHECK_TIMING_TESTS-unset}" >> %q\nexec %q "$@"\n' \
    "$BASH_BIN" "$TREE/probe.log" "$(command -v df)" > "$TREE/stub/df"
  chmod +x "$TREE/stub/timeout" "$TREE/stub/df"
  : > "$TREE/zlib/zlib.h"
  : > "$TREE/tun"
  : > "$TREE/timeout.log"
  : > "$TREE/probe.log"
  : > "$TREE/seen.log"
  echo a > "$TREE/fw/src/a.txt"
  git -C "$TREE/fw" init -q
  git -C "$TREE/fw" add -A
  git -C "$TREE/fw" commit -qm init
}
stub_rc() { echo "$2" > "$TREE/rc/$1"; } # stub_rc <script file name> <exit code>
clear_rc() { rm -f "$TREE/rc/"*; }
CI_ENV=()
ci() { # ci <args...>: a clean environment, only $TREE/stub and $TREE/sys on PATH, plus CI_ENV
  OUT=$(cd "$TREE" && timeout -k 10 180 env -i "PATH=$TREE/stub:$TREE/sys" "TMPDIR=$TREE/tmp" "DOMENT_CI_FRAMEWORK=$TREE/fw" \
    "DOMENT_CI_ZLIB_INCLUDE=$TREE/zlib" DOMENT_CI_MIN_FREE_GB=0 "RUNNER_TEMP=$TREE/runner" "DOMENT_CI_TUN=$TREE/tun" \
    GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1 "${CI_ENV[@]}" bash build/ci.sh "$@" 2>&1) && RC=0 || RC=$?
}
suite_seq() { # the `ci: suite` lines' script names that start a run, in order
  grep -E '^ci: suite tests/build/[^ ]+$' <<<"$OUT" | sed 's|^ci: suite tests/build/||' | paste -sd' ' -
}
stub_seq() { grep -E '^stub tests/build/' <<<"$OUT" | sed -E 's|^stub tests/build/([^ ]+) .*|\1|' | paste -sd' ' -; }
join_list() { local IFS=' '; echo "$*"; }

t_A3() {
  ci_tree a3
  local pre mode
  for pre in none outer; do
    CI_ENV=()
    [[ $pre == outer ]] && CI_ENV=(DOMENT_CHECK_TEST_MODULES=3 DOMENT_CHECK_TIMING_TESTS=run)
    for mode in "${MODES[@]}"; do
      case_ "$mode, outer values $pre"
      ci "$mode"
      rc_is 0
      case $mode in
        verify)
          eq "$(grep -c '^df ' "$TREE/probe.log")" 1 "df calls"
          eq "$(grep '^df ' "$TREE/probe.log" | sed 's/ TIMING=.*//' | sort -u)" "df MODULES=1" "DOMENT_CHECK_TEST_MODULES seen by verify's processes"
          : > "$TREE/probe.log"
          ;;
        check) count_is '^stub ' 2 ;;
        timing) count_is '^stub ' 1 ;;
        acceptance) count_is '^stub ' 10 ;;
        acceptance-repo) count_is '^stub ' 8 ;;
        acceptance-fixtures) count_is '^stub ' 2 ;;
      esac
      if [[ $mode != verify ]]; then
        eq "$(grep -c '^stub .* MODULES=1 ' <<<"$OUT")" "$(grep -c '^stub ' <<<"$OUT")" "stub lines with MODULES=1"
      fi
    done
  done
}

scope_env() { # scope_env <scope>: sets CI_ENV; "-" leaves DOMENT_CI_SCOPE unset, "empty" sets it empty
  CI_ENV=()
  [[ $1 == empty ]] && CI_ENV=(DOMENT_CI_SCOPE=)
  [[ $1 != - && $1 != empty ]] && CI_ENV=("DOMENT_CI_SCOPE=$1")
}
suite_pairs() { # suite_pairs <names...>: the expected `ci: suite` start and exit lines, all exit=0
  local n
  for n in "$@"; do printf 'ci: suite tests/build/%s\nci: suite tests/build/%s exit=0\n' "$n" "$n"; done
}
notice_lines() { grep -E '^::notice::' <<<"$OUT"; }

t_A4() {
  ci_tree a4
  local scope s n
  for scope in - empty full; do
    scope_env "$scope"
    case_ "acceptance-repo, scope $scope"
    : > "$TREE/timeout.log"
    ci acceptance-repo
    rc_is 0
    eq "$(head -n 1 <<<"$OUT")" "ci: scope=full" "first line"
    eq "$(suite_seq)" "$(join_list "${REPO7[@]}")" "the suites run, in order"
    eq "$(grep -E '^ci: suite ' <<<"$OUT")" "$(suite_pairs "${REPO7[@]}")" "suite lines"
    hasnt '^::notice::'
    case_ "acceptance-fixtures, scope $scope"
    : > "$TREE/timeout.log"
    ci acceptance-fixtures
    rc_is 0
    eq "$(head -n 1 <<<"$OUT")" "ci: scope=full" "first line"
    eq "$(suite_seq)" "$(join_list "${FIX2[@]}")" "the scripts run, in order"
    hasnt '^::notice::'
    for n in "${FIX2[@]}"; do
      grep -Fxq "timeout -k 30 2400 bash $TREE/tests/build/$n" "$TREE/timeout.log" ||
        note "$n did not run as 'timeout -k 30 2400 bash <path>'; timeout calls: $(paste -sd'|' "$TREE/timeout.log")"
    done
  done

  scope_env quick
  case_ "acceptance-repo, scope quick"
  ci acceptance-repo
  rc_is 0
  eq "$(head -n 1 <<<"$OUT")" "ci: scope=quick" "first line"
  eq "$(suite_seq)" "$(join_list "${QUICK5[@]}")" "the suites run, in order"
  eq "$(grep -E '^ci: suite ' <<<"$OUT")" "$(suite_pairs "${QUICK5[@]}")" "suite lines"
  count_is '^::notice::' 2
  for n in repository-build.acceptance.sh repository-build-nativeaot.acceptance.sh; do
    count_is "^::notice::.*tests/build/${n//./\\.}" 1
  done
  for n in "${QUICK5[@]}" "${FIX2[@]}"; do hasnt "^::notice::.*tests/build/${n//./\\.}"; done
  case_ "acceptance-fixtures, scope quick"
  : > "$TREE/timeout.log"
  ci acceptance-fixtures
  rc_is 0
  eq "$(head -n 1 <<<"$OUT")" "ci: scope=quick" "first line"
  hasnt '^ci: suite '
  hasnt '^stub '
  count_is '^::notice::' 2
  for n in "${FIX2[@]}"; do count_is "^::notice::.*tests/build/${n//./\\.}" 1; done
  eq "$(wc -l < "$TREE/timeout.log")" 0 "timeout calls when nothing runs"
}

t_A5() {
  ci_tree a5
  local scope mode i n list
  for scope in - empty full quick; do
    scope_env "$scope"
    case_ "acceptance, scope $scope"
    ci acceptance
    rc_is 0
    eq "$(head -n 1 <<<"$OUT")" "ci: scope=$([[ $scope == quick ]] && echo quick || echo full)" "first line"
    eq "$(suite_seq)" "$(join_list "${SUITES[@]}")" "the ten scripts, in order"
    eq "$(grep -E '^ci: suite ' <<<"$OUT")" "$(suite_pairs "${SUITES[@]}")" "suite lines"
    hasnt '^::notice::'
  done
  case_ "the acceptance list is the two full lists together"
  scope_env full
  ci acceptance-repo
  local repo_seq
  repo_seq=$(suite_seq)
  ci acceptance-fixtures
  local fix_seq all_seq
  fix_seq=$(suite_seq)
  ci acceptance
  all_seq=$(suite_seq)
  eq "$(tr ' ' '\n' <<<"$repo_seq $fix_seq" | sort | paste -sd' ' -)" "$(tr ' ' '\n' <<<"$all_seq" | sort | paste -sd' ' -)" "union of the full lists vs acceptance"
  eq "$(wc -w <<<"$all_seq" | tr -d ' ')" 10 "scripts run by acceptance"

  scope_env full
  for mode in acceptance acceptance-repo acceptance-fixtures; do
    case "$mode" in
      acceptance) list=("${SUITES[@]}") ;;
      acceptance-repo) list=("${REPO7[@]}") ;;
      acceptance-fixtures) list=("${FIX2[@]}") ;;
    esac
    for i in "${!list[@]}"; do
      case_ "$mode, ${list[$i]} fails with 5"
      clear_rc
      stub_rc "${list[$i]}" 5
      ci "$mode"
      rc_is 1
      eq "$(suite_seq)" "$(join_list "${list[@]}")" "every script still runs"
      for n in "${list[@]}"; do
        if [[ $n == "${list[$i]}" ]]; then line_is "ci: suite tests/build/$n exit=5"; else line_is "ci: suite tests/build/$n exit=0"; fi
      done
    done
    case_ "$mode, every script fails"
    clear_rc
    for n in "${list[@]}"; do stub_rc "$n" 2; done
    ci "$mode"
    rc_is 1
    for n in "${list[@]}"; do line_is "ci: suite tests/build/$n exit=2"; done
    clear_rc
  done
  scope_env quick
  case_ "acceptance-repo, quick, a suite fails"
  stub_rc gates-declared.acceptance.sh 4
  ci acceptance-repo
  rc_is 1
  line_is "ci: suite tests/build/gates-declared.acceptance.sh exit=4"
  line_is "ci: suite tests/build/measurement-harness.acceptance.sh exit=0"
  clear_rc
}

t_A6() {
  ci_tree a6
  local v mode
  for v in Full QUICK none fast 1 "full " " quick" "quick,full" "a b"; do
    for mode in "${MODES[@]}" bogus; do
      case_ "DOMENT_CI_SCOPE='$v', mode $mode"
      CI_ENV=("DOMENT_CI_SCOPE=$v")
      ci "$mode"
      rc_is 2
      line_is "ci: DOMENT_CI_SCOPE must be full or quick, got '$v'"
      hasnt '^(stub |ci: suite |ci: scope=|ci: verify ok)'
    done
  done
  case_ "full, quick and empty are accepted"
  for v in full quick ""; do
    CI_ENV=("DOMENT_CI_SCOPE=$v")
    ci acceptance
    rc_is 0
    hasnt 'must be full or quick'
  done
}

# ---------------------------------------------------------------- the workflow, read as data

WF_PY=$OUTSIDE/workflow-check.py
cat > "$WF_PY" <<'PY'
import re
import sys
import types

import yaml

mode, path = sys.argv[1], sys.argv[2]
wf = yaml.safe_load(open(path, encoding="utf-8"))
notes = []


def note(msg):
    notes.append(msg)


ns = types.SimpleNamespace


def ev(expr, ctx):
    e = str(expr).strip()
    m = re.fullmatch(r"\$\{\{(.*)\}\}", e, re.S)
    if m:
        e = m.group(1)
    e = e.replace("&&", " and ").replace("||", " or ")
    e = re.sub(r"!(?!=)", " not ", e)
    # The expression comes from this repository's own workflow file; builtins are empty and the names are the context's.
    env = dict(ctx)
    env.update(cancelled=lambda: False, success=lambda: True, failure=lambda: False, always=lambda: True)
    return eval(e, {"__builtins__": {}}, env)


def gh(event, ref, base=""):
    return ns(event_name=event, ref=ref, base_ref=base, event=ns(pull_request=ns(head=ns(repo=ns(full_name="o/r")))), repository="o/r")


def find_steps(pattern):
    found = []
    for jname, job in wf["jobs"].items():
        for i, step in enumerate(job.get("steps", [])):
            if re.search(pattern, step.get("run", "") or ""):
                found.append((jname, i, step))
    return found


triggers = wf.get(True, wf.get("on", {}))
if isinstance(triggers, str):
    triggers = [triggers]
trigger_names = list(triggers)

if mode in ("a7", "a6"):
    steps = find_steps(r"build/ci\.sh \$\{\{ matrix\.suite \}\}")
    if len(steps) != 1:
        note(f"{len(steps)} steps run build/ci.sh with the matrix suite, expected 1")
    else:
        jname, idx, step = steps[0]
        job = wf["jobs"][jname]
        if mode == "a7":
            suites = job.get("strategy", {}).get("matrix", {}).get("suite")
            if suites != ["check", "acceptance-repo", "acceptance-fixtures"]:
                note(f"matrix suite is {suites}, expected [check, acceptance-repo, acceptance-fixtures]")
            if step["run"].strip() != "bash build/ci.sh ${{ matrix.suite }}":
                note(f"run step is {step['run'].strip()!r}")
        suites = job.get("strategy", {}).get("matrix", {}).get("suite") or ["check"]
        merged = {}
        merged.update(wf.get("env") or {})
        merged.update(job.get("env") or {})
        merged.update(step.get("env") or {})
        expr = merged.get("DOMENT_CI_SCOPE")
        if expr is None:
            note("the run step sets no DOMENT_CI_SCOPE")
        else:
            cases = [
                ("push", "refs/heads/master", "", "full"),
                ("push", "refs/heads/feature/x", "", "quick"),
                ("push", "refs/heads/release/1.0", "", "quick"),
                ("push", "refs/heads/probe/y", "", "quick"),
                ("push", "refs/heads/main", "", "quick"),
                ("pull_request", "refs/pull/7/merge", "master", "full"),
                ("workflow_dispatch", "refs/heads/master", "", "full"),
                ("workflow_dispatch", "refs/heads/feature/x", "", "full"),
            ]
            for suite in suites:
                for event, ref, base, want in cases:
                    try:
                        got = ev(expr, {"github": gh(event, ref, base), "matrix": ns(suite=suite)})
                    except Exception as exc:  # noqa: BLE001
                        note(f"cannot evaluate DOMENT_CI_SCOPE for {event} {ref}: {exc}")
                        continue
                    if got != want:
                        note(f"{event} on {ref} (suite {suite}) gets scope {got!r}, expected {want!r}")
            if mode == "a6":
                for event in trigger_names:
                    if event == "push":
                        continue
                    for ref in ("refs/heads/master", "refs/heads/feature/x", "refs/pull/9/merge"):
                        got = ev(expr, {"github": gh(event, ref, "master"), "matrix": ns(suite="check")})
                        if got != "full":
                            note(f"event {event} on {ref} gets scope {got!r}, expected 'full'")
                if "push" not in trigger_names:
                    note("the workflow has no push trigger")
                print("INFO triggers: " + ",".join(trigger_names))

if mode == "a17":
    steps = find_steps(r"build/ci\.sh timing")
    if len(steps) != 1:
        note(f"{len(steps)} steps run build/ci.sh timing, expected 1")
    else:
        jname, idx, step = steps[0]
        job = wf["jobs"][jname]
        run_steps = find_steps(r"build/ci\.sh \$\{\{ matrix\.suite \}\}")
        if not run_steps or run_steps[0][0] != jname or run_steps[0][1] >= idx:
            note("the timing step does not come after the run step in the same job")
        if step.get("continue-on-error") is not True:
            note(f"continue-on-error is {step.get('continue-on-error')!r}, expected true")
        if step.get("timeout-minutes") != 20:
            note(f"timeout-minutes is {step.get('timeout-minutes')!r}, expected 20")
        cond = step.get("if")
        if cond is None:
            note("the timing step has no if")
        else:
            passed = ns(verify=ns(outcome="success"))
            for suite in job["strategy"]["matrix"]["suite"]:
                got = bool(ev(cond, {"matrix": ns(suite=suite), "github": gh("push", "refs/heads/master"), "steps": passed}))
                want = suite == "check"
                if got != want:
                    note(f"the timing step's if is {got} for suite {suite}, expected {want}")
            failed = ns(verify=ns(outcome="failure"))
            if bool(ev(cond, {"matrix": ns(suite="check"), "github": gh("push", "refs/heads/master"), "steps": failed})):
                note("the timing step runs after a failed verify step")

for n in notes:
    print("NOTE " + n)
PY

wf_check() { # wf_check <a6|a7|a17>: the workflow's checks as notes
  local line
  if ! python3 -c 'import yaml' 2> /dev/null; then
    note "python3 with PyYAML is needed to read the workflow"
    return
  fi
  local out rc=0
  out=$(python3 -I "$WF_PY" "$1" "$REPO_ROOT/.github/workflows/ci.yml" 2>&1) || rc=$?
  while IFS= read -r line; do
    case $line in
      NOTE\ *) note "${line#NOTE }" ;;
      *) : ;;
    esac
  done <<<"$out"
  # A reader that dies prints no NOTE line, which would otherwise read as a pass.
  [[ $rc -eq 0 ]] || note "the workflow reader exited $rc: $(tail -n 1 <<<"$out")"
}

t_A6_scope() {
  case_ "the workflow gives quick only to a push to a branch other than master"
  wf_check a6
}
t_A7() {
  case_ "matrix, run step and DOMENT_CI_SCOPE per event"
  wf_check a7
}

t_A17() {
  ci_tree a17
  local mode pre n
  case_ "every mode but timing exports skip to check.sh, gate.sh, the suites and verify's processes"
  for pre in none outer; do
    CI_ENV=()
    [[ $pre == outer ]] && CI_ENV=(DOMENT_CHECK_TIMING_TESTS=run DOMENT_CHECK_TEST_MODULES=3)
    for mode in verify check acceptance acceptance-repo acceptance-fixtures; do
      case_ "$mode, outer values $pre"
      ci "$mode"
      rc_is 0
      if [[ $mode == verify ]]; then
        eq "$(grep '^df ' "$TREE/probe.log" | sed 's/^df MODULES=[^ ]* //' | sort -u)" "TIMING=skip" "DOMENT_CHECK_TIMING_TESTS seen by verify's processes"
        : > "$TREE/probe.log"
      else
        eq "$(grep -c '^stub .* TIMING=skip$' <<<"$OUT")" "$(grep -c '^stub ' <<<"$OUT")" "stub lines with TIMING=skip"
        [[ $(grep -c '^stub ' <<<"$OUT") -gt 0 ]] || note "no stub ran"
      fi
    done
  done

  local host nproc_want cg cgfile cpu_max clk gov
  host=$(cat /proc/sys/kernel/hostname)
  nproc_want=$(nproc)
  cgfile=
  while IFS= read -r cg; do [[ $cg == 0::* ]] && cgfile=/sys/fs/cgroup${cg#0::}; done < /proc/self/cgroup
  cpu_max=unknown
  [[ -r $cgfile/cpu.max ]] && cpu_max=$(head -n 1 "$cgfile/cpu.max")
  clk=unknown
  [[ -r /sys/devices/system/clocksource/clocksource0/current_clocksource ]] && clk=$(head -n 1 /sys/devices/system/clocksource/clocksource0/current_clocksource)
  gov=unknown
  [[ -r /sys/devices/system/cpu/cpu0/cpufreq/scaling_governor ]] && gov=$(head -n 1 /sys/devices/system/cpu/cpu0/cpufreq/scaling_governor)

  local code first
  for code in 0 1 7; do
    CI_ENV=(DOMENT_CHECK_TIMING_TESTS=run)
    case_ "timing, check.sh exits $code"
    clear_rc
    stub_rc check.sh "$code"
    ci timing
    rc_is "$code"
    line_is "ci: timing host=$host nproc=$nproc_want cpu.max=$cpu_max clocksource=$clk governor=$gov"
    has '^ci: timing timer 1000 waits of 1 ms, overshoot p50 -?[0-9]+ us, p99 -?[0-9]+ us, max -?[0-9]+ us$'
    has '^ci: timing steal=(unknown|-?[0-9]+) cpu\.pressure some=(unknown|-?[0-9]+) full=(unknown|-?[0-9]+)$'
    line_is "stub build/check.sh args=[test] MODULES=1 TIMING=only"
    count_is '^stub ' 1
    line_is "ci: timing tests exit=$code"
    if [[ $code -eq 0 ]]; then
      hasnt '^::warning::'
    else
      line_is "::warning::timing-bound tests failed on $host; not gating (bench register row 36)"
    fi
    local l_host l_timer l_stub l_after l_exit
    l_host=$(grep -n -m1 '^ci: timing host=' <<<"$OUT" | cut -d: -f1)
    l_timer=$(grep -n -m1 '^ci: timing timer ' <<<"$OUT" | cut -d: -f1)
    l_stub=$(grep -n -m1 '^stub build/check.sh' <<<"$OUT" | cut -d: -f1)
    l_after=$(grep -n -m1 '^ci: timing steal=' <<<"$OUT" | cut -d: -f1)
    l_exit=$(grep -n -m1 '^ci: timing tests exit=' <<<"$OUT" | cut -d: -f1)
    if ! [[ -n $l_host && -n $l_timer && -n $l_stub && -n $l_after && -n $l_exit ]] ||
      ! ((l_host < l_timer && l_timer < l_stub && l_stub < l_after && l_after < l_exit)); then
      note "the host block, check.sh, the after block and the exit line are not in that order: $l_host $l_timer $l_stub $l_after $l_exit"
    fi
    first=$(grep -m1 '^ci: timing timer ' <<<"$OUT")
    if [[ $first =~ p50\ (-?[0-9]+)\ us,\ p99\ (-?[0-9]+)\ us,\ max\ (-?[0-9]+)\ us ]]; then
      ((BASH_REMATCH[1] <= BASH_REMATCH[2] && BASH_REMATCH[2] <= BASH_REMATCH[3])) || note "timer percentiles are not ordered: $first"
    fi
  done
  clear_rc

  case_ "the workflow's timing step"
  wf_check a17
}

# ---------------------------------------------------------------- the record helper and the record's life

# rec_tree <name> <check.sh lines...>: $TREE with a stand-in build/check.sh that counts its calls in $TREE/calls
rec_tree() {
  TREE=$OUTSIDE/$1
  mkdir -p "$TREE/build"
  {
    echo "#!$BASH_BIN"
    echo "echo \"call args=[\$*]\" >> $(printf %q "$TREE/calls")"
    printf '%s\n' "${@:2}"
  } > "$TREE/build/check.sh"
  chmod +x "$TREE/build/check.sh"
}

t_A8() {
  rec_tree a8 'echo "check: dotnet stand-in"' 'echo "check: build ok"' 'echo "check: portable ok"' 'echo "check: aot ok"' \
    'echo "check: test ok"' 'echo "    total: 1"' 'echo "check: 4 steps run, 0 failed"' 'exit 0'
  local log=$OUTSIDE/a8-record/check.log
  mkdir -p "${log%/*}"
  local o1 o2
  # Two suites are two processes that find the record by its file.
  o1=$(ACCEPT_CHECK_LOG=$log RECORDS_DIR=$OUTSIDE/a8-unused timeout -k 10 120 bash -c 'source "$1/tests/build/lib/records.sh" && full_check_record "$2"' _ "$REPO_ROOT" "$TREE" 2>&1)
  o2=$(ACCEPT_CHECK_LOG=$log RECORDS_DIR=$OUTSIDE/a8-unused timeout -k 10 120 bash -c 'source "$1/tests/build/lib/records.sh" && full_check_record "$2"' _ "$REPO_ROOT" "$TREE" 2>&1)
  OUT=$o1$'\n'$o2
  case_ "one check.sh run for two suites"
  eq "$(wc -l < "$TREE/calls" 2> /dev/null | tr -d ' ')" 1 "check.sh calls"
  eq "$(head -n 1 "$TREE/calls" 2> /dev/null)" "call args=[]" "the run has no step argument"
  case_ "the record reaches the test step"
  grep -Fxq 'check: test ok' "$log" 2> /dev/null || note "the record at $log has no 'check: test ok' line"
  eq "$(tail -n 1 "$log" 2> /dev/null)" "exit=0" "the record's last line"
  case_ "one made line"
  count_is "^records: made $log\$" 1
  count_is '^records: made ' 1
}

# make_record <dir> <ok|failed> <with-left|no-left>: a record at <dir>/check.log
make_record() {
  mkdir -p "$1"
  if [[ $2 == ok ]]; then
    printf '%s\n' 'check: dotnet 10.0.404 at /stand-in' 'check: build ok' 'check: portable ok' 'check: aot ok' 'check: test ok' \
      '    total: 1' '    failed: 0' '    succeeded: 1' '    skipped: 0' 'check: 4 steps run, 0 failed' 'exit=0' > "$1/check.log"
  else
    printf '%s\n' 'check: dotnet 10.0.404 at /stand-in' 'check: build ok' 'check: portable failed' '    stand-in cause' \
      'check: 2 steps run, 1 failed' 'exit=1' > "$1/check.log"
  fi
  rm -f "$1/check.log.left"
  [[ $3 == with-left ]] && : > "$1/check.log.left"
  return 0
}
suite_script() { [[ $1 == 1 ]] && echo repository-build.acceptance.sh || echo repository-build-nativeaot.acceptance.sh; }
suite_run() { # suite_run <1|2> <record> <regex of the ids>: the suite's cases with the record in ACCEPT_CHECK_LOG
  local filter
  [[ $1 == 1 ]] && filter="^($3):" || filter="^($3)\$"
  OUT=$(cd "$REPO_ROOT" && env "ACCEPT_CHECK_LOG=$2" DOMENT_CHECK_TEST_MODULES=1 DOMENT_CHECK_TIMING_TESTS=skip \
    timeout -k 60 5400 bash "tests/build/$(suite_script "$1")" "$filter" 2>&1) && RC=0 || RC=$?
}
fail_block() { # fail_block <id>: the indented lines under that test's FAIL line
  awk -v id="$1" '$1 == "FAIL" && $2 == id ":" { f = 1; next } f && /^[ \t]/ { print; next } { f = 0 }' <<<"$OUT"
}
passed_test() { grep -Eq "^(PASS|ok) +$1:" <<<"$OUT"; }

t_A10_failed() {
  local s id rec blk
  for s in 1 2; do
    rec=$OUTSIDE/a10f$s
    make_record "$rec" failed with-left
    suite_run "$s" "$rec/check.log" 'A4|A7|A17|A18|A19'
    for id in A4 A7 A17 A18 A19; do
      case_ "suite $s, $id reads a failed record"
      blk=$(fail_block "$id")
      if [[ -z $blk ]]; then
        passed_test "$id" && note "$id passed on a record whose last line is exit=1" || note "$id did not fail with a block; output: $(tail_out)"
        continue
      fi
      grep -F -- "$rec/check.log" <<<"$blk" | grep -Fq 'portable' ||
        note "$id's failure names no line with both the record $rec/check.log and its first failed step portable: $(head -n 3 <<<"$blk" | cut -c1-300)"
    done
  done
}

t_A10_left() {
  local s rec blk
  for s in 1 2; do
    rec=$OUTSIDE/a10l$s
    make_record "$rec" ok no-left
    suite_run "$s" "$rec/check.log" 'A19'
    case_ "suite $s, A19 with no .left beside a good record"
    blk=$(fail_block A19)
    if [[ -z $blk ]]; then
      note "A19 did not fail with its record's .left missing; output: $(tail_out)"
    else
      grep -Fq -- "$rec/check.log.left" <<<"$blk" || note "A19's failure does not name the missing file $rec/check.log.left: $(head -n 3 <<<"$blk" | cut -c1-300)"
    fi
    make_record "$rec" ok with-left
    suite_run "$s" "$rec/check.log" 'A19'
    case_ "suite $s, A19 with an empty .left beside a good record"
    passed_test A19 || note "A19 did not pass with an empty .left; output: $(tail_out)"
  done
}

t_A10_survive() {
  ci_tree a10s
  local mode scope paths first
  for scope in full quick; do
    for mode in acceptance acceptance-repo acceptance-fixtures; do
      for fail in 0 1; do
        case_ "$mode, scope $scope, a suite fails: $fail"
        clear_rc
        [[ $fail == 1 ]] && stub_rc run.sh 1 && stub_rc gates-declared.acceptance.sh 1
        : > "$TREE/seen.log"
        scope_env "$scope"
        ci "$mode"
        if [[ $fail == 1 && ! ($mode == acceptance-fixtures && $scope == quick) ]]; then rc_is 1; else rc_is 0; fi
        paths=$(awk '{ print $2 }' "$TREE/seen.log" | sort -u)
        if [[ $scope == full && $mode != acceptance-fixtures ]]; then
          eq "$(wc -l <<<"$paths" | tr -d ' ')" 1 "distinct ACCEPT_CHECK_LOG values among the suites"
          [[ -n $paths ]] || note "no suite saw ACCEPT_CHECK_LOG"
          first=$(head -n 1 "$TREE/seen.log")
          [[ $first == "record $paths exists=no dir=yes" ]] || note "the first suite saw '$first', expected the record absent in an existing directory"
        fi
        local p
        for p in $paths; do
          [[ ! -e $p && ! -e $p.left && ! -e ${p%/*} ]] || note "the record $p (or its directory) survived the ci.sh call"
        done
        eq "$(ls -A "$TREE/tmp" | wc -l | tr -d ' ')" 0 "entries left in TMPDIR"
      done
    done
  done
  clear_rc
}

# ---------------------------------------------------------------- A9: the two suites on the real tree

base_ids() { # base_ids <1|2>: the ids of the cases a suite had at the base commit
  if [[ $1 == 1 ]]; then
    git -C "$REPO_ROOT" show "$BASE_SHA:tests/build/repository-build.acceptance.sh" | sed -n '/^TESTS=(/,/^)/p' | grep -o '^  "[^:|]*' | sed 's/^  "//'
  else
    git -C "$REPO_ROOT" show "$BASE_SHA:tests/build/repository-build-nativeaot.acceptance.sh" | grep -o '\[A[0-9]*\]=' | tr -d '[]='
  fi
}

t_A9() {
  git -C "$REPO_ROOT" cat-file -e "$BASE_SHA^{commit}" 2> /dev/null || {
    note "the base commit $BASE_SHA is not in this checkout"
    return
  }
  local s calls id n real_full standins
  for s in 1 2; do
    case_ "suite $s with ACCEPT_CHECK_LOG unset"
    calls=$OUTSIDE/a9-$s.calls
    : > "$calls"
    OUT=$(cd "$REPO_ROOT" && env DOMENT_CHECK_TEST_MODULES=1 DOMENT_CHECK_TIMING_TESTS=skip "DOMENT_CHECK_CALL_LOG=$calls" \
      timeout -k 60 10800 bash "tests/build/$(suite_script "$s")" 2>&1) && RC=0 || RC=$?
    rc_is 0
    count_is '^records: made ' 1
    while IFS= read -r id; do
      [[ -n $id ]] || continue
      [[ $s == 2 && $id == A25 ]] && continue
      passed_test "${id//\//\\/}" || note "the case $id of the base commit has no passing line; output: $(grep -E "^(FAIL|PASS|ok) .*$id" <<<"$OUT" | head -n 2)"
    done < <(base_ids "$s")
    real_full=$(grep -cFx "$REPO_ROOT check.sh" "$calls")
    eq "$real_full" 1 "full build/check.sh runs on the real tree"
    if [[ $s == 1 ]]; then
      grep -Fq "$REPO_ROOT check.sh build test" "$calls" && note "the real tree still runs 'check.sh build test'"
      standins=$(grep -F ' check.sh build aot' "$calls" | grep -vF "$REPO_ROOT " | wc -l | tr -d ' ')
      [[ $standins -ge 1 ]] || note "no stand-in tree ran 'check.sh build aot'; calls: $(paste -sd'|' "$calls" | cut -c1-600)"
    fi
  done
}

# ---------------------------------------------------------------- A13: the diff under tests/Doment.*

nums() { sed -E 's/127\.0\.0\.1//g' | grep -Eo '[0-9][0-9_]*(\.[0-9]+)?' | sort; }
squash() { tr -d ' \t\n,'; }
t_A13() {
  git -C "$REPO_ROOT" cat-file -e "$BASE_SHA^{commit}" 2> /dev/null || {
    note "the base commit $BASE_SHA is not in this checkout"
    return
  }
  local files f allowed=(tests/Doment.Bench.Tests/ProbeTests.cs tests/Doment.Bench.Tests/RunTests.cs
    tests/Doment.Bench.Tests/network-test-bench.acceptance.cs)
  mapfile -t files < <(git -C "$REPO_ROOT" diff --name-only "$BASE_SHA" "$END_SHA" -- 'tests/Doment.*')
  for f in "${files[@]}"; do
    [[ " ${allowed[*]} " == *" $f "* ]] || note "$f changed since the base commit; only the race fixes of decision 14 may change a test file"
  done
  local removed added gone extra
  for f in "${files[@]}"; do
    [[ " ${allowed[*]} " == *" $f "* ]] || continue
    case_ "$f"
    removed=$(git -C "$REPO_ROOT" diff -U0 "$BASE_SHA" "$END_SHA" -- "$f" | grep -E '^-[^-]|^-$' | cut -c2-)
    added=$(git -C "$REPO_ROOT" diff -U0 "$BASE_SHA" "$END_SHA" -- "$f" | grep -E '^\+[^+]|^\+$' | cut -c2-)
    local base_asserts now_asserts
    base_asserts=$(git -C "$REPO_ROOT" show "$BASE_SHA:$f" | grep -c 'Assert')
    now_asserts=$(git -C "$REPO_ROOT" show "$END_SHA:$f" | grep -c 'Assert')
    ((now_asserts >= base_asserts)) || note "the file has $now_asserts Assert lines, it had $base_asserts"
    if [[ $f == */ProbeTests.cs ]]; then
      gone=$(comm -23 <(nums <<<"$removed") <(nums <<<"$added") | grep -Ev '^(4100|4101|4102|4103|20000)$' | paste -sd' ' -)
      [[ -z $gone ]] || note "numbers removed and not written back (a bound or count changed): $gone"
      # Assert lines that held no fixed port must all still be there.
      local lost
      lost=$(comm -23 <(git -C "$REPO_ROOT" show "$BASE_SHA:$f" | grep 'Assert' | grep -Ev '4100|4101|4102|4103|20000' | sed 's/^[ \t]*//' | sort) \
        <(git -C "$REPO_ROOT" show "$END_SHA:$f" | grep 'Assert' | sed 's/^[ \t]*//' | sort))
      [[ -z $lost ]] || note "assertions of the base commit that are gone or changed: $(head -n 2 <<<"$lost" | cut -c1-200)"
    else
      local a_norm r_norm
      a_norm=$(sed -E 's/"--start-after-ms", *"700"//g; s/startAfterMs: *700//g' <<<"$added" | squash)
      r_norm=$(squash <<<"$removed")
      eq "$a_norm" "$r_norm" "the added lines minus the start delays vs the removed lines"
      extra=$(grep -Ec 'startAfterMs: *700|"--start-after-ms", *"700"' <<<"$added" || true)
      [[ $extra -ge 1 ]] || note "no start delay was added"
    fi
  done
  case_ "the start delays sit in a7, a29 and RepliesRepeat"
  local names f2
  names=
  for f2 in tests/Doment.Bench.Tests/network-test-bench.acceptance.cs tests/Doment.Bench.Tests/RunTests.cs; do
    names+=$'\n'$(awk -v lines="$(git -C "$REPO_ROOT" diff -U0 "$BASE_SHA" "$END_SHA" -- "$f2" | sed -nE 's/^@@ -[0-9,]+ \+([0-9]+)(,([0-9]+))? @@.*/\1 \3/p' |
      awk '{ n = ($2 == "") ? 1 : $2; for (i = 0; i < n; i++) printf "%d ", $1 + i }')" '
      BEGIN { split(lines, a, " "); for (k in a) want[a[k]] = 1 }
      /public void [A-Za-z0-9_]+\(/ { match($0, /public void [A-Za-z0-9_]+/); m = substr($0, RSTART + 12, RLENGTH - 12) }
      (NR in want) && /startAfterMs: *700|"--start-after-ms", *"700"/ { print m }' <(git -C "$REPO_ROOT" show "$END_SHA:$f2"))
  done
  names=$(sed -E 's/^(a7|a29)_.*/\1/' <<<"$names" | grep . | sort -u | paste -sd' ' -)
  eq "$names" "RepliesRepeat a29 a7" "methods that carry a start delay"
}

# ---------------------------------------------------------------- A11 and A12: real runs on GitHub, read-only

gh_json() { # gh_json <gh args...>: retries, since the network is not steady
  local i out
  for i in 1 2 3 4; do
    out=$(cd "$REPO_ROOT" && timeout 120 gh "$@" 2> /dev/null) && [[ -n $out ]] && {
      printf '%s' "$out"
      return 0
    }
    sleep 5
  done
  return 1
}
job_table() { # job_table <run id>: "<name> <conclusion> <seconds>" per job, sorted by name
  gh_json run view "$1" --json jobs | jq -r '.jobs[] | "\(.name) \(.conclusion) \(((.completedAt | fromdateiso8601) - (.startedAt | fromdateiso8601)))"' | sort
}
THREE_JOBS=$'acceptance-fixtures\nacceptance-repo\ncheck'

t_A11() {
  command -v gh > /dev/null && command -v jq > /dev/null || {
    note "gh and jq are needed"
    return
  }
  local runs ids id
  runs=$(gh_json run list --workflow CI --created "$EVIDENCE_DATE" --limit 200 --json databaseId,event,headBranch,headSha,status,conclusion,startedAt,updatedAt) || {
    note "gh run list failed"
    return
  }
  ids=("${A11_RUNS[@]}")
  local prev=""
  for id in "${ids[@]}"; do
    jq -e --argjson id "$id" 'any(.[]; .databaseId == $id and .status == "completed"
      and (.event == "workflow_dispatch" or .event == "pull_request" or (.event == "push" and .headBranch == "master")))' <<<"$runs" > /dev/null ||
      note "run $id is not a completed full run of CI created on $EVIDENCE_DATE"
    # consecutive: no other full run started between two of them
    [[ -z $prev ]] || jq -e --argjson a "$prev" --argjson b "$id" '(.[] | select(.databaseId == $a) | .startedAt) as $s
      | (.[] | select(.databaseId == $b) | .startedAt) as $e
      | [.[] | select(.databaseId != $a and .databaseId != $b and .startedAt > $s and .startedAt < $e)
        | select(.event == "workflow_dispatch" or .event == "pull_request" or (.event == "push" and .headBranch == "master"))]
      | length == 0' <<<"$runs" > /dev/null || note "a full run of CI started between runs $prev and $id"
    prev=$id
  done
  local row
  row=$(grep -m1 '^| 36 ' "$REGISTER") || {
    note "bench register row 36 not found"
    return
  }
  local pos_sorted
  pos_sorted=$(for id in "${ids[@]}"; do
    pre=${row%%"$id"*}
    [[ $pre == "$row" ]] && echo "-1 $id" || echo "${#pre} $id"
  done | sort -n)
  local overlap=0 hosts_all="" sha table name conc secs d m s ok seg start end next
  for id in "${ids[@]}"; do
    case_ "full run $id"
    [[ $(jq -r --argjson id "$id" '.[] | select(.databaseId == $id) | .conclusion' <<<"$runs") == success ]] || note "the run did not conclude success"
    table=$(job_table "$id") || {
      note "gh run view $id failed"
      continue
    }
    eq "$(cut -d' ' -f1 <<<"$table")" "$THREE_JOBS" "job names (three-job layout)"
    while read -r name conc secs; do
      [[ $conc == success ]] || note "job $name concluded $conc"
      [[ $name != acceptance-repo ]] || { ((secs < 3600)) || note "acceptance-repo took $((secs / 60)) min $((secs % 60)) s, not under 60 minutes"; }
    done <<<"$table"
    # a second run of the workflow in progress while this one ran
    jq -e --argjson id "$id" '(.[] | select(.databaseId == $id)) as $r
      | [.[] | select(.databaseId != $id and .startedAt < $r.updatedAt and .updatedAt > $r.startedAt)] | length > 0' <<<"$runs" > /dev/null && overlap=1
    # the tests of the list are left out of the gating step at that commit
    sha=$(jq -r --argjson id "$id" '.[] | select(.databaseId == $id) | .headSha' <<<"$runs")
    [[ $(git -C "$REPO_ROOT" show "$sha:build/timing-tests.txt" 2> /dev/null | grep -Evc '^#|^$') -ge 1 ]] || note "no test in build/timing-tests.txt at $sha"
    git -C "$REPO_ROOT" show "$sha:build/ci.sh" 2> /dev/null | grep -Fq 'DOMENT_CHECK_TIMING_TESTS=skip' || note "build/ci.sh at $sha does not export DOMENT_CHECK_TIMING_TESTS=skip"
    # the register segment of this run: from its first mention to the next of the three runs' first mentions
    start=$(awk -v i="$id" '$2 == i { print $1 }' <<<"$pos_sorted")
    if [[ $start == -1 ]]; then
      note "bench register row 36 does not name run $id"
      continue
    fi
    next=$(awk -v s="$start" '$1 > s { print $1; exit }' <<<"$pos_sorted")
    if [[ -n $next ]]; then seg=${row:start:next-start}; else seg=${row:start}; fi
    hosts_all+=$seg
    while read -r name conc secs; do
      ok=0
      for d in $((secs - 1)) "$secs" $((secs + 1)); do
        m=$((d / 60))
        s=$((d % 60))
        [[ $seg == *"$m min $s s"* ]] && ok=1
      done
      [[ $ok -eq 1 ]] || note "bench register row 36 does not record the $name job's duration $((secs / 60)) min $((secs % 60)) s for run $id"
    done <<<"$table"
    [[ $seg == *'timing step'* ]] || note "bench register row 36 records no timing step outcome for run $id's check job"
    [[ $seg == *'steal'* && $seg == *'cpu.pressure'* ]] || note "bench register row 36 records no after block (steal, cpu.pressure) for run $id's check job"
    [[ $seg == *'timer overshoot'* ]] || note "bench register row 36 records no host block's timer sample for run $id's check job"
    [[ $seg == *clocksource* && $seg == *governor* ]] || note "bench register row 36 records no host block's clocksource and governor for run $id's check job"
  done
  case_ "the three runs together"
  [[ $overlap -eq 1 ]] || note "no run of the three overlapped another run of the workflow"
  [[ $hosts_all == *primary* ]] || note "no job of the three runs is recorded on primary"
  [[ $hosts_all == *secondary-25-10-2028* ]] || note "no job of the three runs is recorded on secondary-25-10-2028"
}

t_A12() {
  command -v gh > /dev/null && command -v jq > /dev/null || {
    note "gh and jq are needed"
    return
  }
  local runs id=$A12_RUN table name conc secs
  runs=$(gh_json run list --workflow CI --created "$EVIDENCE_DATE" --limit 200 --json databaseId,event,headBranch,status,conclusion,startedAt) || {
    note "gh run list failed"
    return
  }
  case_ "the recorded push of a branch other than master, run $id"
  jq -e --argjson id "$id" 'any(.[]; .databaseId == $id and .status == "completed" and .event == "push" and .headBranch != "master")' <<<"$runs" > /dev/null ||
    note "run $id is not a completed push run of a branch other than master created on $EVIDENCE_DATE"
  table=$(job_table "$id") || {
    note "gh run view $id failed"
    return
  }
  eq "$(cut -d' ' -f1 <<<"$table")" "$THREE_JOBS" "job names (three-job layout)"
  [[ $(jq -r --argjson id "$id" '.[] | select(.databaseId == $id) | .conclusion' <<<"$runs") == success ]] || note "the run did not conclude success"
  while read -r name conc secs; do
    [[ $conc == success ]] || note "job $name concluded $conc"
    ((secs < 2400)) || note "job $name took $((secs / 60)) min $((secs % 60)) s, not under 40 minutes"
  done <<<"$table"
}

TESTS=(
  "A1: build/check.sh test passes 3 modules by default and DOMENT_CHECK_TEST_MODULES otherwise|t_A1"
  "A2: build/check.sh refuses 0, -1 and two for DOMENT_CHECK_TEST_MODULES before any step|t_A2"
  "A3: every mode of build/ci.sh exports DOMENT_CHECK_TEST_MODULES=1|t_A3"
  "A4: acceptance-repo and acceptance-fixtures run their lists per scope, the fixtures under timeout -k 30 2400|t_A4"
  "A5: acceptance runs all ten scripts in order, equals the two full lists, and runs every script through failures|t_A5"
  "A6: ci.sh refuses any other DOMENT_CI_SCOPE with exit 2|t_A6"
  "A6: no event but a push to a branch other than master gets quick|t_A6_scope"
  "A7: the workflow's matrix, run step and DOMENT_CI_SCOPE per event|t_A7"
  "A8: two suites make one check.sh run through the record helper and it prints records: made once|t_A8"
  "A9: each repository-build suite records its own run and checks every case it checked before|t_A9"
  "A10: a failed record fails every case that reads it, naming the record and its first failed step|t_A10_failed"
  "A10: a record with no .left fails A19's normal-run case, naming the missing file|t_A10_left"
  "A10: no record survives the build/ci.sh call that made it|t_A10_survive"
  "A11: three consecutive full runs of CI pass on the three-job layout and are recorded in bench register row 36|t_A11"
  "A12: the recorded push of a branch other than master passes every entry, each job under 40 minutes|t_A12"
  "A13: no timing bound or assertion under tests/Doment.* is loosened, only the race fixes changed|t_A13"
  "A15: build/check.sh test passes the timing filters per DOMENT_CHECK_TIMING_TESTS and the list|t_A15"
  "A15: a line of spaces in the list is not an entry (second reading of blank)|t_A15_spaces"
  "A16: build/check.sh refuses a bad DOMENT_CHECK_TIMING_TESTS and an empty list before any step|t_A16"
  "A17: ci.sh exports skip, its timing mode reports the host and the exit, and the workflow's timing step|t_A17"
)

passed=0
failed=0
for entry in "${TESTS[@]}"; do
  name=${entry%%|*}
  fn=${entry##*|}
  if [[ -n $FILTER ]] && ! grep -Eq -- "$FILTER" <<<"$name"; then continue; fi
  FAILS=()
  CASE=
  CK_ENV=()
  CI_ENV=()
  "$fn"
  if [[ ${#FAILS[@]} -eq 0 ]]; then
    echo "PASS $name"
    passed=$((passed + 1))
  else
    echo "FAIL $name"
    printf '    %s\n' "${FAILS[@]}"
    failed=$((failed + 1))
  fi
done
echo "$passed passed, $failed failed"
[[ $failed -eq 0 ]]
