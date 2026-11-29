#!/bin/bash
# Extended Linq siblings (#414, --linq-siblings, category Linq) and Linq unwrap (#415,
# --linq-unwrap, category LinqUnwrap) A/B, through the corpus harness (scripts/corpus-ab) in
# flag mode: run A instruments with both flags off, run B scores with both on. The rows are
# told apart by category (LinqUnwrap) and, inside Linq, by symbol: every new mutant in Linq
# is an extended sibling, because the shipped Linq table does not move with the gate. Any
# lost mutant in a pre-existing category is a backstop revert and fails the check.
#
#   experiments/E48_LinqRows/run.sh [out-dir] [target…]
#
# Tuning targets: shouldly, cake, h2m. Held out: lunr (not read while writing the refusals).
# OpenTelemetry.Api was tried as a second held-out target; its clone pins an 11.0 RC SDK
# this box does not have, so it never reached a baseline. Humanizer, the densest Linq user, does not build under mutato at 55e4dda1
# (Humanizer.Analyzers' Roslyn-variant projects, the engine bug E42 records), so Html2Markdown
# stands in: its HtmlAgilityPack node walks are Where-heavy.
# MSBUILDDISABLENODEREUSE=1: the first Shouldly attempt lost its MSBuild child nodes
# ("exited prematurely") while another build ran on the box. Each clone is a private copy under /tmp/linq-corpus
# pinned in results/targets.txt (other sessions run on the shared ~/repos clones).
# CLI: the build of the commit under measurement, copied aside so a rebuild mid-run cannot
# change it (CLI="dotnet <dir>/Mutato.Cli.dll").
# Targets run in sequence, never in parallel (a contention squeeze fabricates timeouts).
# Measured from 2bed420, both rows gated (results/*.txt). Evidence: docs/wayfinder/LINQ-ROWS.md.
set -euo pipefail
export MSBUILDDISABLENODEREUSE=1
HARNESS=$(cd "$(dirname "$0")/../../scripts/corpus-ab" && pwd)/run.sh
OUT=${1:-/tmp/e48}
shift || true
[ $# -gt 0 ] && TARGETS=("$@") || TARGETS=(shouldly cake h2m lunr)
C=${CORPUS:-/tmp/linq-corpus}
mkdir -p "$OUT"

measure() {
  local name=$1 clone=$2; shift 2
  "$HARNESS" flag "$clone" "$OUT/$name" ${FLAGS:---linq-siblings --linq-unwrap} -- -w 4 "$@" || true
}

for t in "${TARGETS[@]}"; do
  case $t in
    # The suite reads its fixture files through TestPath (the repo's CI sets it).
    h2m) TestPath=$C/h2m/test/Html2Markdown.Test/Files/ measure h2m $C/h2m \
      --project src/Html2Markdown/Html2Markdown.csproj --tests-project test/Html2Markdown.Test/Html2Markdown.Test.csproj \
      --tf net8.0 ;;
    shouldly) measure shouldly $C/shouldly \
      --project src/Shouldly/Shouldly.csproj --tests-project src/Shouldly.Tests/Shouldly.Tests.csproj ;;
    cake) measure cake $C/cake \
      --project src/Cake.Core/Cake.Core.csproj --tests-project src/Cake.Core.Tests/Cake.Core.Tests.csproj --tf net10.0 ;;
    lunr) measure lunr $C/lunr-core \
      --project LunrCore/LunrCore.csproj --tests-project LunrCoreTests/LunrCoreTests.csproj ;;
    *) echo "unknown target: $t" >&2; exit 2 ;;
  esac
done
