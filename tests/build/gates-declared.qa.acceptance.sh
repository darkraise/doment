#!/usr/bin/env bash
# Independent acceptance tests (A1 to A9 and A13) of the "Gates declared" spec, written from the spec text.
# Usage: bash tests/build/gates-declared.qa.acceptance.sh [<extended regex on the test name>]
# A7 borrows manifest_findings and its helpers from tests/build/gates-declared.acceptance.sh, the only surface that
# names them, and runs them on mutated copies of docs/dforge/gates.md. A13 runs the real NativeAOT suite case (about
# three minutes).
set -uo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd -P)
FILTER=${1:-}
GATES=$REPO_ROOT/docs/dforge/gates.md
PLAN_SUITE=$REPO_ROOT/tests/build/gates-declared.acceptance.sh

export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 UseSharedCompilation=false
export DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 GIT_LFS_SKIP_SMUDGE=1
unset DOMENT_CI_SCOPE DOMENT_CHECK_TEST_MODULES DOMENT_CHECK_TIMING_TESTS ACCEPT_CHECK_LOG \
  DARKRAISE_FRAMEWORK_PATH DARKRAISE_FRAMEWORK_REPO FrameworkPinStrict DOMENT_GATE_NO_FETCH DOMENT_GATE_PIN_ON_MASTER \
  DOMENT_CI_PIN_ON_MASTER DOMENT_CI_FRAMEWORK DOMENT_CI_ZLIB_INCLUDE DOMENT_CI_MIN_FREE_GB GITHUB_ACTIONS
export GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1

S=$(mktemp -d "${TMPDIR:-/tmp}/doment-gates-qa-acc.XXXXXX")
chmod 755 "$S"
trap 'rm -rf "$S"' EXIT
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
eq() { [[ $1 == "$2" ]] || note "expected '$2', got '$1' ($3)"; }

run() { # run <seconds> <command...>: sets OUT and RC
  local secs=$1
  shift
  OUT=$(timeout -k 10 "$secs" "$@" 2>&1) && RC=0 || RC=$?
}

# ---------------------------------------------------------------------------
# A reader of the manifest, written here from the spec's section 3: the lines outside fenced code blocks, the gate
# sections and their fields.

q_unfenced() { awk '/^```/ { f = !f; next } !f' "$1"; }

q_h1_count() { q_unfenced "$1" | grep -Ec '^# ' || true; }

q_h2_lines() { q_unfenced "$1" | grep -E '^##( |$)' || true; }

q_prose() { # the lines before the first "## " heading
  q_unfenced "$1" | awk '/^## / { exit } { print }'
}

q_gate_text() { # q_gate_text <file> <n>: heading and every line of gate <n>, to the next "## " heading
  q_unfenced "$1" | awk -v n="$2" '/^## / { on = ($0 ~ "^## " n "\\. "); } on'
}

q_field() { # q_field <file> <n> <Field>: the value, continuation lines (two leading spaces) joined by one space
  local v
  v=$(q_gate_text "$1" "$2" | awk -v f="$3" '
    NR == 1 { next }
    taking && /^  [^ ]/ { sub(/^  /, ""); v = v " " $0; next }
    { taking = 0 }
    index($0, f ": ") == 1 && !done { v = substr($0, length(f) + 3); taking = 1; done = 1 }
    END { printf "%s", v }')
  [[ $v == \`*\` && ${#v} -ge 2 ]] && v=${v:1:${#v}-2}
  printf '%s' "$v"
}

q_title() { q_gate_text "$1" "$2" | head -n 1 | sed -E 's/^## [0-9]+\. //'; }

q_count_lines() { # q_count_lines <file> <n> <regex>: lines of gate <n> matching the regex
  q_gate_text "$1" "$2" | grep -Ec -- "$3" || true
}

# ---------------------------------------------------------------------------
# Stand-in trees for build/ci.sh

mk_tree() { # mk_tree <dir>: a tree holding a copy of build/ci.sh
  mkdir -p "$1/build" "$1/tests/build"
  cp "$REPO_ROOT/build/ci.sh" "$1/build/ci.sh"
}

stand_in() { # stand_in <path> <exit code>: a script that logs its name and exits
  local path=$1 rc=$2
  cat > "$path" <<EOF
#!/usr/bin/env bash
echo "\$(basename "\$0") rc=$rc" >> "\$QA_LOG"
echo "stand-in \$(basename "\$0") ran"
exit $rc
EOF
}

# ---------------------------------------------------------------------------
# The cases

t_A1() {
  case_ "one H1"
  eq "$(q_h1_count "$GATES")" 1 "H1 headings of docs/dforge/gates.md"
  case_ "the ## headings are numbered gates 1..N, N >= 5"
  local n=0 line want=1
  while IFS= read -r line; do
    n=$((n + 1))
    if [[ $line =~ ^##\ ([0-9]+)\.\ .+ ]]; then
      [[ ${BASH_REMATCH[1]} -eq $want ]] || note "heading '$line' is numbered ${BASH_REMATCH[1]}, expected $want"
    else
      note "'$line' is not a numbered gate heading"
    fi
    want=$((want + 1))
  done < <(q_h2_lines "$GATES")
  [[ $n -ge 5 ]] || note "only $n gate headings, expected at least 5"
  case_ "one Command line and one Green line per gate"
  local i
  for ((i = 1; i <= n; i++)); do
    eq "$(q_count_lines "$GATES" "$i" '^Command:')" 1 "Command lines in gate $i"
    eq "$(q_count_lines "$GATES" "$i" '^Green:')" 1 "Green lines in gate $i"
  done
}

t_A2() {
  local titles=("" "Build" "Tests" "NativeAOT publish" "Exception register" "Build-system acceptance")
  local cmds=("" "bash build/check.sh build portable" "DOMENT_CHECK_TIMING_TESTS=skip bash build/check.sh test" "bash build/check.sh aot" "bash build/gate.sh"
    "bash build/ci.sh acceptance")
  local greens=("" "check: 2 steps run, 0 failed" "check: 1 steps run, 0 failed" "check: 1 steps run, 0 failed")
  local i g
  for i in 1 2 3 4 5; do
    case_ "gate $i title and command"
    eq "$(q_title "$GATES" "$i")" "${titles[i]}" "title of gate $i"
    eq "$(q_field "$GATES" "$i" Command)" "${cmds[i]}" "Command of gate $i"
  done
  for i in 1 2 3; do
    case_ "gate $i Green"
    eq "$(q_field "$GATES" "$i" Green)" "${greens[i]}" "Green of gate $i"
  done
  case_ "gate 4 Green names 0 violations"
  g=$(q_field "$GATES" 4 Green)
  [[ $g == *'0 violations'* ]] || note "Green of gate 4 is '$g', it does not name '0 violations'"
  case_ "gate 5 Green requires exit=0 on every ci: suite line"
  g=$(q_field "$GATES" 5 Green)
  [[ $g == *'ci: suite'* && $g == *'exit=0'* ]] || note "Green of gate 5 is '$g', it does not name 'ci: suite' and 'exit=0'"
  case_ "gates come in this order"
  eq "$(q_h2_lines "$GATES" | head -n 5 | sed -E 's/^## [0-9]+\. //' | paste -sd,)" "Build,Tests,NativeAOT publish,Exception register,Build-system acceptance" "first five titles"
}

t_A3() {
  local i
  for i in 1 2 3 4; do
    case_ "gate $i Applies"
    eq "$(q_field "$GATES" "$i" Applies)" "always" "Applies of gate $i"
  done
  case_ "gate 5 Applies"
  local want='changes touching any file other than these two kinds: C# source (`*.cs`) under `src/` or under `tests/` outside `tests/build/`; Markdown (`*.md`) under `docs/` other than `docs/architecture.md`, `docs/third-party-exceptions.md` and `docs/dforge/gates.md`'
  eq "$(q_field "$GATES" 5 Applies)" "$want" "Applies of gate 5"
}

t_A4() {
  local n i tok p found total=0
  n=$(q_h2_lines "$GATES" | wc -l)
  [[ $n -ge 5 ]] || note "only $n gates"
  for ((i = 1; i <= n; i++)); do
    case_ "gate $i command paths"
    found=0
    for tok in $(q_field "$GATES" "$i" Command); do
      p=${tok//\`/}
      [[ $p == *.sh ]] || continue
      found=$((found + 1))
      total=$((total + 1))
      [[ -f $REPO_ROOT/$p ]] || note "$p does not exist"
      git -C "$REPO_ROOT" ls-files --error-unmatch -- "$p" > /dev/null 2>&1 || note "$p is not tracked by git"
    done
    [[ $found -ge 1 ]] || note "the Command of gate $i names no .sh path"
    case_ "gate $i carries no sweep tier, Repo, Setup or Teardown"
    eq "$(q_count_lines "$GATES" "$i" '^(- )?(Tier:[[:space:]]*sweep|Repo|Setup|Teardown)([:[:space:]]|$)')" 0 "banned fields in gate $i"
  done
  case_ "the command paths"
  [[ $total -ge 5 ]] || note "only $total .sh paths in all"
}

t_A5() {
  case_ "the prose before gate 1"
  local prose
  prose=$(q_prose "$GATES" | tr '\n' ' ' | tr -s ' ')
  local m
  for m in SM1 SM2 SM3 SM4; do
    grep -qw -- "$m" <<<"$prose" || note "the prose does not name $m"
  done
  grep -Eqi 'apply from M7' <<<"$prose" || note "the prose does not say the measures apply from M7"
  grep -Fq "owner's Windows machines" <<<"$prose" || note "the prose does not name the owner's Windows machines"
  grep -Eq 'section 3 of `?docs/dforge/specs/2026-11-24-doment-design\.md' <<<"$prose" ||
    note "the prose does not point to section 3 of docs/dforge/specs/2026-11-24-doment-design.md"
  [[ -f $REPO_ROOT/docs/dforge/specs/2026-11-24-doment-design.md ]] || note "the product spec it points to does not exist"
  grep -Fq 'bash tools/framework.sh sync' <<<"$prose" || note "the prose does not name bash tools/framework.sh sync"
  grep -Fq 'dotnet tool restore' <<<"$prose" || note "the prose does not name dotnet tool restore"
  case_ "the sync and restore commands exist"
  [[ -f $REPO_ROOT/tools/framework.sh ]] || note "tools/framework.sh does not exist"
}

q_m7_measures() { # the SM<k> words of the paragraph that begins "**Applies from M7", one per line
  q_prose "$1" | awk '
    /^[[:space:]]*$/ { if (index(p, "Applies from M7")) print p; p = ""; next }
    { p = p "\n" $0 }
    END { if (index(p, "Applies from M7")) print p }' | grep -owE 'SM[0-9]+' | sort -u
}

t_A6() {
  local ms m n i count
  mapfile -t ms < <(q_m7_measures "$GATES")
  case_ "the Applies from M7 paragraph names measures"
  [[ ${#ms[@]} -ge 1 ]] || note "the paragraph names no measure, so the rule would pass vacuously"
  n=$(q_h2_lines "$GATES" | wc -l)
  case_ "no numbered gate names a measure of the paragraph"
  for ((i = 1; i <= n; i++)); do
    for m in "${ms[@]}"; do
      count=$(q_gate_text "$GATES" "$i" | grep -cw -- "$m" || true)
      [[ $count -eq 0 ]] || note "gate $i names $m ($count lines)"
    done
  done
}

# A mutated copy of the manifest: mutate <name> <awk or sed program>; the copy is $S/a7/<name>.md
A7_DIR=$S/a7
mutate() { # mutate <name> sed <args...>
  local name=$1
  shift
  mkdir -p "$A7_DIR"
  "$@" "$GATES" > "$A7_DIR/$name.md"
  cmp -s "$GATES" "$A7_DIR/$name.md" && note "mutation $name changed nothing"
}

t_A7() {
  case_ "borrowing manifest_findings from the plan's suite"
  local fn code=
  for fn in unfenced m7_measures sh_paths tracked_file manifest_findings; do
    code+=$(awk -v f="$fn" '$0 ~ "^" f "\\(\\) \\{" { on = 1 } on { print } on && /^}/ { exit }' "$PLAN_SUITE")$'\n'
  done
  local heading
  heading=$(grep -m1 '^GATE_HEADING=' "$PLAN_SUITE")
  [[ -n $code && -n $heading ]] || { note "cannot extract manifest_findings from $PLAN_SUITE"; return 0; }
  eval "$heading"
  eval "$code"
  declare -F manifest_findings > /dev/null || { note "manifest_findings is not defined after extraction"; return 0; }

  case_ "the real manifest has no finding"
  OUT=$(manifest_findings "$GATES" 2>&1)
  eq "$OUT" "" "findings on docs/dforge/gates.md"

  case_ "a copy with a harmless change has no finding"
  mkdir -p "$A7_DIR"
  { cat "$GATES"; printf '\n'; } > "$A7_DIR/harmless.md"
  OUT=$(manifest_findings "$A7_DIR/harmless.md" 2>&1)
  eq "$OUT" "" "findings on a copy with a trailing blank line"

  mutate gap sed 's/^## 5\. Build-system acceptance$/## 6. Build-system acceptance/'
  mutate no-green awk '/^## / { g = ($0 ~ /^## 2\. /) } g && /^Green:/ { next } { print }'
  mutate missing-script sed 's#^Command: `bash build/gate.sh`$#Command: `bash build/does-not-exist.sh`#'
  mutate sm4-title sed 's/^## 3\. NativeAOT publish$/## 3. NativeAOT publish SM4/'
  mutate no-number sed 's/^## 2\. Tests$/## Tests/'
  mutate sm4-field awk '/^## / { g = ($0 ~ /^## 3\. /) } g && /^Evidence: output$/ { print "Evidence: output, and SM4"; next } { print }'

  local name
  for name in gap no-green missing-script sm4-field sm4-title no-number; do
    case_ "a copy with $name"
    OUT=$(manifest_findings "$A7_DIR/$name.md" 2>&1)
    [[ -n $OUT ]] || note "no finding for the copy with $name"
  done
}

t_A8() {
  local t=$S/a8 combo a b c d rc want i names
  mk_tree "$t"
  export QA_LOG=$S/a8.log
  local order="repository-build.acceptance.sh,repository-build-nativeaot.acceptance.sh,run.sh,architecture-decisions.acceptance.sh,ci-pushed-branches.acceptance.sh,gates-declared.acceptance.sh,walking-skeleton.acceptance.sh,measurement-harness.acceptance.sh"
  stand_in "$t/tests/build/run.sh" 0
  stand_in "$t/tests/build/architecture-decisions.acceptance.sh" 0
  stand_in "$t/tests/build/walking-skeleton.acceptance.sh" 0
  stand_in "$t/tests/build/measurement-harness.acceptance.sh" 0
  local suites=(tests/build/repository-build.acceptance.sh tests/build/repository-build-nativeaot.acceptance.sh
    tests/build/run.sh tests/build/architecture-decisions.acceptance.sh tests/build/ci-pushed-branches.acceptance.sh tests/build/gates-declared.acceptance.sh
    tests/build/walking-skeleton.acceptance.sh tests/build/measurement-harness.acceptance.sh)
  for combo in "0 0 0 0" "3 0 0 0" "0 4 0 0" "0 0 5 0" "0 0 0 6" "3 4 0 0" "0 0 5 6" "3 0 0 6" "3 4 5 6" "0 4 5 0" "3 0 5 0" "0 4 0 6" "3 4 5 0" "3 4 0 6" "3 0 5 6" "0 4 5 6"; do
    read -r a b c d <<<"$combo"
    case_ "suites exit $a $b $c $d"
    : > "$QA_LOG"
    stand_in "$t/tests/build/repository-build.acceptance.sh" "$a"
    stand_in "$t/tests/build/repository-build-nativeaot.acceptance.sh" "$b"
    stand_in "$t/tests/build/ci-pushed-branches.acceptance.sh" "$c"
    stand_in "$t/tests/build/gates-declared.acceptance.sh" "$d"
    OUT=$(cd / && timeout -k 10 60 bash "$t/build/ci.sh" acceptance 2>&1) && RC=0 || RC=$?
    if [[ $a == 0 && $b == 0 && $c == 0 && $d == 0 ]]; then want=0; else want=nonzero; fi
    if [[ $want == 0 ]]; then rc_is 0; else [[ $RC -ne 0 ]] || note "exit 0 although a suite failed; output: $(tail_out)"; fi
    names=$(cut -d' ' -f1 "$QA_LOG" | paste -sd,)
    eq "$names" "$order" "suites run, in order, each once"
    i=0
    for rc in "$a" "$b" 0 0 "$c" "$d" 0 0; do
      has "^ci: suite ${suites[i]}\$"
      has "^ci: suite ${suites[i]} exit=$rc\$"
      i=$((i + 1))
    done
  done
}

t_A9() {
  case_ "the plan's suite runs in under 30 seconds with no dotnet call"
  local bin=$S/a9bin log=$S/a9dotnet.log start elapsed
  mkdir -p "$bin"
  printf '#!/usr/bin/env bash\necho "exe $*" >> %q\n' "$log" > "$bin/dotnet"
  chmod +x "$bin/dotnet"
  : > "$log"
  # An exported function wins over any PATH entry, so a call from bash code in the suite reaches it even though the
  # suite puts its own stand-in first on PATH.
  eval "dotnet() { echo \"fn \$*\" >> $(printf '%q' "$log"); }"
  export -f dotnet
  start=$SECONDS
  OUT=$(cd "$REPO_ROOT" && env PATH="$bin:$PATH" timeout -k 10 120 bash tests/build/gates-declared.acceptance.sh 2>&1) && RC=0 || RC=$?
  elapsed=$((SECONDS - start))
  unset -f dotnet
  [[ $RC -ne 124 && $RC -ne 137 ]] || note "the suite was killed by the timeout"
  has '^[0-9]+ passed, [0-9]+ failed$'
  [[ $elapsed -lt 30 ]] || note "the suite took $elapsed s, expected under 30"
  eq "$(wc -l < "$log")" 0 "dotnet calls: $(head -n 3 "$log" | paste -sd';')"
  eq "$(grep -c '^FAIL' <<<"$OUT" || true)" 0 "failing cases of the plan's suite: $(grep '^FAIL' <<<"$OUT" | paste -sd';')"
}

t_A13() {
  case_ "A19 of the NativeAOT suite"
  run 1500 bash -c 'cd "$1" && exec bash tests/build/repository-build-nativeaot.acceptance.sh "^A19\$"' _ "$REPO_ROOT"
  rc_is 0
  has '^ok +A19: '
  has '^1 passed, 0 failed$'
  hasnt '/environ: Permission denied'
  case_ "qa_procs as an unprivileged user over the real /proc"
  local fnfile=$S/qa_procs.sh
  awk '/^qa_procs\(\) \{/ { on = 1 } on { print } on && /^}/ { exit }' "$REPO_ROOT/tests/build/repository-build-nativeaot.acceptance.sh" > "$fnfile"
  chmod 644 "$fnfile"
  [[ -s $fnfile ]] || { note "cannot extract qa_procs"; return 0; }
  command -v setpriv > /dev/null || { note "setpriv is missing, cannot run unprivileged"; return 0; }
  OUT=$(setpriv --reuid=65534 --regid=65534 --clear-groups bash -c 'cat /proc/1/environ' 2>&1) && { note "setup: /proc/1/environ is readable by uid 65534"; return 0; }
  OUT=$(setpriv --reuid=65534 --regid=65534 --clear-groups bash -c 'source "$1"; qa_procs no-such-marker-zz' _ "$fnfile" 2>&1) && RC=0 || RC=$?
  eq "$OUT" "" "output of qa_procs run as uid 65534 (stdout and stderr)"
}

# ---------------------------------------------------------------------------

declare -A DESC=(
  [A1]="one H1, gate headings numbered 1..N (N >= 5), one Command and one Green line each"
  [A2]="the first five gates: titles, commands and Green values"
  [A3]="Applies: always for gates 1 to 4, section 3's text for gate 5"
  [A4]="every .sh path of a Command exists and is tracked; no sweep, Repo, Setup or Teardown"
  [A5]="the prose names SM1 to SM4, M7, the spec section and the checkout preconditions"
  [A6]="no numbered gate names a measure of the Applies from M7 paragraph"
  [A7]="manifest_findings reports each mutated copy"
  [A8]="ci.sh acceptance runs the four suites in order, each, and fails when any failed"
  [A9]="the suite runs in under 30 s and calls dotnet zero times"
  [A13]="A19 of the NativeAOT suite passes and prints no environ Permission denied line"
)

PASS=0
FAIL=0
for fn in $(declare -F | awk '{print $3}' | grep -E '^t_A[0-9]+$' | sort -t A -k2 -n); do
  n=${fn#t_}
  [[ -z $FILTER || $n =~ $FILTER ]] || continue
  FAILS=()
  CASE=
  "$fn"
  if [[ ${#FAILS[@]} -gt 0 ]]; then
    echo "FAIL $n: ${DESC[$n]}"
    printf '       %s\n' "${FAILS[@]}"
    FAIL=$((FAIL + 1))
  else
    echo "ok   $n: ${DESC[$n]}"
    PASS=$((PASS + 1))
  fi
done
echo "$PASS passed, $FAIL failed"
[[ $FAIL -eq 0 ]]
