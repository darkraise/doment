#!/usr/bin/env bash
# Builds the network test bench and runs it: bash tools/bench.sh <arguments>, from any directory.
# The build's output goes to standard error, so standard output is the bench's alone.
set -uo pipefail

ROOT=$(cd "$(dirname "$0")/.." && pwd -P)

if ! timeout 600 dotnet build "$ROOT/tools/Doment.Bench/Doment.Bench.csproj" -c Debug -nologo -v q >&2 2>&1; then
  echo "bench: the build of tools/Doment.Bench failed" >&2
  exit 1
fi
exec dotnet "$ROOT/tools/Doment.Bench/bin/Debug/net10.0/doment-bench.dll" "$@"
