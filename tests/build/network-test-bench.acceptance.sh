#!/usr/bin/env bash
# Acceptance tests of the network test bench spec's build-side statements (A16, A23, A30), named by its acceptance
# numbers.
# Usage: bash tests/build/network-test-bench.acceptance.sh [<extended regex on the test name>]
# ACC_QUICK=1 skips the long runs: A16's gates and the suite run of A30.
set -uo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd -P)
FILTER=${1:-}

export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 UseSharedCompilation=false
export DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
unset DOMENT_CI_SCOPE DOMENT_CHECK_TEST_MODULES DOMENT_CHECK_TIMING_TESTS ACCEPT_CHECK_LOG \
  DARKRAISE_FRAMEWORK_PATH DARKRAISE_FRAMEWORK_REPO FrameworkPinStrict DOMENT_GATE_NO_FETCH DOMENT_GATE_PIN_ON_MASTER \
  GITHUB_ACTIONS DOMENT_CI_PIN_ON_MASTER DOMENT_CI_ZLIB_INCLUDE DOMENT_CI_MIN_FREE_GB DOMENT_CI_FRAMEWORK RUNNER_TEMP \
  DOMENT_CI_TUN
export GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1 GIT_LFS_SKIP_SMUDGE=1
export GIT_AUTHOR_NAME=acceptance GIT_AUTHOR_EMAIL=acceptance@doment.invalid
export GIT_COMMITTER_NAME=acceptance GIT_COMMITTER_EMAIL=acceptance@doment.invalid

OUTSIDE=$(mktemp -d "${TMPDIR:-/tmp}/doment-bench-acc.XXXXXX")
trap 'rm -rf "$OUTSIDE"' EXIT
trap 'exit 143' TERM INT

# shellcheck source=lib/records.sh
source "$REPO_ROOT/tests/build/lib/records.sh"
RECORDS_DIR=$OUTSIDE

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
eq() { [[ $1 == "$2" ]] || note "expected '$2', got '$1' ($3)"; }

# run <dir> <seconds> <command...>: sets OUT and RC from the command's standard output and error together.
run() {
  local dir=$1 secs=$2
  shift 2
  OUT=$(cd "$dir" && env "${ENVV[@]}" timeout -k 10 "$secs" "$@" 2>&1) && RC=0 || RC=$?
}
ENVV=(DOMENT_ACC=1)

CHECK_LOG=

t_A16() {
  local sln proj platform
  sln=$(<"$REPO_ROOT/doment.slnx")
  for proj in tools/Doment.Bench/Doment.Bench.csproj tests/Doment.Bench.Tests/Doment.Bench.Tests.csproj; do
    case_ "$proj in doment.slnx"
    grep -qF "Path=\"$proj\"" <<<"$sln" || note "doment.slnx does not list $proj"
    case_ "$proj is linux"
    platform=$(cd "$REPO_ROOT" && timeout 300 dotnet msbuild "$proj" -nologo -getProperty:DomentPlatform -p:Configuration=Release 2>&1 | tail -n 1)
    eq "${platform,,}" linux "DomentPlatform of $proj"
  done
  case_ "the bench does not publish with NativeAOT"
  platform=$(cd "$REPO_ROOT" && timeout 300 dotnet msbuild tools/Doment.Bench/Doment.Bench.csproj -nologo -getProperty:PublishAot -p:Configuration=Release 2>&1 | tail -n 1)
  [[ ${platform,,} != true ]] || note "tools/Doment.Bench sets PublishAot"
  [[ -n ${ACC_QUICK:-} ]] && return
  case_ "gates 1 to 3 through build/check.sh"
  rm -rf "$REPO_ROOT/artifacts/publish/doment-bench" "$REPO_ROOT/artifacts/publish/Doment.Bench"
  full_check_record "$REPO_ROOT"
  CHECK_LOG=$(records_path)
  OUT=$(sed '$d' "$CHECK_LOG")
  RC=$(tail -n 1 "$CHECK_LOG" | sed -nE 's/^exit=([0-9]+)$/\1/p')
  has '^check: build ok$'
  has '^check: portable ok$'
  has '^check: aot ok$'
  has '^check: test ok$'
  has '^check: 4 steps run, 0 failed$'
  local names count
  names=$(grep -E '^check: portable ' <<<"$OUT" | grep -E ' (linux|win)-x64$' | awk '{print $3}' | sort -u)
  count=$(grep -c . <<<"$names")
  eq "$count" 14 "projects the portable step builds: $(paste -sd' ' <<<"$names")"
  hasnt '^check: portable Doment\.Bench'
  [[ -e $REPO_ROOT/artifacts/publish/doment-bench || -e $REPO_ROOT/artifacts/publish/Doment.Bench ]] && note "aot published the bench"
  case_ "gate 4"
  ENVV=(DOMENT_ACC=1 DOMENT_GATE_NO_FETCH=1)
  run "$REPO_ROOT" 600 bash build/gate.sh
  rc_is 0
  has '^gate: [0-9]+ projects checked, [0-9]+ packages seen, 0 violations$'
}

CI_TOOLS=(clang jq file ps pgrep flock ip unshare nsenter setpriv ffmpeg ffprobe)

# ci_tree <name>: a stand-in tree with a copy of build/ci.sh, a clean framework checkout, and a PATH made of system
# tool links and stub tools, so only the stubs vary.
ci_tree() {
  TREE=$OUTSIDE/$1
  mkdir -p "$TREE/build" "$TREE/sys" "$TREE/stub" "$TREE/zlib" "$TREE/temp" "$TREE/fw/src"
  cp "$REPO_ROOT/build/ci.sh" "$TREE/build/ci.sh"
  local t
  for t in bash env git df find grep sed awk cat dirname basename readlink mktemp rm ls head wc sort tr cut timeout; do
    ln -s "$(command -v "$t")" "$TREE/sys/$t"
  done
  for t in "${CI_TOOLS[@]}"; do
    printf '#!/bin/sh\nexit 0\n' > "$TREE/stub/$t"
    chmod +x "$TREE/stub/$t"
  done
  : > "$TREE/zlib/zlib.h"
  : > "$TREE/tun"
  echo a > "$TREE/fw/src/a.txt"
  git -C "$TREE/fw" init -q
  git -C "$TREE/fw" add -A
  git -C "$TREE/fw" commit -qm init
}
verify() { # verify [NAME=value...]: ci.sh verify in the stand-in tree with the given extra variables
  ENVV=(DOMENT_ACC=1 "PATH=$TREE/sys:$TREE/stub" "DOMENT_CI_FRAMEWORK=$TREE/fw" "DOMENT_CI_ZLIB_INCLUDE=$TREE/zlib"
    DOMENT_CI_MIN_FREE_GB=0 "RUNNER_TEMP=$TREE/temp" "DOMENT_CI_TUN=$TREE/tun" "$@")
  run "$TREE" 120 bash build/ci.sh verify
}

t_A23() {
  ci_tree a23
  local tool package
  case_ "every tool and the device present"
  verify
  rc_is 0
  has '^ci: verify ok$'
  for tool in ip unshare nsenter setpriv; do
    package=util-linux
    [[ $tool == ip ]] && package=iproute2
    case_ "$tool missing"
    mv "$TREE/stub/$tool" "$TREE/$tool.off"
    verify
    mv "$TREE/$tool.off" "$TREE/stub/$tool"
    rc_is 1
    has "^::error::.*$package"
    hasnt '^ci: verify ok$'
  done
  case_ "TUN device missing"
  verify "DOMENT_CI_TUN=$TREE/no-such-device"
  rc_is 1
  has "^::error::.*$TREE/no-such-device"
  case_ "TUN device that cannot be opened read-write"
  mkdir "$TREE/a-directory"
  verify "DOMENT_CI_TUN=$TREE/a-directory"
  rc_is 1
  has "^::error::.*$TREE/a-directory"
}

t_A30() {
  local fn proc out
  case_ "proc_cmdline of an exited process"
  fn=$(sed -n '/^proc_cmdline() {/,/^}/p' "$REPO_ROOT/tests/build/repository-build-nativeaot.acceptance.sh")
  [[ -n $fn ]] || { note "no proc_cmdline function in the suite"; return; }
  proc=$OUTSIDE/a30
  mkdir -p "$proc"
  # shellcheck disable=SC1090
  source <(printf '%s\n' "$fn")
  sleep 0 &
  local gone=$!
  wait "$gone"
  out=$(proc_cmdline "$gone" 2> "$proc/stderr")
  eq "$out" "" "stdout"
  eq "$(<"$proc/stderr")" "" "stderr"
  [[ -n ${ACC_QUICK:-} ]] && return
  case_ "the suite's A19 case"
  ENVV=(DOMENT_ACC=1)
  [[ -n $CHECK_LOG && -f $CHECK_LOG ]] && ENVV+=("ACCEPT_CHECK_LOG=$CHECK_LOG")
  run "$REPO_ROOT" 2700 bash tests/build/repository-build-nativeaot.acceptance.sh '^A19$'
  has '^ok +A19'
  has '^1 passed, 0 failed$'
  hasnt '/cmdline'
}

# ---------------------------------------------------------------------------

declare -A DESC=(
  [A16]="gates 1 to 4 pass with the bench projects, linux, outside the portable and aot steps"
  [A23]="ci.sh verify names the missing package or TUN device"
  [A30]="the A19 command-line read prints nothing for an exited process"
)

RESULT_FAIL=0
RESULT_PASS=0
for fn in $(declare -F | awk '{print $3}' | grep -E '^t_A[0-9]+$' | sort -t A -k2 -n); do
  n=${fn#t_}
  [[ -z $FILTER || $n =~ $FILTER ]] || continue
  FAILS=()
  ENVV=(DOMENT_ACC=1)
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
