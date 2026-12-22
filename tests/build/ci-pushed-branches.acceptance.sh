#!/usr/bin/env bash
# Acceptance tests of the CI for pushed branches spec, named by its acceptance numbers.
# Usage: bash tests/build/ci-pushed-branches.acceptance.sh [<extended regex on the test name>]
set -uo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd -P)
FILTER=${1:-}

export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 UseSharedCompilation=false
export DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
# The CI job's own values must never reach a case: each case sets the inputs it relies on.
unset DOMENT_CI_SCOPE DOMENT_CHECK_TEST_MODULES DOMENT_CHECK_TIMING_TESTS ACCEPT_CHECK_LOG \
  DARKRAISE_FRAMEWORK_PATH DARKRAISE_FRAMEWORK_REPO FrameworkPinStrict DOMENT_GATE_NO_FETCH DOMENT_GATE_PIN_ON_MASTER \
  GITHUB_ACTIONS DOMENT_CI_PIN_ON_MASTER DOMENT_CI_ZLIB_INCLUDE DOMENT_CI_MIN_FREE_GB DOMENT_CI_FRAMEWORK RUNNER_TEMP \
  DOMENT_CI_TUN DOMENT_CHECK_TEST_MODULES RUNNER_ENVIRONMENT
export GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1 GIT_LFS_SKIP_SMUDGE=1
export GIT_AUTHOR_NAME=acceptance GIT_AUTHOR_EMAIL=acceptance@doment.invalid
export GIT_COMMITTER_NAME=acceptance GIT_COMMITTER_EMAIL=acceptance@doment.invalid

OUTSIDE=$(mktemp -d "${TMPDIR:-/tmp}/doment-ci-qa.XXXXXX")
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
count_is() {
  local n
  n=$(grep -Ec -- "$1" <<<"$OUT" || true)
  [[ $n -eq $2 ]] || note "expected $2 lines matching /$1/, got $n; output: $(tail_out)"
}

run() { # run <dir> <seconds> <command...>: sets OUT and RC; ENVV holds NAME=value pairs
  local dir=$1 secs=$2
  shift 2
  OUT=$(cd "$dir" && env "${ENVV[@]}" timeout -k 10 "$secs" "$@" 2>&1) && RC=0 || RC=$?
}
ENVV=(DOMENT_QA=1)

# stub_dotnet <dir> <log>: a `dotnet` in <dir> that appends its arguments to <log> and exits 0.
stub_dotnet() {
  mkdir -p "$1"
  printf '#!/usr/bin/env bash\nprintf "%%s\\n" "$*" >> %q\n' "$2" > "$1/dotnet"
  chmod +x "$1/dotnet"
}

t_A25() {
  local bin=$OUTSIDE/a25/bin log
  case_ "GITHUB_ACTIONS=true"
  log=$OUTSIDE/a25/ci.log
  stub_dotnet "$bin" "$log"
  : > "$log"
  ENVV=(DOMENT_QA=1 "PATH=$bin:$PATH" GITHUB_ACTIONS=true)
  run "$REPO_ROOT" 300 bash build/check.sh build
  OUT=$(<"$log")
  count_is 'build-server shutdown' 0
  case_ "GITHUB_ACTIONS unset"
  log=$OUTSIDE/a25/local.log
  stub_dotnet "$bin" "$log"
  : > "$log"
  ENVV=(DOMENT_QA=1 "PATH=$bin:$PATH")
  run "$REPO_ROOT" 300 bash build/check.sh build
  OUT=$(<"$log")
  count_is 'build-server shutdown' 1
}

eq() { [[ $1 == "$2" ]] || note "expected '$2', got '$1' ($3)"; }
line_is() { grep -Fxq -- "$1" <<<"$OUT" || note "no output line is '$1'; output: $(tail_out)"; }

CI_STUBS=(build/check.sh build/gate.sh tests/build/repository-build.acceptance.sh
  tests/build/repository-build-nativeaot.acceptance.sh tests/build/ci-pushed-branches.acceptance.sh
  tests/build/gates-declared.acceptance.sh tests/build/walking-skeleton.acceptance.sh
  tests/build/measurement-harness.acceptance.sh tests/build/media-transport.acceptance.sh tests/build/media-sources.acceptance.sh
  tests/build/run.sh tests/build/architecture-decisions.acceptance.sh)
CI_TOOLS=(clang jq file ps pgrep flock ip unshare nsenter setpriv ffmpeg ffprobe)

# ci_setup <name>: a stand-in tree $TREE holding a copy of build/ci.sh and stubs of the scripts it runs, a clean
# stand-in framework at $TREE/fw, a directory of the system tools ci.sh may call ($TREE/sys) and one of stub tools
# ($TREE/stub). A stub script prints its name and the gate variables it sees, and exits with the code in $TREE/rc/<name>.
ci_setup() {
  TREE=$OUTSIDE/$1
  mkdir -p "$TREE/build" "$TREE/tests/build" "$TREE/rc" "$TREE/sys" "$TREE/stub" "$TREE/zlib" "$TREE/temp" "$TREE/fw/src"
  cp "$REPO_ROOT/build/ci.sh" "$TREE/build/ci.sh"
  local s q t
  for s in "${CI_STUBS[@]}"; do
    printf -v q '%q' "$TREE/rc/${s##*/}"
    printf '%s\n' '#!/usr/bin/env bash' \
      "echo \"stub $s DOMENT_GATE_PIN_ON_MASTER=\${DOMENT_GATE_PIN_ON_MASTER-unset} DOMENT_GATE_NO_FETCH=\${DOMENT_GATE_NO_FETCH-unset}\"" \
      "rc=0; [[ -f $q ]] && rc=\$(<$q)" 'exit "$rc"' > "$TREE/$s"
  done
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
stub_rc() { echo "$2" > "$TREE/rc/$1"; } # stub_rc <script name> <exit code>
CI_ENV=()
ci() { # ci <args...>: runs the stand-in's build/ci.sh with only $TREE/sys and $TREE/stub on PATH, plus CI_ENV
  ENVV=(DOMENT_QA=1 "PATH=$TREE/sys:$TREE/stub" "DOMENT_CI_FRAMEWORK=$TREE/fw" "DOMENT_CI_ZLIB_INCLUDE=$TREE/zlib"
    DOMENT_CI_MIN_FREE_GB=0 "RUNNER_TEMP=$TREE/temp" "DOMENT_CI_TUN=$TREE/tun" "${CI_ENV[@]}")
  run "$TREE" 120 bash build/ci.sh "$@"
}

REPO_LIST=(repository-build.acceptance.sh repository-build-nativeaot.acceptance.sh ci-pushed-branches.acceptance.sh
  gates-declared.acceptance.sh walking-skeleton.acceptance.sh measurement-harness.acceptance.sh
  media-transport.acceptance.sh media-sources.acceptance.sh)
FIXTURE_LIST=(run.sh architecture-decisions.acceptance.sh)
ALL_LIST=("${REPO_LIST[@]:0:2}" "${FIXTURE_LIST[@]}" "${REPO_LIST[@]:2}")
suite_lines() { # suite_lines <name>...: the ci: suite lines for those scripts passing, in order
  local n
  for n in "$@"; do printf 'ci: suite tests/build/%s\nci: suite tests/build/%s exit=0\n' "$n" "$n"; done
}
a4_scope() { # a4_scope <scope or -> <mode>: runs the mode with DOMENT_CI_SCOPE unset (-) or set
  if [[ $1 == - ]]; then CI_ENV=(); else CI_ENV=("DOMENT_CI_SCOPE=$1"); fi
  ci "$2"
  CI_ENV=()
}
t_A4() {
  ci_setup a4
  local scope n want
  for scope in - quick full; do
    case_ "acceptance, scope $scope, second script fails"
    stub_rc repository-build-nativeaot.acceptance.sh 3
    a4_scope "$scope" acceptance
    stub_rc repository-build-nativeaot.acceptance.sh 0
    rc_is 1
    eq "$(head -n 1 <<<"$OUT")" "ci: scope=${scope/-/full}" "the first line"
    want=$(suite_lines "${ALL_LIST[@]}" | sed 's|\(nativeaot.acceptance.sh exit=\)0|\13|')
    eq "$(grep '^ci: suite ' <<<"$OUT")" "$want" "suite lines in order"
    count_is '^stub tests/build/' 10
    hasnt '^::notice::'
  done
  case_ "acceptance, every script passes"
  a4_scope - acceptance
  rc_is 0
  count_is ' exit=0$' 10
  for scope in - '' full; do
    case_ "acceptance-repo, scope '$scope'"
    a4_scope "$scope" acceptance-repo
    rc_is 0
    eq "$(head -n 1 <<<"$OUT")" "ci: scope=full" "the first line"
    eq "$(grep '^ci: suite ' <<<"$OUT")" "$(suite_lines "${REPO_LIST[@]}")" "suite lines in order"
    hasnt '^::notice::'
  done
  case_ "acceptance-repo, scope quick"
  a4_scope quick acceptance-repo
  rc_is 0
  eq "$(head -n 1 <<<"$OUT")" "ci: scope=quick" "the first line"
  eq "$(grep '^ci: suite ' <<<"$OUT")" "$(suite_lines "${REPO_LIST[@]:2}")" "suite lines in order"
  for n in "${REPO_LIST[@]:0:2}"; do line_is "::notice::ci: tests/build/$n skipped: DOMENT_CI_SCOPE=quick"; done
  count_is '^::notice::' 2
  case_ "acceptance-fixtures, scope quick"
  a4_scope quick acceptance-fixtures
  rc_is 0
  hasnt '^ci: suite '
  for n in "${FIXTURE_LIST[@]}"; do line_is "::notice::ci: tests/build/$n skipped: DOMENT_CI_SCOPE=quick"; done
  case_ "acceptance-fixtures, scope full, both scripts fail"
  stub_rc run.sh 3
  stub_rc architecture-decisions.acceptance.sh 4
  a4_scope full acceptance-fixtures
  stub_rc run.sh 0
  stub_rc architecture-decisions.acceptance.sh 0
  rc_is 1
  eq "$(grep '^ci: suite ' <<<"$OUT")" "$(suite_lines "${FIXTURE_LIST[@]}" |
    sed -e 's|\(run\.sh exit=\)0|\13|' -e 's|\(decisions\.acceptance\.sh exit=\)0|\14|')" "suite lines in order"
  case_ "acceptance-fixtures, scope full, under timeout"
  for n in "${FIXTURE_LIST[@]}"; do
    printf '%s\n' '#!/usr/bin/env bash' "echo \"stub $n parent=\$(tr '\\0' ' ' < /proc/\$PPID/cmdline)\"" \
      > "$TREE/tests/build/$n"
  done
  a4_scope full acceptance-fixtures
  rc_is 0
  eq "$(grep '^ci: suite ' <<<"$OUT")" "$(suite_lines "${FIXTURE_LIST[@]}")" "suite lines in order"
  for n in "${FIXTURE_LIST[@]}"; do has "^stub $n parent=timeout -k 30 2400 bash .*/tests/build/$n \$"; done
  case_ "acceptance is acceptance-repo and acceptance-fixtures together"
  a4_scope full acceptance
  want=$(grep '^ci: suite .*exit=' <<<"$OUT" | sort)
  a4_scope full acceptance-repo
  n=$(grep '^ci: suite .*exit=' <<<"$OUT")
  a4_scope full acceptance-fixtures
  eq "$(printf '%s\n%s\n' "$n" "$(grep '^ci: suite .*exit=' <<<"$OUT")" | sort)" "$want" "the two full lists together"
  case_ "DOMENT_CI_SCOPE=bogus"
  a4_scope bogus acceptance
  rc_is 2
  line_is "ci: DOMENT_CI_SCOPE must be full or quick, got 'bogus'"
  hasnt '^(stub|ci: suite)'
  case_ "ACCEPT_CHECK_LOG"
  printf '%s\n' '#!/usr/bin/env bash' 'l=${ACCEPT_CHECK_LOG-unset}' \
    'f=no d=no; [[ $l != unset && -e $l ]] && f=yes; [[ $l != unset && -d ${l%/*} ]] && d=yes' \
    'if [[ $l == unset ]]; then echo "log=unset"; else echo "log=$l file=$f dir=$d"; fi' \
    > "$TREE/tests/build/repository-build.acceptance.sh"
  for scope in acceptance:full acceptance-repo:full acceptance-repo:quick; do
    a4_scope "${scope#*:}" "${scope%%:*}"
    n=$(grep -m1 '^log=' <<<"$OUT")
    if [[ $scope == *quick ]]; then
      [[ -z $n ]] || note "$scope: ACCEPT_CHECK_LOG reached a suite: $n"
    else
      [[ $n =~ ^log=(.+)/check\.log\ file=no\ dir=yes$ ]] || { note "$scope: first suite saw '$n'"; continue; }
      [[ ! -d ${BASH_REMATCH[1]} ]] || note "$scope: ${BASH_REMATCH[1]} outlived ci.sh"
    fi
  done
  CI_ENV=(DOMENT_CI_SCOPE=quick ACCEPT_CHECK_LOG=/x/check.log)
  ci acceptance-repo
  CI_ENV=()
  hasnt '^log=/x'
}

t_A6() {
  ci_setup a6
  case_ "DOMENT_CI_PIN_ON_MASTER=1"
  CI_ENV=(DOMENT_CI_PIN_ON_MASTER=1)
  ci check
  CI_ENV=()
  rc_is 0
  line_is 'ci: gate DOMENT_GATE_PIN_ON_MASTER=1'
  line_is 'stub build/gate.sh DOMENT_GATE_PIN_ON_MASTER=1 DOMENT_GATE_NO_FETCH=1'
  line_is 'stub build/check.sh DOMENT_GATE_PIN_ON_MASTER=unset DOMENT_GATE_NO_FETCH=unset'
  case_ "DOMENT_CI_PIN_ON_MASTER unset"
  ci check
  rc_is 0
  line_is 'ci: gate DOMENT_GATE_PIN_ON_MASTER=0'
  line_is 'stub build/gate.sh DOMENT_GATE_PIN_ON_MASTER=0 DOMENT_GATE_NO_FETCH=1'
}

t_A26() {
  ci_setup a26
  local s
  # Dedicated stubs: the shared ones print only the gate variables, which t_A6 pins line by line.
  for s in build/check.sh tests/build/repository-build.acceptance.sh tests/build/run.sh \
    tests/build/architecture-decisions.acceptance.sh; do
    printf '%s\n' '#!/usr/bin/env bash' \
      'echo "modules=${DOMENT_CHECK_TEST_MODULES-unset} timing=${DOMENT_CHECK_TIMING_TESTS-unset}"' > "$TREE/$s"
  done
  ln -s "$(command -v nproc)" "$TREE/sys/nproc"
  case_ "ci.sh check"
  ci check
  rc_is 0
  line_is 'modules=1 timing=skip'
  case_ "ci.sh timing"
  ci timing
  rc_is 0
  line_is 'modules=1 timing=only'
  case_ "ci.sh acceptance"
  ci acceptance
  rc_is 0
  count_is '^modules=' 3
  count_is '^modules=1 timing=skip$' 3
  CI_ENV=(DOMENT_CI_SCOPE=full)
  for s in acceptance-repo:1 acceptance-fixtures:2; do
    case_ "ci.sh ${s%:*}"
    ci "${s%:*}"
    rc_is 0
    count_is '^modules=' "${s#*:}"
    count_is '^modules=1 timing=skip$' "${s#*:}"
  done
  CI_ENV=()
}
t_A27() {
  local f=$REPO_ROOT/.github/workflows/ci.yml step
  case_ "matrix"
  grep -Fxq '        suite: [check, acceptance-repo, acceptance-fixtures]' "$f" ||
    note "no matrix line 'suite: [check, acceptance-repo, acceptance-fixtures]'"
  case_ "run step and its scope"
  step=$(step_with "$f" 'run: bash build/ci\.sh \$\{\{ matrix\.suite \}\}$')
  [[ -n $step ]] || note "no step runs 'bash build/ci.sh \${{ matrix.suite }}'"
  grep -Fq -- "          DOMENT_CI_SCOPE: \${{ ((github.event_name == 'push' && github.ref == 'refs/heads/master') || github.event_name == 'pull_request' || github.event_name == 'workflow_dispatch') && 'full' || 'quick' }}" <<<"$step" \
    || note "the run step's env lacks the DOMENT_CI_SCOPE expression"
}

t_A9() {
  ci_setup a9
  case_ "clean framework, every tool present"
  ci verify
  rc_is 0
  line_is 'ci: verify ok'
  case_ "core.sshCommand left in the framework"
  git -C "$TREE/fw" config core.sshCommand 'ssh -i x'
  ci verify
  rc_is 1
  line_is '::error::the deploy key is still configured in the framework checkout (core.sshCommand)'
  hasnt '^ci: verify ok$'
  git -C "$TREE/fw" config --unset core.sshCommand
  case_ "private key under RUNNER_TEMP"
  mkdir -p "$TREE/temp/sub"
  printf -- '-----BEGIN OPENSSH PRIVATE KEY-----\nx\n' > "$TREE/temp/sub/key"
  ci verify
  rc_is 1
  line_is "::error::a private key is still present under RUNNER_TEMP: $TREE/temp/sub/key"
}

t_A11() {
  ci_setup a11
  local t pkg
  for t in "${CI_TOOLS[@]}" zlib.h; do
    case $t in
      ps | pgrep) pkg=procps ;;
      flock | unshare | nsenter | setpriv) pkg=util-linux ;;
      ip) pkg=iproute2 ;;
      ffmpeg | ffprobe) pkg=ffmpeg ;;
      zlib.h) pkg=zlib1g-dev ;;
      *) pkg=$t ;;
    esac
    case_ "$t missing"
    if [[ $t == zlib.h ]]; then rm "$TREE/zlib/zlib.h"; else mv "$TREE/stub/$t" "$TREE/$t.off"; fi
    ci verify
    rc_is 1
    line_is "::error::$pkg is missing on the runner; add it to ghr's managed packages on the runner host"
    count_is '^::error::' 1
    if [[ $t == zlib.h ]]; then : > "$TREE/zlib/zlib.h"; else mv "$TREE/$t.off" "$TREE/stub/$t"; fi
  done
  case_ "a tool missing on a GitHub-hosted runner"
  mv "$TREE/stub/ffmpeg" "$TREE/ffmpeg.off"
  CI_ENV=(RUNNER_ENVIRONMENT=github-hosted)
  ci verify
  CI_ENV=()
  mv "$TREE/ffmpeg.off" "$TREE/stub/ffmpeg"
  rc_is 1
  line_is "::error::ffmpeg is missing on the runner; add it to the GitHub-hosted step of .github/workflows/ci.yml"
  count_is '^::error::' 1
  case_ "TUN device cannot be opened"
  CI_ENV=(DOMENT_CI_TUN=/nonexistent/tun)
  ci verify
  CI_ENV=()
  rc_is 1
  has '^::error::.*/nonexistent/tun'
  count_is '^::error::' 1
}

t_A18() {
  ci_setup a18
  case_ "untracked file in the framework"
  echo x > "$TREE/fw/src/new.txt"
  ci verify
  rc_is 1
  line_is '::error::the framework checkout is not clean: src/new.txt'
  rm "$TREE/fw/src/new.txt"
  case_ "untracked file under obj only"
  mkdir -p "$TREE/fw/src/obj"
  echo x > "$TREE/fw/src/obj/x.txt"
  ci verify
  rc_is 0
  line_is 'ci: verify ok'
  case_ "too little free space"
  CI_ENV=(DOMENT_CI_MIN_FREE_GB=100000)
  ci verify
  CI_ENV=()
  rc_is 1
  has '^::error::workspace has [0-9]+ GB free at .*, needs 100000 GB$'
  case_ "LFS objects downloaded"
  mkdir -p "$TREE/fw/.git/lfs/objects/aa/bb"
  echo x > "$TREE/fw/.git/lfs/objects/aa/bb/x"
  ci verify
  rc_is 1
  line_is '::error::LFS objects were downloaded into the framework checkout'
  rm -rf "$TREE/fw/.git/lfs"
  case_ "framework checkout missing"
  CI_ENV=("DOMENT_CI_FRAMEWORK=$TREE/absent")
  ci verify
  CI_ENV=()
  rc_is 1
  line_is "::error::cannot read the framework checkout's status at $TREE/absent"
}

t_A19() {
  ci_setup a19
  case_ "check.sh fails"
  stub_rc check.sh 1
  ci check
  rc_is 1
  count_is '^stub build/gate.sh ' 1
  case_ "gate fails"
  stub_rc check.sh 0
  stub_rc gate.sh 1
  ci check
  rc_is 1
  case_ "both pass"
  stub_rc gate.sh 0
  ci check
  rc_is 0
}

records_tree() { # records_tree <name> <check.sh lines...>: $TREE with a stand-in build/check.sh that counts calls
  TREE=$OUTSIDE/$1
  mkdir -p "$TREE/build"
  printf '%s\n' '#!/usr/bin/env bash' "echo call >> $(printf %q "$TREE/calls")" "${@:2}" > "$TREE/build/check.sh"
}
t_A28() {
  records_tree a28 'sleep 300 > /dev/null 2>&1 &' 'echo "check: build ok"' 'echo "check: test ok"' \
    'echo "check: 2 steps run, 0 failed"' 'exit 0'
  local log=$OUTSIDE/a28-record/check.log out
  mkdir -p "${log%/*}"
  out=$(
    export ACCEPT_CHECK_LOG=$log
    # shellcheck source=lib/records.sh
    (source "$REPO_ROOT/tests/build/lib/records.sh" && full_check_record "$TREE")
    (source "$REPO_ROOT/tests/build/lib/records.sh" && full_check_record "$TREE")
  )
  OUT=$out
  case_ "one run, one made line"
  eq "$(wc -l < "$TREE/calls" 2> /dev/null)" 1 "check.sh calls"
  count_is "^records: made $log\$" 1
  case_ "the record"
  eq "$(tail -n 1 "$log" 2> /dev/null)" "exit=0" "the record's last line"
  OUT=$(source "$REPO_ROOT/tests/build/lib/records.sh" && record_ok "$log" && echo ok)
  line_is ok
  case_ "the left processes"
  OUT=$(cat "$log.left" 2> /dev/null)
  count_is 'sleep 300' 1
  local pid
  for pid in $(grep -oE '^[0-9]+' "$log.left" 2> /dev/null); do
    ! kill -0 "$pid" 2> /dev/null || note "left process $pid still runs"
  done
}
t_A29() {
  records_tree a29 'echo "check: build ok"' 'echo "check: test failed"' 'echo "    failed X.Y (1s)"' \
    'echo "check: 2 steps run, 1 failed"' 'exit 1'
  local log=$OUTSIDE/a29-record/check.log
  mkdir -p "${log%/*}"
  OUT=$(export ACCEPT_CHECK_LOG=$log && source "$REPO_ROOT/tests/build/lib/records.sh" && full_check_record "$TREE")
  case_ "the failed step is printed once"
  count_is '^check: test failed$' 1
  count_is '^    failed X\.Y \(1s\)$' 1
  case_ "record_ok"
  OUT=$(source "$REPO_ROOT/tests/build/lib/records.sh" && record_ok "$log" && echo ok)
  line_is "record $log: check.sh exited 1, first failed step: test"
  hasnt '^ok$'
}
t_A30() {
  local log=$OUTSIDE/a30/check.log
  mkdir -p "${log%/*}"
  echo exit=0 > "$log"
  case_ "record_left without .left"
  OUT=$(source "$REPO_ROOT/tests/build/lib/records.sh" && record_left "$log" && echo ok)
  line_is "record $log: no $log.left beside it"
  hasnt '^ok$'
}
t_A31() {
  case_ "records_path without ACCEPT_CHECK_LOG"
  OUT=$(unset ACCEPT_CHECK_LOG && RECORDS_DIR=$OUTSIDE/a31 && source "$REPO_ROOT/tests/build/lib/records.sh" && records_path)
  line_is "$OUTSIDE/a31/check.log"
}
t_A32() {
  ci_setup a32
  local s step
  ln -s "$(command -v nproc)" "$TREE/sys/nproc"
  printf '%s\n' '#!/usr/bin/env bash' \
    'echo "timing=${DOMENT_CHECK_TIMING_TESTS-unset} timeout=${DOMENT_CHECK_TIMEOUT-unset} args=$*"' \
    'exit "${STUB_RC:-0}"' > "$TREE/build/check.sh"
  case_ "ci.sh check"
  ci check
  line_is 'timing=skip timeout=unset args='
  case_ "ci.sh timing"
  ci timing
  rc_is 0
  eq "$(grep -E '^(ci: timing|timing=)' <<<"$OUT" | sed -E \
    -e 's/^ci: timing host=[^ ]+ nproc=[0-9]+ cpu\.max=.+ clocksource=[^ ]+ governor=[^ ]+$/HOST/' \
    -e 's/^ci: timing timer 1000 waits of 1 ms, overshoot p50 -?[0-9]+ us, p99 -?[0-9]+ us, max -?[0-9]+ us$/TIMER/' \
    -e 's/^ci: timing steal=[^ ]+ cpu\.pressure some=[^ ]+ full=[^ ]+$/AFTER/' | paste -sd' ')" \
    "HOST TIMER timing=only timeout=1020 args=test AFTER ci: timing tests exit=0" "the timing mode's lines in order"
  hasnt '^::warning::'
  case_ "ci.sh timing with failing timing tests"
  CI_ENV=(STUB_RC=1)
  ci timing
  CI_ENV=()
  rc_is 1
  line_is 'ci: timing tests exit=1'
  has '^::warning::timing-bound tests failed on [^ ]+; not gating \(bench register row 36\)$'
  case_ "the workflow's timing step"
  step=$(step_with "$REPO_ROOT/.github/workflows/ci.yml" '^ *- name: Timing-bound tests \(reported, not gating\)$')
  [[ -n $step ]] || { note "no step named 'Timing-bound tests (reported, not gating)'"; return; }
  for s in "if: \${{ !cancelled() && matrix.suite == 'check' && steps.verify.outcome == 'success' }}" 'continue-on-error: true' 'timeout-minutes: 20' \
    'run: bash build/ci.sh timing'; do
    grep -Fq -- "        $s" <<<"$step" || note "the timing step lacks '$s'"
  done
}
t_usage() {
  ci_setup usage
  local args
  for args in '' nope 'check extra'; do
    case_ "arguments '$args'"
    ENVV=(DOMENT_QA=1)
    # shellcheck disable=SC2086 # each row is a word list
    run "$TREE" 60 bash -c 'bash build/ci.sh "$@" 2>&1 > /dev/null' _ $args
    rc_is 2
    line_is 'usage: build/ci.sh verify|check|timing|acceptance|acceptance-repo|acceptance-fixtures'
  done
}

# Static checks of the workflow files: text matches, no YAML parser. A step starts at a line indented six spaces
# followed by `- `, as in .github/workflows/ci.yml.
WORKFLOWS=("$REPO_ROOT"/.github/workflows/*.yml)
C5_IF="github.event_name != 'pull_request' || github.event.pull_request.head.repo.full_name == github.repository"
C5_GROUP="ci-\${{ github.event_name }}-\${{ github.ref }}\${{ github.ref == 'refs/heads/master' && format('-{0}', github.run_id) || '' }}"
C5_MATRIX='        suite: [check, acceptance-repo, acceptance-fixtures]
        include:
          - suite: check
            runner: [self-hosted, doment-linux]
          - suite: acceptance-repo
            runner: ubuntu-24.04
          - suite: acceptance-fixtures
            runner: ubuntu-24.04'
C5_PIN="\${{ matrix.suite == 'check' && ((github.event_name == 'push' && github.ref == 'refs/heads/master') || (github.event_name == 'pull_request' && github.base_ref == 'master')) && '1' || '0' }}"

top_block() { # top_block <file> <key>: the lines under a top-level key, up to the next top-level line
  awk -v k="$2:" '$0 == k { f = 1; next } /^[^ #]/ { f = 0 } f && NF' "$1"
}
sub_block() { # sub_block <key>: from stdin, the lines under a two-space-indented key
  awk -v k="  $1:" '$0 == k { f = 1; next } /^  [^ ]/ { f = 0 } f && NF'
}
steps() { # steps <file>: every step's lines, each step ended by a line `%%`
  awk '/^      - / { if (n) print "%%"; n = 1 } /^[^ ]|^  [^ ]|^    [^ -]/ { if (n) print "%%"; n = 0 } n { print }
    END { if (n) print "%%" }' "$1"
}
step_with() { # step_with <file> <line regex>: the steps holding a line that matches, each ended by `%%`
  # The regex goes through ENVIRON: gawk applies escape processing to -v values, turning \$ and \{ into $ and {.
  steps "$1" | STEP_RE="$2" awk '$0 == "%%" { if (m) printf "%s%%%%\n", b; b = ""; m = 0; next } { b = b $0 "\n"; if ($0 ~ ENVIRON["STEP_RE"]) m = 1 }'
}
run_lines() { # run_lines: from stdin step text, the lines of every run: script
  awk 'match($0, /^ */) && $0 ~ /^ *(- )?run:/ { k = RLENGTH; r = $0; sub(/^ *(- )?run: */, "", r)
      if (r == "|" || r == ">") { inrun = 1 } else { inrun = 0; print r }; next }
    inrun && /^[ \t]*$/ { next }
    inrun && match($0, /^ */) && RLENGTH > k { print; next }
    { inrun = 0 }'
}
value_of() { sed -nE "s/^ *(- )?$1: //p" <<<"$2"; } # value_of <key> <text>: the values of that key

t_A7() {
  local f keys
  for f in "${WORKFLOWS[@]}"; do
    case_ "triggers of ${f##*/}"
    OUT=$(top_block "$f" on)
    keys=$(sed -nE 's/^  ([a-z_]+):.*/\1/p' <<<"$OUT" | sort | tr '\n' ' ')
    eq "$keys" "pull_request push workflow_dispatch " "on: keys"
    eq "$(sub_block push <<<"$OUT")" "    branches: ['**']" "push block"
    eq "$(sub_block pull_request <<<"$OUT")" "    branches: [master]" "pull_request block"
    case_ "job condition of ${f##*/}"
    eq "$(sed -nE 's/^    if: //p' "$f")" "$C5_IF" "job if"
  done
}

t_A8() {
  local f
  for f in "${WORKFLOWS[@]}"; do
    case_ "runners and actions of ${f##*/}"
    OUT=$(<"$f")
    eq "$(grep -E '^ *runs-on:' "$f")" "    runs-on: \${{ matrix.runner }}" "runs-on"
    eq "$(awk '/^      matrix:$/ { f = 1; next } /^ {0,6}[^ ]/ { f = 0 } f' "$f")" "$C5_MATRIX" "matrix"
    count_is '^ *(- )?uses: ' "$(grep -Ec '^ *(- )?uses: actions/[a-z-]+@[0-9a-f]{40} # v[0-9]' <<<"$OUT")"
    count_is '^ *(- )?uses: actions/checkout@' 2
    count_is '^ *(- )?uses: actions/setup-dotnet@' 1
    case_ "GitHub-hosted step of ${f##*/}"
    OUT=$(step_with "$f" 'apt-get .*install')
    count_is '^%%$' 1
    eq "$(value_of if "$OUT")" "runner.environment == 'github-hosted'" "the step's if"
    has 'apt-get .*install .*ffmpeg zlib1g-dev$'
    has '^ *sudo sysctl -w kernel\.apparmor_restrict_unprivileged_userns=0$'
  done
}

t_A9s() {
  local f
  for f in "${WORKFLOWS[@]}"; do
    case_ "deploy key of ${f##*/}"
    OUT=$(<"$f")
    count_is 'secrets\.DARKRAISE_FRAMEWORK_DEPLOY_KEY' 1
    OUT=$(step_with "$f" '^ *id: framework$')
    count_is '^%%$' 1
    count_is '^ *ssh-key: \$\{\{ secrets\.DARKRAISE_FRAMEWORK_DEPLOY_KEY \}\}$' 1
    count_is '^ *GIT_LFS_SKIP_SMUDGE: 1$' 1
    case_ "checkout steps of ${f##*/}"
    OUT=$(step_with "$f" 'uses: actions/checkout@')
    count_is '^%%$' 2
    count_is '^ *persist-credentials: false$' 2
    count_is '^ *lfs: false$' 2
    case_ "token permissions of ${f##*/}"
    eq "$(top_block "$f" permissions)" "  contents: read" "permissions block"
    OUT=$(<"$f")
    count_is '^ *permissions:' 1
  done
}

t_A6s() {
  local f
  for f in "${WORKFLOWS[@]}"; do
    case_ "DOMENT_CI_PIN_ON_MASTER in ${f##*/}"
    OUT=$(step_with "$f" 'run: bash build/ci\.sh \$\{\{ matrix\.suite \}\}$')
    count_is '^%%$' 1
    eq "$(value_of DOMENT_CI_PIN_ON_MASTER "$OUT")" "$C5_PIN" "DOMENT_CI_PIN_ON_MASTER"
  done
}

t_A12() {
  local f
  for f in "${WORKFLOWS[@]}"; do
    case_ "concurrency of ${f##*/}"
    OUT=$(top_block "$f" concurrency)
    eq "$(value_of group "$OUT")" "$C5_GROUP" "group"
    eq "$(value_of cancel-in-progress "$OUT")" "true" "cancel-in-progress"
  done
}

t_A16() {
  local f
  for f in "$REPO_ROOT"/tests/build/run.sh "$REPO_ROOT"/tests/build/*.acceptance.sh; do
    case_ "unset line of ${f##*/}"
    OUT=$(sed -n '/^unset /,/[^\\]$/p' "$f")
    has '(^|[[:space:]])DOMENT_GATE_PIN_ON_MASTER([[:space:]]|\\|$)'
    case ${f##*/} in repository-build.acceptance.sh | repository-build-nativeaot.acceptance.sh) continue ;; esac
    local n
    for n in DOMENT_CI_SCOPE DOMENT_CHECK_TEST_MODULES DOMENT_CHECK_TIMING_TESTS ACCEPT_CHECK_LOG; do
      has "(^|[[:space:]])$n([[:space:]]|\\\\|\$)"
    done
  done
}

t_A23() {
  local f before
  for f in "${WORKFLOWS[@]}"; do
    case_ "steps before the framework checkout in ${f##*/}"
    grep -Eq '^ *id: framework$' "$f" || note "no step with id framework"
    before=$(steps "$f" | awk '/^ *id: framework$/ { exit } { print }')
    # The pin step reads the pin file and names it in its own error annotation; neither runs a file from the tree.
    OUT=$(grep -v '^ *- name: ' <<<"$before" | sed -e 's/\$(<build\/darkraise-framework\.pin)//g' \
      -e 's/cat build\/darkraise-framework\.pin//g' -e 's/::error::build\/darkraise-framework\.pin does not hold//g')
    hasnt '(^|[^A-Za-z0-9_.-])(build|tools|tests|src)/|(^|[^A-Za-z0-9_.])\./'
    # A blocklist of paths misses `make` or `bash ci/x.sh`, so every command of these run: scripts must be a builtin.
    local cmds
    cmds=$(run_lines <<<"$before" | sed -e 's/\$(<build\/darkraise-framework\.pin)//g' \
      -e 's/::error::build\/darkraise-framework\.pin does not hold//g' -e 's#/dev/null##g')
    OUT=$cmds
    hasnt '/'
    hasnt '\$\(|`'
    OUT=$(awk '{ l = $0; gsub(/"[^"]*"/, "\"\"", l); n = split(l, p, /;|&&|\|\||\|/)
      for (i = 1; i <= n; i++) { c = p[i]; sub(/^[ \t]+/, "", c); while (sub(/^(if|then|else|!)( +|$)/, "", c)) {}
        if (c != "" && c !~ /^(echo|exit|fi|\[\[|command -v)( |$)/ && c !~ /^[A-Za-z_][A-Za-z0-9_]*=/) print c } }' <<<"$cmds")
    eq "$OUT" "" "commands that are not builtins"
    # A shell: key, BASH_ENV, ENV or a defaults: block can run a tree file without any run: command naming it.
    OUT=$(awk '/^ *id: framework$/ { exit } { print }' "$f")
    hasnt '^ *(- )?shell:'
    OUT=$(<"$f")
    hasnt '^ *(- )?(BASH_ENV|ENV):'
    hasnt '^ *defaults:'
    case_ "no build-server shutdown in ${f##*/}"
    OUT=$(<"$f")
    hasnt 'build-server +shutdown'
  done
}

# ---------------------------------------------------------------------------

declare -A DESC=(
  [A4]="acceptance modes run their scoped suite lists and fail on any"
  [A6]="check passes the pin switch to the gate only"
  [A9]="verify finds a leftover deploy key" [A11]="verify names a missing runner package"
  [A18]="verify checks framework cleanliness, free space and LFS" [A19]="check runs the gate after a failed check.sh"
  [A25]="check.sh skips the build-server shutdown on CI" [A26]="ci.sh exports DOMENT_CHECK_TEST_MODULES=1 and the skip in every mode"
  [A27]="three-entry matrix, run step and scope per event"
  [A28]="the record is made once and lists left processes" [A29]="a failed record fails its readers"
  [A30]="a record without .left fails" [A31]="records_path without ACCEPT_CHECK_LOG"
  [A32]="timing mode, the skip export and the timing step" [usage]="ci.sh usage errors"
  [A6s]="pin-on-master expression" [A7]="triggers and fork guard" [A8]="one runner per matrix entry, actions pinned to SHAs"
  [A9s]="secret used once, read-only token" [A12]="concurrency cancels older branch runs" [A16]="every tests/build runner unsets the pin switch" [A23]="no tree file runs before the key"
)

RESULT_FAIL=0
RESULT_PASS=0
for fn in $(declare -F | awk '{print $3}' | grep -E '^t_A[0-9]+s?$' | sort -t A -k2 -n) t_usage; do
  n=${fn#t_}
  [[ -z $FILTER || $n =~ $FILTER ]] || continue
  FAILS=()
  ENVV=(DOMENT_QA=1)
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
