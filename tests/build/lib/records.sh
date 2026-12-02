# One recorded full build/check.sh run, shared by the suites that read its output instead of calling check.sh on the
# real tree (spec docs/dforge/specs/2026-12-01-ci-acceptance-speed-design.md, section 3.5). Sourced, never executed.
# Readers find the record by its file, never by a shell variable: suite 1 runs each case in a subshell.

# 2880 s is 1.5 times the slowest probe job's build, portable, aot and test steps, 1895 s (run 46577589287, job
# check-3, bench register row 36), rounded up to a minute. The record itself took at most 1603 s in the three green
# full runs of 2026-12-02 (run 46857360177), so the limit is 1.8 times the measured record.
RECORDS_LIMIT=${RECORDS_LIMIT:-2880}

records_path() {
  if [[ -n ${ACCEPT_CHECK_LOG:-} ]]; then
    echo "$ACCEPT_CHECK_LOG"
  else
    echo "$RECORDS_DIR/check.log"
  fi
}

# records_marked <mark>: PIDs other than this shell whose environment holds DOMENT_RECORD_MARK=<mark>.
records_marked() {
  local e p
  for e in /proc/[0-9]*/environ; do
    p=${e#/proc/}
    p=${p%/environ}
    [[ $p == "$$" || $p == "$BASHPID" ]] && continue
    # The group's redirect also silences the failed open, which a 2>/dev/null after `< "$e"` does not.
    { tr '\0' '\n' < "$e"; } 2> /dev/null | grep -qx "DOMENT_RECORD_MARK=$1" && echo "$p"
  done
}

full_check_record() {
  local root=$1 path mark rc p cmd
  path=$(records_path)
  [[ -e $path ]] && return 0
  mark=$RANDOM$RANDOM$RANDOM
  # Straight to the file, never through $(...): a background child would hold a command substitution open.
  DOMENT_RECORD_MARK=$mark timeout -k 30 "$RECORDS_LIMIT" bash "$root/build/check.sh" > "$path" 2>&1 && rc=0 || rc=$?
  echo "exit=$rc" >> "$path"
  sleep 10
  : > "$path.left"
  for p in $(records_marked "$mark"); do
    cmd=$({ tr '\0' ' ' < "/proc/$p/cmdline"; } 2> /dev/null) || continue
    echo "$p ${cmd% }" >> "$path.left"
  done
  for p in $(cut -d' ' -f1 "$path.left"); do kill -TERM "$p" 2> /dev/null; done
  if [[ -s $path.left ]]; then
    sleep 5
    for p in $(cut -d' ' -f1 "$path.left"); do kill -KILL "$p" 2> /dev/null; done
  fi
  echo "records: made $path"
  if [[ $rc -ne 0 ]]; then
    awk '/^check: [a-z]+ failed$/ { f = 1; print; next } f && /^ / { print; next } { f = 0 }' "$path" | head -n 40
  fi
  return 0
}

record_ok() {
  local last step
  last=$(tail -n 1 "$1" 2> /dev/null)
  [[ $last == exit=0 ]] && return 0
  step=$(grep -m1 -oE '^check: [a-z]+ failed$' "$1" 2> /dev/null | cut -d' ' -f2)
  echo "record $1: check.sh exited ${last#exit=}, first failed step: ${step:-none}"
  return 1
}

record_left() {
  if [[ ! -e $1.left ]]; then
    echo "record $1: no $1.left beside it"
    return 1
  fi
  cat "$1.left"
}
