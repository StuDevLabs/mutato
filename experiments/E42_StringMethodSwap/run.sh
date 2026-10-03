#!/bin/bash
# String-method swap A/B (#410), through the corpus harness (scripts/corpus-ab), in
# control-catalog mode: the operator ships default-on with no flag, so A is a build of the
# commit before it and B is this checkout. The diff's only additions must be StringMethod
# rows; any lost mutant in another category is a revert.
#
#   CONTROL_CLI="dotnet run --project <before>/src/Mutato.Cli -c Debug --no-build --" \
#     experiments/E42_StringMethodSwap/run.sh [out-dir]
#
# <before> is a checkout of 27f321e (git worktree add --detach <dir> 27f321e), built.
# Targets run in sequence, never in parallel (a contention squeeze fabricates timeouts).
# Clones and commits: results/targets.txt. Evidence: docs/wayfinder/STRING-METHOD-SWAP.md.
set -euo pipefail
: "${CONTROL_CLI:?set CONTROL_CLI to the CLI of the commit before the operator}"
HARNESS=$(cd "$(dirname "$0")/../../scripts/corpus-ab" && pwd)/run.sh
OUT=${1:-/tmp/e42}
mkdir -p "$OUT"

measure() {
  local name=$1 clone=$2; shift 2
  CLI=$CONTROL_CLI "$HARNESS" capture "$clone" "$OUT/$name.control" -- "$@"
  "$HARNESS" control "$clone" "$OUT/$name" "$OUT/$name.control" -- "$@"
}

measure lunr ~/repos/lunr-core \
  --project LunrCore/LunrCore.csproj --tests-project LunrCoreTests/LunrCoreTests.csproj
measure shouldly ~/repos/shouldly \
  --project src/Shouldly/Shouldly.csproj --tests-project src/Shouldly.Tests/Shouldly.Tests.csproj
measure cake ~/repos/cake \
  --project src/Cake.Core/Cake.Core.csproj --tests-project src/Cake.Core.Tests/Cake.Core.Tests.csproj --tf net10.0
# Humanizer, the roadmap's first-named string target, does not build under mutato today:
# Humanizer.Analyzers' three Roslyn-variant projects fail with CS0518 in mutato's build of
# Humanizer.Tests (a plain `dotnet build` of the same project succeeds). Recorded in the
# evidence doc; re-add it here once that is fixed:
#   measure humanizer ~/repos/humanizer --project src/Humanizer/Humanizer.csproj \
#     --tests-project tests/Humanizer.Tests/Humanizer.Tests.csproj --tf net10.0
