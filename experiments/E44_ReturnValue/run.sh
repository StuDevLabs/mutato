#!/bin/bash
# Return-value family A/B (#412), through the corpus harness (scripts/corpus-ab) in flag
# mode: run A instruments with --return-value off (the per-file count control), run B
# scores with it on. Any lost mutant in a pre-existing category is a whole-file revert.
#
#   experiments/E44_ReturnValue/run.sh [out-dir]
#
# Build the CLI first (dotnet build src/Mutato.Cli -c Debug). Targets run in sequence,
# never in parallel (a contention squeeze fabricates timeouts). Clones and commits:
# results/targets.txt. Evidence: docs/wayfinder/RETURN-VALUE.md.
set -euo pipefail
HARNESS=$(cd "$(dirname "$0")/../../scripts/corpus-ab" && pwd)/run.sh
OUT=${1:-/tmp/e44}
mkdir -p "$OUT"

measure() {
  local name=$1 clone=$2; shift 2
  "$HARNESS" flag "$clone" "$OUT/$name" --return-value -- "$@"
}

measure lunr ~/repos/lunr-core \
  --project LunrCore/LunrCore.csproj --tests-project LunrCoreTests/LunrCoreTests.csproj
measure shouldly ~/repos/shouldly \
  --project src/Shouldly/Shouldly.csproj --tests-project src/Shouldly.Tests/Shouldly.Tests.csproj
measure cake ~/repos/cake \
  --project src/Cake.Core/Cake.Core.csproj --tests-project src/Cake.Core.Tests/Cake.Core.Tests.csproj --tf net10.0
measure otel-api ~/repos/opentelemetry-dotnet \
  --project src/OpenTelemetry.Api/OpenTelemetry.Api.csproj \
  --tests-project test/OpenTelemetry.Api.Tests/OpenTelemetry.Api.Tests.csproj
# Held out: added for the final pass, after the refusals tuned on the four above
# (pass 1: LunrCore, Shouldly; pass 2: Cake.Core, OpenTelemetry.Api). Nullable-disabled, so
# it exercises the oblivious null class the fluent-receiver refusal narrows.
measure minver ~/repos/minver \
  --project src/MinVer.Lib/MinVer.Lib.csproj --tests-project tests/Tests.Lib/Tests.Lib.csproj
