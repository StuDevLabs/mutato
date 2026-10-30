#!/bin/bash
# Pattern rows A/B (#416 --pattern-operators, #454 --pattern-constants), through the corpus
# harness (scripts/corpus-ab) in flag mode: run A instruments with both flags off, run B
# scores with both on. The two rows are told apart by category (Pattern, PatternConstant)
# and the shapes inside PatternConstant by symbol. Any lost mutant in a pre-existing
# category is a backstop revert and fails the check.
#
#   experiments/E47_PatternOperators/run.sh [out-dir] [target…]
#
# Tuning targets: h2m (the motivating Stryker-only survivors), shouldly, cake. Held out:
# lunr. Each clone is a private copy pinned in results/targets.txt (other sessions run on
# the shared ~/repos clones). Html2Markdown reads its fixtures through TestPath.
# CLI: the build of the commit under measurement, copied aside so a rebuild mid-run cannot
# change it (CLI="dotnet <dir>/Mutato.Cli.dll").
# Pass 1 (results/pass1) measured both rows gated from 81941f9 with the default FLAGS.
# The final pass (results/final) measured from 06612bc, where the pattern operators are
# default-on and only --pattern-constants is gated: FLAGS=--pattern-constants.
# Targets run in sequence, never in parallel (a contention squeeze fabricates timeouts).
# Evidence: docs/wayfinder/PATTERN-OPERATORS.md.
set -euo pipefail
HARNESS=$(cd "$(dirname "$0")/../../scripts/corpus-ab" && pwd)/run.sh
OUT=${1:-/tmp/e47}
shift || true
[ $# -gt 0 ] && TARGETS=("$@") || TARGETS=(h2m shouldly cake lunr)
mkdir -p "$OUT"

measure() {
  local name=$1 clone=$2; shift 2
  "$HARNESS" flag "$clone" "$OUT/$name" ${FLAGS:---pattern-operators --pattern-constants} -- -w 4 "$@" || true
}

for t in "${TARGETS[@]}"; do
  case $t in
    h2m) TestPath=~/oss/pat-h2m/test/Html2Markdown.Test/Files/ measure h2m ~/oss/pat-h2m \
      --project src/Html2Markdown/Html2Markdown.csproj --tests-project test/Html2Markdown.Test/Html2Markdown.Test.csproj \
      --tf net8.0 ;;
    shouldly) measure shouldly ~/oss/pat-shouldly \
      --project src/Shouldly/Shouldly.csproj --tests-project src/Shouldly.Tests/Shouldly.Tests.csproj ;;
    cake) measure cake ~/oss/pat-cake \
      --project src/Cake.Core/Cake.Core.csproj --tests-project src/Cake.Core.Tests/Cake.Core.Tests.csproj --tf net10.0 ;;
    lunr) measure lunr ~/oss/pat-lunr-core \
      --project LunrCore/LunrCore.csproj --tests-project LunrCoreTests/LunrCoreTests.csproj ;;
    *) echo "unknown target: $t" >&2; exit 2 ;;
  esac
done
