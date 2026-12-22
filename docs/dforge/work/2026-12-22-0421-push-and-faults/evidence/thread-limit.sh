#!/usr/bin/env bash
# thread-limit.sh: the published agent when the system refuses it a thread while a stream starts.
# Needs root and systemd, and BIN=<folder> with the published doment-agent/linux-x64 and doment/linux-x64.
# It gives the agent room for 0 to 3 more threads (ROOMS="0 1 2 3"): with little room the worker's thread fails, with
# one more the sender's, and then the stream runs. Each time the agent must live on, the client must hear of a failure,
# and the next stream must be served once the limit is raised. One of the rooms has to reach the sender's thread.
set -uo pipefail

BIN=${BIN:?set BIN to the folder of the published executables}
AGENT=$BIN/doment-agent/linux-x64/doment-agent
CLI=$BIN/doment/linux-x64/doment
TMP=$(mktemp -d)
UNIT=doment-thread-limit-$$
cleanup() {
  systemctl stop "$UNIT-*.scope" 2> /dev/null
  wait 2> /dev/null
  rm -rf "$TMP"
}
trap cleanup EXIT

FAILED=0
SENDER=0
ok() { echo "ok   room $ROOM: $*"; }
bad() { echo "FAIL room $ROOM: $*"; FAILED=1; }
stream() { timeout 20 "$CLI" connect "127.0.0.1:$PORT" --frames 30 --timeout 8 --report "$DIR/$1.json" --state-dir "$DIR/client" > "$DIR/$1" 2> "$DIR/$1.err"; }
# ended <reason>: what the capped stream's report gives as the host's end reason.
ended() { grep -Eq "\"workerEnd\": *\"$1\"" "$DIR/capped.json"; }
# wait_line <file> <pattern>: up to 10 s.
wait_line() {
  for _ in {1..100}; do
    grep -q "$2" "$1" 2> /dev/null && return
    sleep 0.1
  done
  return 1
}

for ROOM in ${ROOMS:-0 1 2 3}; do
  DIR=$TMP/$ROOM
  mkdir -m 700 "$DIR" "$DIR/agent" "$DIR/client"
  systemd-run --scope --quiet --unit="$UNIT-$ROOM" -p TasksMax=200 \
    "$AGENT" listen --port 0 --bind 127.0.0.1 --state-dir "$DIR/agent" 2> "$DIR/log" &
  wait_line "$DIR/log" '^listening ' || { cat "$DIR/log"; bad "the agent does not listen"; continue; }
  PORT=$(sed -n 's/^listening 127\.0\.0\.1:\([0-9]*\)$/\1/p' "$DIR/log")
  (echo y | timeout 30 "$AGENT" pair --timeout 20 --state-dir "$DIR/agent" > "$DIR/pair" 2>&1) &
  PAIRING=$!
  wait_line "$DIR/pair" 'waiting for a device'
  echo y | timeout 30 "$CLI" pair "127.0.0.1:$PORT" --name probe --state-dir "$DIR/client" > "$DIR/paired" 2>&1
  wait "$PAIRING" || { cat "$DIR/pair" "$DIR/paired"; bad "no pairing"; continue; }
  # A first stream, so that the threads the agent keeps are there before they are counted.
  stream first || bad "the first stream exited $?"
  sleep 1

  CG=/sys/fs/cgroup/system.slice/$UNIT-$ROOM.scope
  HAS=$(< "$CG/pids.current")
  LINES=$(wc -l < "$DIR/log")
  echo $((HAS + ROOM)) > "$CG/pids.max"
  stream capped
  RC=$?
  echo 200 > "$CG/pids.max" 2> /dev/null
  echo "     room $ROOM: $HAS threads; the client exited $RC: $(head -n 1 "$DIR/capped.err" | cut -c1-160)"
  tail -n "+$((LINES + 1))" "$DIR/log" | cut -c1-200 | sed 's/^/       /' | head -n 12
  if [[ -d $CG ]]; then ok "the agent lives"; else bad "the agent ended"; continue; fi
  NEW=$(tail -n "+$((LINES + 1))" "$DIR/log")
  if grep -q '^worker failed ' <<< "$NEW" && grep -q '^busy 3 ' <<< "$NEW"; then
    ok "the worker's thread was refused, and the client got StreamBusy 3"
  elif grep -q '^sender failed ' <<< "$NEW" && ended failed; then
    ok "the sender's thread was refused, and the client got the end reason failed"
    SENDER=1
  elif [[ $RC == 0 ]] && ended done; then
    ok "the stream is served"
  else
    bad "the client's summary: $(cut -c1-300 "$DIR/capped")"
  fi
  if stream next; then ok "the next stream is served"; else bad "the next stream exited $?: $(head -n 1 "$DIR/next.err")"; fi
done
[[ $SENDER == 1 ]] || { echo "FAIL no room reached the sender's thread"; FAILED=1; }
exit "$FAILED"
