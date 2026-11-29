#!/bin/bash
# Call-removal A/B (#418), through the corpus harness (scripts/corpus-ab) in flag mode: run A
# instruments with --call-removal off, run B scores with it on. Any lost mutant in a
# pre-existing category is a backstop revert and fails the check.
#
#   CLI="dotnet /tmp/cr418-cli/Mutato.Cli.dll" experiments/E45_CallRemoval/run.sh [out-dir] [target…]
#
# Measured from e1094a6 (the gated commit), built once to a frozen directory with
# `dotnet build src/Mutato.Cli -c Debug -o /tmp/cr418-cli`. Targets: html2markdown (the
# motivating Stryker-only survivors, docs/REALWORLD-HTML2MARKDOWN.md), lunr, shouldly, cake;
# otel-api is the held-out one, never looked at while choosing refusals. Clones are private
# copies under ~/oss/cr418 pinned to results/targets.txt, so no other job shares their obj/.
# Targets run in sequence, never in parallel, at -w 4 (the box is shared).
set -euo pipefail
HARNESS=$(cd "$(dirname "$0")/../../scripts/corpus-ab" && pwd)/run.sh
OUT=${1:-/tmp/e45}
shift || true
[ $# -gt 0 ] && TARGETS=("$@") || TARGETS=(h2m lunr shouldly otel-api cake)
C=${CLONES:-$HOME/oss/cr418}
mkdir -p "$OUT"
FAILED=()

measure() {
  local name=$1 clone=$2 rc=0; shift 2
  # exit 1 = revert check failed. Keep going so the other targets still report, but
  # remember it: the script must not exit 0 on a measurement that did not pass.
  "$HARNESS" flag "$clone" "$OUT/$name" --call-removal -- -w 4 "$@" || rc=$?
  if [ "$rc" -ne 0 ]; then
    echo "$name: harness exit $rc" >&2
    FAILED+=("$name")
  fi
}

for t in "${TARGETS[@]}"; do
  case $t in
    # The suite reads its fixture files through TestPath (CI sets it).
    h2m) TestPath=$C/h2m/test/Html2Markdown.Test/Files/ measure h2m $C/h2m \
      --project src/Html2Markdown/Html2Markdown.csproj --tests-project test/Html2Markdown.Test/Html2Markdown.Test.csproj ;;
    lunr) measure lunr $C/lunr \
      --project LunrCore/LunrCore.csproj --tests-project LunrCoreTests/LunrCoreTests.csproj ;;
    shouldly) measure shouldly $C/shouldly \
      --project src/Shouldly/Shouldly.csproj --tests-project src/Shouldly.Tests/Shouldly.Tests.csproj ;;
    cake) measure cake $C/cake \
      --project src/Cake.Core/Cake.Core.csproj --tests-project src/Cake.Core.Tests/Cake.Core.Tests.csproj --tf net10.0 ;;
    otel-api) measure otel-api $C/otel \
      --project src/OpenTelemetry.Api/OpenTelemetry.Api.csproj \
      --tests-project test/OpenTelemetry.Api.Tests/OpenTelemetry.Api.Tests.csproj ;;
    *) echo "unknown target: $t" >&2; exit 2 ;;
  esac
done

if [ ${#FAILED[@]} -gt 0 ]; then
  echo "failed: ${FAILED[*]}" >&2
  exit 1
fi
