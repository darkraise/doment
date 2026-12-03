#!/usr/bin/env bash
# Acceptance tests of the gates declared spec, named by its acceptance numbers.
# Usage: bash tests/build/gates-declared.acceptance.sh [<extended regex on the test name>]
set -uo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd -P)
FILTER=${1:-}
GATES=$REPO_ROOT/docs/dforge/gates.md

# The CI job's own values must never reach a case.
unset DOMENT_CI_SCOPE DOMENT_CHECK_TEST_MODULES DOMENT_CHECK_TIMING_TESTS ACCEPT_CHECK_LOG \
  DOMENT_GATE_PIN_ON_MASTER DOMENT_GATE_NO_FETCH GITHUB_ACTIONS
export GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1

OUTSIDE=$(mktemp -d "${TMPDIR:-/tmp}/doment-gates-qa.XXXXXX") && [[ -n $OUTSIDE ]] || {
  echo "cannot create a temporary directory" >&2
  exit 1
}
trap 'rm -rf "$OUTSIDE"' EXIT
trap 'exit 143' TERM INT

OUT=
CASE=
FAILS=()

case_() { CASE=$1; }
note() { FAILS+=("[$CASE] $1"); }
tail_out() { tail -n 12 <<<"$OUT" | cut -c1-400; }
has() { grep -Eq -- "$1" <<<"$OUT" || note "no output line matches /$1/; output: $(tail_out)"; }
hasnt() { ! grep -Eq -- "$1" <<<"$OUT" || note "an output line matches /$1/: $(grep -E -- "$1" <<<"$OUT" | head -n 2 | cut -c1-300)"; }
count_is() {
  local n
  n=$(grep -Ec -- "$1" <<<"$OUT" || true)
  [[ $n -eq $2 ]] || note "expected $2 lines matching /$1/, got $n; output: $(tail_out)"
}
eq() { [[ $1 == "$2" ]] || note "expected '$2', got '$1' ($3)"; }
exists() { [[ -f $1 ]] || note "$1 does not exist"; }

# A stand-in `dotnet` first on PATH records any call, so t_A9 can prove the suite makes none.
mkdir -p "$OUTSIDE/bin"
printf '#!/usr/bin/env bash\nprintf "%%s\\n" "$*" >> %q\n' "$OUTSIDE/dotnet.log" > "$OUTSIDE/bin/dotnet"
chmod +x "$OUTSIDE/bin/dotnet"
export PATH=$OUTSIDE/bin:$PATH

# ---------------------------------------------------------------------------
# Reading a manifest in dforge:running-gates' format.

# unfenced <file>: the file's lines outside fenced code blocks.
unfenced() {
  awk '/^```/ { fence = !fence; next } !fence' "$1"
}

# [.] rather than \.: awk -v processes escapes, and GNU awk warns on \. where mawk is silent.
GATE_HEADING='^## [0-9]+[.] '

# gate_count <file>
gate_count() {
  unfenced "$1" | grep -Ec -- "$GATE_HEADING" || true
}

# field <file> <gate number> <Field>: the field's value in that gate, continuation lines joined by one space and a
# value that begins and ends with a backtick stripped of the two.
field() {
  local v
  v=$(unfenced "$1" | awk -v n="$2" -v f="$3" '
    /^## / { in_gate = ($0 ~ "^## " n "\\. "); taking = 0; next }
    !in_gate { next }
    taking && /^  [^ ]/ { sub(/^  /, ""); v = v " " $0; next }
    { taking = 0 }
    index($0, f ": ") == 1 && !done { v = substr($0, length(f) + 3); taking = 1; done = 1 }
    END { printf "%s", v }')
  [[ $v == \`*\` && ${#v} -ge 2 ]] && v=${v:1:${#v}-2}
  printf '%s' "$v"
}

# m7_measures <file>: the SM<k> measures the "Applies from M7" paragraph before the first gate names, one per line.
m7_measures() {
  unfenced "$1" | awk -v h="$GATE_HEADING" '
    $0 ~ h { exit }
    /^[[:space:]]*$/ { if (index(p, "**Applies from M7, not yet gates.**")) print p; p = ""; next }
    { p = p "\n" $0 }
    END { if (index(p, "**Applies from M7, not yet gates.**")) print p }' | grep -owE 'SM[0-9]+' | sort -u
}

# sh_paths <command>: the tokens of a command that end in .sh.
sh_paths() {
  local t
  for t in $1; do
    t=${t//\`/}
    [[ $t == *.sh ]] && printf '%s\n' "$t"
  done
}

# tracked_file <path>: the path, relative to the repository root, is a regular file that git tracks.
tracked_file() {
  [[ -f $REPO_ROOT/$1 ]] && git -C "$REPO_ROOT" ls-files --error-unmatch -- "$1" > /dev/null 2>&1
}

# manifest_findings <file>: one line per defect of the manifest; nothing for a clean one.
manifest_findings() {
  local file=$1 line h1=0 g=0 in_gate=0 i k p want words=
  local -a num=() cmds=() greens=() cmdv=() sms=()
  local -A seen
  mapfile -t sms < <(m7_measures "$file")
  while IFS= read -r line; do
    if [[ $line == '# '* ]]; then
      h1=$((h1 + 1))
      continue
    elif [[ $line == '##' || $line == '## '* ]]; then
      if [[ $line =~ ^##\ ([0-9]+)\.\  ]]; then
        g=$((g + 1)) in_gate=1
        num[g]=${BASH_REMATCH[1]} cmds[g]=0 greens[g]=0 cmdv[g]=
      else
        echo "findings: not a gate heading: $line"
        in_gate=0
        continue
      fi
    elif ((in_gate)); then
      if [[ $line == 'Command: '* || $line == 'Command:' ]]; then
        cmds[g]=$((cmds[g] + 1))
        ((cmds[g] == 1)) && cmdv[g]=${line#Command:}
      elif [[ $line == 'Green: '* || $line == 'Green:' ]]; then
        greens[g]=$((greens[g] + 1))
      fi
    fi
    ((in_gate)) || continue
    for k in "${sms[@]}"; do
      if [[ -z ${seen[$g.$k]:-} ]] && grep -qw -- "$k" <<<"$line"; then
        seen[$g.$k]=1
        words+="$g $k"$'\n'
      fi
    done
  done < <(unfenced "$file")
  ((h1 == 0)) && echo "findings: no H1"
  ((h1 > 1)) && echo "findings: more than one H1"
  local count=${#num[@]}
  if ((count > 0)); then
    want=$(seq -s ' ' 1 "$count")
    [[ ${num[*]} == "$want" ]] || echo "findings: gate numbers are ${num[*]}, not 1 to $count"
  fi
  for ((i = 1; i <= count; i++)); do
    ((cmds[i] == 1)) || echo "findings: gate ${num[i]}: ${cmds[i]} Command lines"
    ((greens[i] == 1)) || echo "findings: gate ${num[i]}: ${greens[i]} Green lines"
    while IFS= read -r p; do
      [[ -n $p ]] && ! tracked_file "$p" && echo "findings: gate ${num[i]}: $p is missing or not tracked"
    done < <(sh_paths "${cmdv[i]}")
    while read -r k p; do
      [[ $k == "$i" ]] && echo "findings: gate ${num[i]}: names $p, which the Applies from M7 paragraph still names"
    done <<<"${words:-}"
  done
}

# ---------------------------------------------------------------------------

HEADINGS=("" "## 1. Build" "## 2. Tests" "## 3. NativeAOT publish" "## 4. Exception register" "## 5. Build-system acceptance")
COMMANDS=("" "bash build/check.sh build portable" "DOMENT_CHECK_TIMING_TESTS=skip bash build/check.sh test" "bash build/check.sh aot" "bash build/gate.sh"
  "bash build/ci.sh acceptance")
GREENS=("" "check: 2 steps run, 0 failed" "check: 1 steps run, 0 failed" "check: 1 steps run, 0 failed"
  'a line `gate: <n> projects checked, <m> packages seen, 0 violations`'
  'a `ci: suite <path> exit=0` line for every `ci: suite <path>` line, and no `exit=` value other than 0')
GATE5_APPLIES='changes touching any file other than these two kinds: C# source (`*.cs`) under `src/` or under `tests/` outside `tests/build/`; Markdown (`*.md`) under `docs/` other than `docs/architecture.md`, `docs/third-party-exceptions.md` and `docs/dforge/gates.md`'

t_A1() {
  case_ "the manifest is clean"
  exists "$GATES"
  OUT=$(manifest_findings "$GATES" 2>&1)
  eq "$OUT" "" "manifest_findings output"
  local n
  n=$(gate_count "$GATES" 2>/dev/null)
  ((n >= 5)) || note "expected at least 5 gate headings, got ${n:-0}"
}

t_A2() {
  local i
  case_ "the manifest"
  exists "$GATES"
  OUT=$(unfenced "$GATES" 2>&1 | grep -E -- "$GATE_HEADING")
  for i in 1 2 3 4 5; do
    case_ "gate $i"
    eq "$(sed -n "${i}p" <<<"$OUT")" "${HEADINGS[i]}" "heading"
    eq "$(field "$GATES" "$i" Command 2>/dev/null)" "${COMMANDS[i]}" "Command"
    eq "$(field "$GATES" "$i" Green 2>/dev/null)" "${GREENS[i]}" "Green"
  done
}

t_A3() {
  local i
  case_ "the manifest"
  exists "$GATES"
  for i in 1 2 3 4; do
    case_ "gate $i Applies"
    eq "$(field "$GATES" "$i" Applies 2>/dev/null)" "always" "Applies"
  done
  case_ "gate 5 Applies"
  eq "$(field "$GATES" 5 Applies 2>/dev/null)" "$GATE5_APPLIES" "Applies"
}

t_A4() {
  local i p n
  case_ "every command's scripts are tracked files"
  exists "$GATES"
  n=$(unfenced "$GATES" 2>/dev/null | grep -c '^Command:')
  ((n >= 5)) || note "expected at least 5 Command lines, got ${n:-0}"
  for ((i = 1; i <= $(gate_count "$GATES" 2>/dev/null); i++)); do
    while IFS= read -r p; do
      [[ -n $p ]] && ! tracked_file "$p" && note "gate $i: $p is not a tracked file"
    done < <(sh_paths "$(field "$GATES" "$i" Command)")
  done
  case_ "no gate uses a field the spec rules out"
  OUT=$(unfenced "$GATES" 2>/dev/null)
  hasnt '^(Tier: *sweep|Repo:|Setup:|Teardown:)'
}

t_A5() {
  local s
  case_ "the prose before gate 1"
  exists "$GATES"
  OUT=$(unfenced "$GATES" 2>/dev/null | awk -v h="$GATE_HEADING" '$0 ~ h { exit } seen; /^# / { seen = 1 }')
  for s in '**Applies from M7, not yet gates.**' M7 docs/dforge/specs/2026-11-24-doment-design.md 'section 3' \
    'bash tools/framework.sh sync' 'dotnet tool restore'; do
    grep -Fq -- "$s" <<<"$OUT" || note "the prose does not contain '$s'"
  done
  for s in SM1 SM2 SM3 SM4; do
    grep -qw -- "$s" <<<"$OUT" || note "the prose does not name $s"
  done
}

t_A6() {
  local k n
  local -a sms
  case_ "no gate names a measure that applies from M7"
  exists "$GATES"
  mapfile -t sms < <(m7_measures "$GATES" 2>/dev/null)
  ((${#sms[@]} > 0)) || note "the Applies from M7 paragraph names no SM measure"
  n=$(gate_count "$GATES" 2>/dev/null)
  ((n >= 5)) || note "expected at least 5 gate headings after the M7 paragraph, got ${n:-0}"
  OUT=$(awk '/^## 1\. / { on = 1 } on' "$GATES" 2>/dev/null)
  for k in "${sms[@]}"; do
    ! grep -qw -- "$k" <<<"$OUT" || note "a gate line names $k: $(grep -w -- "$k" <<<"$OUT" | head -n 1)"
  done
}

t_A7() {
  local m=$OUTSIDE/a7.md
  # mutate <name> <command that changes the copy $m of $GATES>
  mutate() {
    case_ "$1"
    OUT=
    if ! cp "$GATES" "$m" 2>/dev/null; then
      note "no manifest to copy"
      return
    fi
    eval "$2"
    OUT=$(manifest_findings "$m")
  }
  mutate "gates renumbered" "sed -i -E 's/^## 5\\./## 6./; s/^## 4\\./## 5./; s/^## 3\\./## 4./' \"\$m\""
  eq "$OUT" "findings: gate numbers are 1 2 4 5 6, not 1 to 5" "findings"
  mutate "gate 2 without Green" "sed -i '/^## 2\\. /,/^## 3\\. /{/^Green:/d}' \"\$m\""
  eq "$OUT" "findings: gate 2: 0 Green lines" "findings"
  mutate "gate 4 runs a missing script" "sed -i 's#^Command: \`bash build/gate.sh\`\$#Command: \`bash build/nogate.sh\`#' \"\$m\""
  eq "$OUT" "findings: gate 4: build/nogate.sh is missing or not tracked" "findings"
  mutate "gate 3 names SM4" "sed -i '/^## 3\\. /,/^## 4\\. /{s/^Why: .*/& SM4/}' \"\$m\""
  eq "$OUT" "findings: gate 3: names SM4, which the Applies from M7 paragraph still names" "findings"
  mutate "a heading that is not a gate" "echo '## Notes' >> \"\$m\""
  eq "$OUT" "findings: not a gate heading: ## Notes" "findings"
  mutate "a heading that is not a gate, between gates" "sed -i 's/^## 3\\. /## Notes\\n&/' \"\$m\""
  eq "$OUT" "findings: not a gate heading: ## Notes" "findings"
  mutate "gate 3's title names SM4" "sed -i 's/^## 3\\. .*/& SM4/' \"\$m\""
  eq "$OUT" "findings: gate 3: names SM4, which the Applies from M7 paragraph still names" "findings"
  mutate "no H1" "sed -i '/^# /d' \"\$m\""
  eq "$OUT" "findings: no H1" "findings"
  mutate "a second H1" "echo '# More' >> \"\$m\""
  eq "$OUT" "findings: more than one H1" "findings"
  mutate "gate 1 with two Command lines" "sed -i '/^## 1\\. /a Command: \`bash build/check.sh build\`' \"\$m\""
  eq "$OUT" "findings: gate 1: 2 Command lines" "findings"
  mutate "a heading inside a fence" "printf '%s\\n' '\`\`\`' '## Notes' '\`\`\`' >> \"\$m\""
  eq "$OUT" "" "findings"
  mutate "the clean copy" ":"
  eq "$OUT" "" "findings"
}

t_A9() {
  case_ "no dotnet call, under 30 s"
  [[ ! -s $OUTSIDE/dotnet.log ]] || note "dotnet was called: $(head -n 3 "$OUTSIDE/dotnet.log")"
  ((SECONDS < 30)) || note "the suite took ${SECONDS}s"
}

# ---------------------------------------------------------------------------

declare -A DESC=(
  [A1]="the manifest exists and is clean" [A2]="gate headings, commands and green lines"
  [A3]="gate applies values" [A4]="tracked scripts and no ruled-out fields"
  [A5]="checkout preconditions and the M7 measures in the prose" [A6]="no gate names an M7 measure"
  [A7]="manifest_findings finds each defect" [A9]="no dotnet and under 30 s"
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
