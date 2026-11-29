#!/bin/bash
# Conditional forcing on C# A/B (#453), through the corpus harness (scripts/corpus-ab) in
# flag mode: run A instruments with --force-conditionals off, run B scores with it on. Any
# lost mutant in a pre-existing category is a backstop revert and fails the check.
#
#   experiments/E45_ForceConditionals/run.sh [out-dir] [target…]
#
# Targets default to h2m lunr shouldly (the tuning set: Html2Markdown is the ticket's
# motivating target) then cake, held out: nothing was tuned on it.
#
# Measured from the commit named in docs/wayfinder/FORCE-CONDITIONALS.md, with that
# commit's Debug CLI copied aside (CLI="dotnet <copy>/Mutato.Cli.dll") so a later build of
# the worktree cannot change a run in flight. Clones are private (CLONES=~/oss/fc453 by
# default) because the harness rewrites each clone's obj/mutato. Targets run in sequence,
# never in parallel (a contention squeeze fabricates timeouts). Pinned commits:
# targets.txt. Evidence: docs/wayfinder/FORCE-CONDITIONALS.md.
set -euo pipefail
HARNESS=$(cd "$(dirname "$0")/../../scripts/corpus-ab" && pwd)/run.sh
OUT=${1:-/tmp/e45}
shift || true
[ $# -gt 0 ] && TARGETS=("$@") || TARGETS=(h2m lunr shouldly cake)
C=${CLONES:-$HOME/oss/fc453}
W=${WORKERS:-4}
mkdir -p "$OUT"
FAILED=()

# A failed target (a run that errored, or a revert check that lost mutants) does not stop
# the others, but it fails the script once every target has run.
measure() {
  local name=$1 clone=$2; shift 2
  "$HARNESS" flag "$clone" "$OUT/$name" --force-conditionals -- "$@" -w "$W" || FAILED+=("$name")
}

for t in "${TARGETS[@]}"; do
  case $t in
    # The suite reads its fixture files through TestPath (the repo's CI sets it).
    h2m) TestPath="$C/h2m/test/Html2Markdown.Test/Files/" measure h2m "$C/h2m" \
      --project src/Html2Markdown/Html2Markdown.csproj \
      --tests-project test/Html2Markdown.Test/Html2Markdown.Test.csproj ;;
    lunr) measure lunr "$C/lunr" \
      --project LunrCore/LunrCore.csproj --tests-project LunrCoreTests/LunrCoreTests.csproj ;;
    shouldly) measure shouldly "$C/shouldly" \
      --project src/Shouldly/Shouldly.csproj --tests-project src/Shouldly.Tests/Shouldly.Tests.csproj ;;
    cake) measure cake "$C/cake" \
      --project src/Cake.Core/Cake.Core.csproj --tests-project src/Cake.Core.Tests/Cake.Core.Tests.csproj --tf net10.0 ;;
    *) echo "unknown target: $t" >&2; exit 2 ;;
  esac
done

if [ ${#FAILED[@]} -gt 0 ]; then
  echo "failed: ${FAILED[*]} (see each target's analysis.txt / B.log)" >&2
  exit 1
fi
