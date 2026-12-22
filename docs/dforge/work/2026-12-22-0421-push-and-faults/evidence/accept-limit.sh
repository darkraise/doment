#!/usr/bin/env bash
# accept-limit.sh [tcp] [control]: the published agent at its open-file limit (default: both sockets).
# Leaves one connection unaccepted on each socket for 3 s, counts the agent's CPU ticks and log lines, raises the
# limit again and checks that each socket serves. AGENT=<path> uses a published doment-agent instead of publishing one.
set -uo pipefail

ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/../../../../.." && pwd -P)
HALVES=("$@")
[[ ${#HALVES[@]} -gt 0 ]] || HALVES=(tcp control)
for half in "${HALVES[@]}"; do
  [[ $half == tcp || $half == control ]] || { echo "usage: accept-limit.sh [tcp] [control]" >&2; exit 2; }
done

TMP=$(mktemp -d)
PIDS=()
cleanup() {
  [[ ${#PIDS[@]} -eq 0 ]] || kill "${PIDS[@]}" 2>/dev/null
  wait 2>/dev/null
  rm -rf "$TMP"
}
trap cleanup EXIT

if [[ -z ${AGENT:-} ]]; then
  export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 UseSharedCompilation=false
  timeout 600 dotnet publish "$ROOT/src/Doment.Agent" -c Release -r linux-x64 -o "$TMP/agent" -nologo -v q \
    > "$TMP/publish" 2>&1 || { tail -n 20 "$TMP/publish"; echo "FAIL publish"; exit 1; }
  AGENT=$TMP/agent/doment-agent
fi

mkdir -m 700 "$TMP/state"
"$AGENT" listen --port 0 --bind 127.0.0.1 --state-dir "$TMP/state" 2> "$TMP/log" &
AGENT_PID=$!
PIDS+=("$AGENT_PID")
for _ in {1..100}; do
  PORT=$(sed -n 's/^listening 127\.0\.0\.1:\([0-9]*\)$/\1/p' "$TMP/log")
  [[ -n $PORT ]] && break
  sleep 0.1
done
[[ -n $PORT ]] || { cat "$TMP/log"; echo "FAIL the agent does not listen"; exit 1; }

FAILED=0
check() { # check <name> <value> <low> <high>
  if (($2 >= $3 && $2 <= $4)); then echo "ok   $1: $2 ($3 to $4)"; else echo "FAIL $1: $2 ($3 to $4)"; FAILED=1; fi
}
ticks() { sed 's/.*) //' "/proc/$AGENT_PID/stat" | awk '{ print $12 + $13 }'; }
lines() { grep -c "^$1 accept failed " "$TMP/log"; }

sleep 1
IDLE=$(ticks)
sleep 3
IDLE=$(($(ticks) - IDLE))

# At the lowest free descriptor number no new file can be opened, whatever is open above it.
OLD=$(prlimit --pid "$AGENT_PID" --nofile --noheadings --output SOFT | tr -d ' ')
FREE=0
while [[ -e /proc/$AGENT_PID/fd/$FREE ]]; do FREE=$((FREE + 1)); done
prlimit --pid "$AGENT_PID" --nofile="$FREE:" || { echo "FAIL prlimit"; exit 1; }

# The length prefix 0 makes the agent close the connection once it has accepted it.
for half in "${HALVES[@]}"; do
  case $half in
    tcp) python3 -c 'import socket, sys
s = socket.create_connection(("127.0.0.1", int(sys.argv[1])))
s.sendall(b"\0\0")
print("closed" if s.recv(1) == b"" else "answered")' "$PORT" > "$TMP/tcp" 2>&1 & ;;
    control) python3 -c 'import socket, sys, time
s = socket.socket(socket.AF_UNIX)
s.connect(sys.argv[1])
time.sleep(600)' "$TMP/state/control.sock" & ;;
  esac
  PIDS+=("$!")
done

BUSY=$(ticks)
sleep 3
BUSY=$(($(ticks) - BUSY))
echo "     idle CPU ticks in 3 s: $IDLE"
check "CPU ticks in 3 s at the limit" "$BUSY" 0 59
for half in "${HALVES[@]}"; do check "$half accept lines" "$(lines "$half")" 1 4; done
grep 'accept failed' "$TMP/log" | sort | uniq -c | head -n 6
[[ -s $TMP/tcp ]] && { echo "FAIL the TCP connection was accepted at the limit"; FAILED=1; }

prlimit --pid "$AGENT_PID" --nofile="$OLD:"
sleep 1
for half in "${HALVES[@]}"; do
  case $half in
    tcp) grep -q '^closed$\|ConnectionResetError' "$TMP/tcp" && SERVED=1 || SERVED=0 ;;
    control) timeout 10 "$AGENT" devices --state-dir "$TMP/state" > "$TMP/devices" 2>&1 && SERVED=1 || SERVED=0 ;;
  esac
  check "$half serves again" "$SERVED" 1 1
done
exit $FAILED
