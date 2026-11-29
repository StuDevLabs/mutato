#!/bin/bash
# Carve-out registry corpus check (#409), through the corpus harness (scripts/corpus-ab), in
# control-catalog mode: the registry removes default-on mutants rather than adding a gated
# category, so A is a build of the commit before it and B is this checkout. Every per-file
# count change must be attributable to a carved context; the removed survivors, listed by
# context, are the evidence in docs/wayfinder/CARVE-OUT-REGISTRY.md.
#
#   CONTROL_CLI="dotnet run --project <before>/src/Mutato.Cli -c Debug --no-build --" \
#     experiments/E43_CarveOutRegistry/run.sh [out-dir]
#
# <before> is a checkout of b8b3438 (git worktree add --detach <dir> b8b3438), built.
# Targets run in sequence, never in parallel (a contention squeeze fabricates timeouts).
# Clones and commits: results/targets.txt. Evidence: docs/wayfinder/CARVE-OUT-REGISTRY.md.
set -euo pipefail
: "${CONTROL_CLI:?set CONTROL_CLI to the CLI of the commit before the registry}"
HARNESS=$(cd "$(dirname "$0")/../../scripts/corpus-ab" && pwd)/run.sh
OUT=${1:-/tmp/e43}
mkdir -p "$OUT"

measure() {
  local name=$1 clone=$2; shift 2
  CLI=$CONTROL_CLI "$HARNESS" capture "$clone" "$OUT/$name.control" -- "$@"
  "$HARNESS" control "$clone" "$OUT/$name" "$OUT/$name.control" -- "$@"
}

# LunrCore: a Debug.Write in the index deserialiser (the Debug.Write* row).
measure lunr ~/repos/lunr-core \
  --project LunrCore/LunrCore.csproj --tests-project LunrCoreTests/LunrCoreTests.csproj
# Shouldly: Debug.Assert only, the F2 keep-list side — removals must survive the change.
measure shouldly ~/repos/shouldly \
  --project src/Shouldly/Shouldly.csproj --tests-project src/Shouldly.Tests/Shouldly.Tests.csproj
# FusionCache: ILogger-heavy (the logging row), in the #355 scope; its full suite does not
# hold still (docs/REALWORLD-FUSIONCACHE.md).
measure fusioncache ~/repos/fusioncache \
  --project src/ZiggyCreatures.FusionCache/ZiggyCreatures.FusionCache.csproj \
  --tests-project tests/ZiggyCreatures.FusionCache.Tests/ZiggyCreatures.FusionCache.Tests.csproj \
  --test-class FusionCacheTests.DependencyInjectionTests --host mtp
# OpenTelemetry.Api: Dispose patterns (the GC.SuppressFinalize row) and EventSource logging.
measure otel-api ~/repos/opentelemetry-dotnet \
  --project src/OpenTelemetry.Api/OpenTelemetry.Api.csproj \
  --tests-project test/OpenTelemetry.Api.Tests/OpenTelemetry.Api.Tests.csproj
