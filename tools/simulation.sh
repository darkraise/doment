#!/usr/bin/env bash
# Builds doment-agent and doment as simulation builds: bash tools/simulation.sh build, from any directory.
# The build's output goes to standard error; standard output is the one line naming the output directory.
set -uo pipefail

ROOT=$(cd "$(dirname "$0")/.." && pwd -P)

if [[ $# -ne 1 || $1 != build ]]; then
  echo "usage: tools/simulation.sh build" >&2
  exit 2
fi

OUT="$ROOT/artifacts/simulation/bin"
for project in src/Doment.Agent/Doment.Agent.csproj src/Doment.Cli/Doment.Cli.csproj; do
  if ! timeout 600 dotnet build "$ROOT/$project" -c Debug -p:DomentSimulation=true -o "$OUT" --disable-build-servers -nologo -v q >&2 2>&1; then
    echo "simulation: the build of $project failed" >&2
    exit 1
  fi
done
echo "$OUT"
