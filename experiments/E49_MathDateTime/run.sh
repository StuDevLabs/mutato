#!/bin/bash
# Math pairs (#419 --math-methods) and DateTime/TimeSpan unit swaps (#420 --date-time-units)
# A/B, through the corpus harness (scripts/corpus-ab) in flag mode: run A instruments with
# both flags off, run B scores with both on. The two rows are told apart by category (Math,
# DateTime). Any lost mutant in a pre-existing category is a backstop revert and fails the
# check.
#
#   experiments/E49_MathDateTime/run.sh [out-dir] [target…]
#
# Tuning targets: justsaying (DateTime-dense: queue/visibility timeouts, retry back-off;
# JustSaying.UnitTests), shouldly (Math-dense: the difference highlighters, Tolerance), cake
# (Cake.Core). Held out: lunr (LunrCore). GloSharp.Core was the first held-out choice, but
# its baseline is not green under mutato: two tests resolve fixtures relative to
# bin/<config>/<tfm>, which mutato's bin/mutato/ layout moves.
# OpenTelemetry (Math-dense in Metrics) was tried to widen the Math sample and dropped: its
# global.json pins an 11.0.100-rc.3 SDK this box does not have. Humanizer, the densest DateTime target,
# was dropped: mutato's build of Humanizer.Tests fails in Humanizer.Analyzers (CS0012), the
# engine bug docs/wayfinder/STRING-METHOD-SWAP.md recorded, twice at 55e4dda1.
# JustSaying's ChannelsTests timing assertion failed one baseline in two; rerun if it does. Each clone is a private copy pinned in results/targets.txt (other
# sessions run on the shared ~/repos clones).
# CLI: the build of the commit under measurement, copied aside so a rebuild mid-run cannot
# change it (CLI="dotnet <dir>/Mutato.Cli.dll").
# Targets run in sequence, never in parallel (a contention squeeze fabricates timeouts).
# Evidence: docs/wayfinder/MATH-DATETIME-SWAPS.md.
set -uo pipefail
HARNESS=$(cd "$(dirname "$0")/../../scripts/corpus-ab" && pwd)/run.sh
OUT=${1:-/tmp/e49}
shift || true
[ $# -gt 0 ] && TARGETS=("$@") || TARGETS=(justsaying shouldly cake lunr)
CORPUS=${CORPUS:-/tmp/mathdt-corpus}
mkdir -p "$OUT"
failed=()

measure() {
  local name=$1 clone=$2; shift 2
  "$HARNESS" flag "$clone" "$OUT/$name" ${FLAGS:---math-methods --date-time-units} -- -w 4 "$@" || failed+=("$name")
}

for t in "${TARGETS[@]}"; do
  case $t in
    justsaying) measure justsaying "$CORPUS/justsaying" \
      --project src/JustSaying/JustSaying.csproj --tests-project tests/JustSaying.UnitTests/JustSaying.UnitTests.csproj ;;
    shouldly) measure shouldly "$CORPUS/shouldly" \
      --project src/Shouldly/Shouldly.csproj --tests-project src/Shouldly.Tests/Shouldly.Tests.csproj ;;
    cake) measure cake "$CORPUS/cake" \
      --project src/Cake.Core/Cake.Core.csproj --tests-project src/Cake.Core.Tests/Cake.Core.Tests.csproj --tf net10.0 ;;
    lunr) measure lunr "$CORPUS/lunr-core" \
      --project LunrCore/LunrCore.csproj --tests-project LunrCoreTests/LunrCoreTests.csproj ;;
    glosharp) measure glosharp "$CORPUS/glosharp" \
      --project src/GloSharp.Core/GloSharp.Core.csproj --tests-project tests/GloSharp.Tests/GloSharp.Tests.csproj ;;
    *) echo "unknown target: $t" >&2; exit 2 ;;
  esac
done

if [ ${#failed[@]} -gt 0 ]; then
  echo "harness failed for: ${failed[*]}" >&2
  exit 1
fi
