#!/bin/bash
# Return-value family, default-on (#412): the final check, through the corpus harness in
# control-catalog mode. The operator has no flag any more, so A is a build of main before
# it (6953181) and B is this checkout. The diff's only additions must be Return rows; any
# lost mutant in another category is a revert.
#
#   CONTROL_CLI="dotnet run --project <before>/src/Mutato.Cli -c Debug --no-build --" \
#     experiments/E44_ReturnValue/run-default-on.sh [out-dir]
#
# <before> is a checkout of 6953181 (git worktree add --detach <dir> 6953181), built.
# run.sh is the flag-mode script the gated passes used (pass 1-4, while --return-value
# existed). Targets run in sequence, never in parallel. Clones and commits:
# results/targets.txt. Evidence: docs/wayfinder/RETURN-VALUE.md.
set -euo pipefail
: "${CONTROL_CLI:?set CONTROL_CLI to the CLI of the commit before the operator}"
HARNESS=$(cd "$(dirname "$0")/../../scripts/corpus-ab" && pwd)/run.sh
OUT=${1:-/tmp/e44-on}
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
measure otel-api ~/repos/opentelemetry-dotnet \
  --project src/OpenTelemetry.Api/OpenTelemetry.Api.csproj \
  --tests-project test/OpenTelemetry.Api.Tests/OpenTelemetry.Api.Tests.csproj
measure minver ~/repos/minver \
  --project src/MinVer.Lib/MinVer.Lib.csproj --tests-project tests/Tests.Lib/Tests.Lib.csproj
