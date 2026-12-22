#!/usr/bin/env bash
# CI entry points: build/ci.sh verify|check|timing|acceptance|acceptance-repo|acceptance-fixtures. The workflow runs
# every step after the framework checkout here; DOMENT_CI_SCOPE (full or quick) picks the acceptance suites.
set -uo pipefail

# The tree that holds this script, found without git, as build/check.sh finds it.
ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd -P)

usage() {
  echo "usage: build/ci.sh verify|check|timing|acceptance|acceptance-repo|acceptance-fixtures" >&2
  exit 2
}
[[ $# -eq 1 ]] || usage

verify() {
  local fw=${DOMENT_CI_FRAMEWORK:-$ROOT/external/darkraise-framework}
  local zlib=${DOMENT_CI_ZLIB_INCLUDE:-/usr/include}
  local min_gb=${DOMENT_CI_MIN_FREE_GB:-20}
  local failed=0 path

  if [[ -n $(git -C "$fw" config --get core.sshCommand 2>/dev/null) ]]; then
    echo "::error::the deploy key is still configured in the framework checkout (core.sshCommand)"
    failed=1
  fi

  if [[ -n ${RUNNER_TEMP:-} ]]; then
    while IFS= read -r path; do
      [[ -f $path && ! -L $path ]] || continue
      echo "::error::a private key is still present under RUNNER_TEMP: $path"
      failed=1
    done < <(grep -rlF -D skip -- 'PRIVATE KEY-----' "$RUNNER_TEMP" 2>/dev/null)
  fi

  if [[ -d $fw/.git/lfs/objects && -n $(find "$fw/.git/lfs/objects" -type f -print -quit) ]]; then
    echo "::error::LFS objects were downloaded into the framework checkout"
    failed=1
  fi

  local records=()
  mapfile -d '' records < <(git -C "$fw" status --porcelain=v1 -z --ignored=matching --untracked-files=all 2>/dev/null)
  if ! wait "$!"; then
    echo "::error::cannot read the framework checkout's status at $fw"
    failed=1
  else
    # Build output and IDE folders are allowed, as in build/Doment.BuildChecks.cs. A rename's or copy's second record
    # (its source path) carries no status code and is skipped.
    local record code skip_next=0 part parts allowed dirty=
    for record in "${records[@]}"; do
      if [[ $skip_next == 1 ]]; then
        skip_next=0
        continue
      fi
      code=${record:0:2}
      path=${record:3}
      [[ $code == R* || $code == C* ]] && skip_next=1
      allowed=0
      IFS=/ read -ra parts <<<"$path"
      for part in "${parts[@]}"; do
        case $part in bin | obj | .vs | .idea) allowed=1 ;; esac
      done
      if [[ $allowed == 0 ]]; then
        dirty=$path
        break
      fi
    done
    if [[ -n $dirty ]]; then
      echo "::error::the framework checkout is not clean: $dirty"
      failed=1
    fi
  fi

  local tool pkg where="ghr's managed packages on the runner host"
  [[ ${RUNNER_ENVIRONMENT:-} == github-hosted ]] && where="the GitHub-hosted step of .github/workflows/ci.yml"
  for tool in clang:clang jq:jq file:file ps:procps pgrep:procps flock:util-linux ip:iproute2 unshare:util-linux \
    nsenter:util-linux setpriv:util-linux ffmpeg:ffmpeg ffprobe:ffmpeg; do
    pkg=${tool#*:}
    tool=${tool%%:*}
    if ! command -v "$tool" > /dev/null 2>&1; then
      echo "::error::$pkg is missing on the runner; add it to $where"
      failed=1
    fi
  done
  if [[ ! -f $zlib/zlib.h ]]; then
    echo "::error::zlib1g-dev is missing on the runner; add it to $where"
    failed=1
  fi

  # `<>` would create a missing file, so a missing device is caught first.
  local tun=${DOMENT_CI_TUN:-/dev/net/tun}
  if [[ ! -e $tun ]] || ! { : <> "$tun"; } 2> /dev/null; then
    echo "::error::cannot open the TUN device $tun read-write; the network test bench needs it on the runner"
    failed=1
  fi

  local free_gb
  free_gb=$(df -Pk "$ROOT" | awk 'NR == 2 { print int($4 / 1048576) }')
  if [[ ! $free_gb =~ ^[0-9]+$ ]]; then
    echo "::error::cannot read the free space at $ROOT"
    failed=1
  elif ((free_gb < min_gb)); then
    echo "::error::workspace has $free_gb GB free at $ROOT, needs $min_gb GB"
    failed=1
  fi

  [[ $failed == 0 ]] || return 1
  echo "ci: verify ok"
}

# A CI runner may refuse unprivileged user namespaces (AppArmor); the tests that start the network test bench then
# skip instead of failing; local runs leave this unset and keep failing on a missing prerequisite.
export DOMENT_BENCH_SKIP_UNAVAILABLE=1
# Test modules run one at a time on CI: ghr gives each runner a 3-CPU quota, under which three modules at once
# push timing-bound tests past their bounds (bench register row 36).
export DOMENT_CHECK_TEST_MODULES=1
# The tests of build/timing-tests.txt miss their bounds on ghr whatever the quota or the load from other jobs (spec
# decision 13), so every gating test step leaves them out and `timing` runs them in a step that does not gate.
export DOMENT_CHECK_TIMING_TESTS=skip

check() {
  local rc=0 pin=0 line skipped=0
  # Bash builtins only: the stand-in trees of tests/build/ci-pushed-branches.acceptance.sh have no tee or sed.
  while IFS= read -r line; do
    printf '%s\n' "$line"
    [[ $line =~ ^\ {4}skipped:\ ([0-9]+)$ ]] && skipped=${BASH_REMATCH[1]}
  done < <(bash "$ROOT/build/check.sh" 2>&1)
  wait "$!" || rc=1
  if [[ $skipped != 0 ]]; then
    echo "::warning::$skipped tests were skipped: the network test bench's prerequisites are missing on this runner"
  fi
  [[ ${DOMENT_CI_PIN_ON_MASTER:-} == 1 ]] && pin=1
  echo "ci: gate DOMENT_GATE_PIN_ON_MASTER=$pin"
  DOMENT_GATE_NO_FETCH=1 DOMENT_GATE_PIN_ON_MASTER=$pin bash "$ROOT/build/gate.sh" || rc=1
  return "$rc"
}

# timing_read <file>: the file's first line, or `unknown` when the host does not expose it.
timing_read() {
  local v=unknown
  [[ -r $1 ]] && IFS= read -r v < "$1"
  printf '%s\n' "${v:-unknown}"
}

# timing_counters <cgroup dir>: `<steal ticks> <cpu.pressure some total> <full total>`, each `unknown` when absent.
timing_counters() {
  local steal=unknown some=unknown full=unknown kind rest
  [[ -r /proc/stat ]] && read -r _ _ _ _ _ _ _ _ steal _ < /proc/stat
  if [[ -r $1/cpu.pressure ]]; then
    while read -r kind rest; do
      [[ $rest =~ total=([0-9]+) ]] || continue
      [[ $kind == some ]] && some=${BASH_REMATCH[1]}
      [[ $kind == full ]] && full=${BASH_REMATCH[1]}
    done < "$1/cpu.pressure"
  fi
  echo "${steal:-unknown} $some $full"
}

timing_delta() { [[ $1 =~ ^[0-9]+$ && $2 =~ ^[0-9]+$ ]] && echo $(($2 - $1)) || echo unknown; }

# timing_timer: how late 1000 waits of 1 ms wake. The read end of a pipe opened read-write never sees data or end of
# file, so `read -t` always times out, with no tool the stand-in trees lack.
timing_timer() {
  local fd i t0 t1
  exec {fd}<> <(:)
  for ((i = 0; i < 1000; i++)); do
    t0=${EPOCHREALTIME/./}
    read -r -t 0.001 -u "$fd" _
    t1=${EPOCHREALTIME/./}
    echo $((t1 - t0 - 1000))
  done | sort -n | awk '{ v[NR] = $1 } END {
    printf "ci: timing timer 1000 waits of 1 ms, overshoot p50 %d us, p99 %d us, max %d us\n", v[500], v[990], v[NR] }'
  exec {fd}<&-
}

timing() {
  local line cg=/sys/fs/cgroup host=${HOSTNAME:-unknown} nproc=unknown rc=0 before after
  while IFS= read -r line; do
    [[ $line == 0::* ]] && cg=/sys/fs/cgroup${line#0::}
  done < /proc/self/cgroup
  command -v nproc > /dev/null && nproc=$(nproc)
  echo "ci: timing host=$host nproc=$nproc cpu.max=$(timing_read "$cg/cpu.max")" \
    "clocksource=$(timing_read /sys/devices/system/clocksource/clocksource0/current_clocksource)" \
    "governor=$(timing_read /sys/devices/system/cpu/cpu0/cpufreq/scaling_governor)"
  timing_timer
  read -r -a before < <(timing_counters "$cg")
  # 1020 s keeps a hung test inside the workflow step's 20 minutes, with time left for the after block.
  DOMENT_CHECK_TIMING_TESTS=only DOMENT_CHECK_TIMEOUT=1020 bash "$ROOT/build/check.sh" test 2>&1 || rc=$?
  read -r -a after < <(timing_counters "$cg")
  echo "ci: timing steal=$(timing_delta "${before[0]}" "${after[0]}")" \
    "cpu.pressure some=$(timing_delta "${before[1]}" "${after[1]}") full=$(timing_delta "${before[2]}" "${after[2]}")"
  echo "ci: timing tests exit=$rc"
  [[ $rc -eq 0 ]] || echo "::warning::timing-bound tests failed on $host; not gating (bench register row 36)"
  return "$rc"
}

# Acceptance scripts under tests/build/. `acceptance` runs all of them, whatever the scope: the first two repository
# suites, the fixture scripts, then the rest.
REPO_SUITES=(repository-build.acceptance.sh repository-build-nativeaot.acceptance.sh ci-pushed-branches.acceptance.sh
  gates-declared.acceptance.sh walking-skeleton.acceptance.sh measurement-harness.acceptance.sh
  media-transport.acceptance.sh media-sources.acceptance.sh)
QUICK_SUITES=("${REPO_SUITES[@]:2}")
FIXTURE_SCRIPTS=(run.sh architecture-decisions.acceptance.sh)
ALL_SCRIPTS=("${REPO_SUITES[@]:0:2}" "${FIXTURE_SCRIPTS[@]}" "${REPO_SUITES[@]:2}")
NO_SCRIPTS=()

# run_scripts <list of the mode's full scope> <list to run>: each script runs even when an earlier one failed; the
# mode fails when any failed.
run_scripts() {
  local -n scope_list=$1 run_list=$2
  local rc=0 script script_rc
  echo "ci: scope=$SCOPE"
  for script in "${scope_list[@]}"; do
    [[ " ${run_list[*]} " == *" $script "* ]] || echo "::notice::ci: tests/build/$script skipped: DOMENT_CI_SCOPE=quick"
  done
  for script in "${run_list[@]}"; do
    echo "ci: suite tests/build/$script"
    # The fixture scripts keep the limit suite 2's A25 gave them, so a hang still prints its exit line.
    if [[ " ${FIXTURE_SCRIPTS[*]} " == *" $script "* ]]; then
      timeout -k 30 2400 bash "$ROOT/tests/build/$script" && script_rc=0 || script_rc=$?
    else
      bash "$ROOT/tests/build/$script" && script_rc=0 || script_rc=$?
    fi
    echo "ci: suite tests/build/$script exit=$script_rc"
    [[ $script_rc == 0 ]] || rc=1
  done
  return "$rc"
}

# The repository-build suites share one recorded full check.sh run at this path, which lives only as long as this call.
record_dir() {
  RECORD_DIR=$(mktemp -d)
  trap 'rm -rf "$RECORD_DIR"' EXIT
  export ACCEPT_CHECK_LOG=$RECORD_DIR/check.log
}

acceptance() {
  record_dir
  run_scripts ALL_SCRIPTS ALL_SCRIPTS
}

acceptance_repo() {
  if [[ $SCOPE == full ]]; then
    record_dir
    run_scripts REPO_SUITES REPO_SUITES
  else
    unset ACCEPT_CHECK_LOG
    run_scripts REPO_SUITES QUICK_SUITES
  fi
}

acceptance_fixtures() {
  if [[ $SCOPE == full ]]; then
    run_scripts FIXTURE_SCRIPTS FIXTURE_SCRIPTS
  else
    run_scripts FIXTURE_SCRIPTS NO_SCRIPTS
  fi
}

SCOPE=${DOMENT_CI_SCOPE:-full}
if [[ $SCOPE != full && $SCOPE != quick ]]; then
  echo "ci: DOMENT_CI_SCOPE must be full or quick, got '$DOMENT_CI_SCOPE'" >&2
  exit 2
fi

case $1 in
  verify) verify ;;
  check) check ;;
  timing) timing ;;
  acceptance) acceptance ;;
  acceptance-repo) acceptance_repo ;;
  acceptance-fixtures) acceptance_fixtures ;;
  *) usage ;;
esac
