#!/bin/bash
# String-method swap A/B (#410), through the corpus harness (scripts/corpus-ab). Runs the
# three full-suite targets in sequence, never in parallel (a contention squeeze fabricates
# timeouts). Run while the operator was still gated behind --string-methods: on a build where
# it is default-on, run A already carries it and the harness has nothing to measure.
# Clones and commits: results/targets.txt. Evidence: docs/wayfinder/STRING-METHOD-SWAP.md.
set -u
H=$(cd "$(dirname "$0")/../../scripts/corpus-ab" && pwd)/run.sh
O=${1:-/tmp/e42}
mkdir -p "$O"
$H flag ~/repos/lunr-core "$O/lunr" --string-methods -- \
  --project LunrCore/LunrCore.csproj --tests-project LunrCoreTests/LunrCoreTests.csproj
$H flag ~/repos/shouldly "$O/shouldly" --string-methods -- \
  --project src/Shouldly/Shouldly.csproj --tests-project src/Shouldly.Tests/Shouldly.Tests.csproj
$H flag ~/repos/cake "$O/cake" --string-methods -- \
  --project src/Cake.Core/Cake.Core.csproj --tests-project src/Cake.Core.Tests/Cake.Core.Tests.csproj --tf net10.0
# Humanizer, the roadmap's first-named string target, does not build under mutato today:
# Humanizer.Analyzers' three Roslyn-variant projects fail with CS0518 in mutato's build of
# Humanizer.Tests (a plain `dotnet build` of the same project succeeds). Recorded in the
# evidence doc; re-add it here once that is fixed.
#   $H flag ~/repos/humanizer "$O/humanizer" --string-methods -- \
#     --project src/Humanizer/Humanizer.csproj --tests-project tests/Humanizer.Tests/Humanizer.Tests.csproj --tf net10.0
