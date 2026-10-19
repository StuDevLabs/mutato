#!/bin/bash
# Return-value family A/B (#412), through the corpus harness (scripts/corpus-ab) in flag
# mode: run A instruments with --return-values off, run B scores with it on. Any lost
# mutant in a pre-existing category is a backstop revert and fails the check.
#
#   experiments/E44_ReturnValues/run.sh [out-dir] [target…]
#
# Targets default to the three tuning targets (lunr shouldly cake). otel-api was meant
# as the held-out one, and its first run surfaced a compile hazard (the CS1040 fix in
# GuardRewriter), so fusioncache is the held-out target for the final commit.
#
# The evidence was measured from cc6ec5a, the last commit with --return-values. The
# operator ships default-on after it with no flag, so re-run from a checkout of cc6ec5a
# (git worktree add --detach <dir> cc6ec5a; dotnet build src/Mutato.Cli -c Debug there).
# Pass-2 analyses (before the out-parameter refusal) are in results/pass2.
# Targets run in sequence, never in parallel (a contention squeeze fabricates timeouts).
# Clones and commits: results/targets.txt. Evidence: docs/wayfinder/RETURN-VALUES.md.
set -euo pipefail
HARNESS=$(cd "$(dirname "$0")/../../scripts/corpus-ab" && pwd)/run.sh
OUT=${1:-/tmp/e44}
shift || true
[ $# -gt 0 ] && TARGETS=("$@") || TARGETS=(lunr shouldly cake)
mkdir -p "$OUT"

measure() {
  local name=$1 clone=$2; shift 2
  "$HARNESS" flag "$clone" "$OUT/$name" --return-values -- "$@"
}

for t in "${TARGETS[@]}"; do
  case $t in
    lunr) measure lunr ~/repos/lunr-core \
      --project LunrCore/LunrCore.csproj --tests-project LunrCoreTests/LunrCoreTests.csproj ;;
    shouldly) measure shouldly ~/repos/shouldly \
      --project src/Shouldly/Shouldly.csproj --tests-project src/Shouldly.Tests/Shouldly.Tests.csproj ;;
    cake) measure cake ~/repos/cake \
      --project src/Cake.Core/Cake.Core.csproj --tests-project src/Cake.Core.Tests/Cake.Core.Tests.csproj --tf net10.0 ;;
    otel-api) measure otel-api ~/repos/opentelemetry-dotnet \
      --project src/OpenTelemetry.Api/OpenTelemetry.Api.csproj \
      --tests-project test/OpenTelemetry.Api.Tests/OpenTelemetry.Api.Tests.csproj ;;
    # FusionCache's full suite does not hold still; E41's scope (DependencyInjectionTests).
    fusioncache) measure fusioncache ~/repos/fusioncache \
      --project src/ZiggyCreatures.FusionCache/ZiggyCreatures.FusionCache.csproj \
      --tests-project tests/ZiggyCreatures.FusionCache.Tests/ZiggyCreatures.FusionCache.Tests.csproj \
      --test-class FusionCacheTests.DependencyInjectionTests --host mtp ;;
    *) echo "unknown target: $t" >&2; exit 2 ;;
  esac
done
