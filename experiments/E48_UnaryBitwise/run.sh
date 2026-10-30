#!/bin/bash
# Numeric unary and Bitwise A/B (#417 --numeric-unary, --bitwise), through the corpus harness
# (scripts/corpus-ab) in flag mode: run A instruments with both flags off, run B scores with
# both on. The two rows are told apart by category (Bitwise) and symbol (Unary's new rows are
# -x -> +x, +x -> -x, ~x -> x beside the shipped !x -> x). Any lost mutant in a pre-existing
# category is a backstop revert and fails the check.
#
#   experiments/E48_UnaryBitwise/run.sh [out-dir] [target…]
#
# Bit-heavy targets: openmcdf, aes (dotnet-aes-extra), snappier (added when the first two
# offered 11 Bitwise mutants between them). General: lunr. Held out: shouldly.
# OpenMcdf runs 2 workers with DOTNET_GCHeapHardLimit=0xA0000000 (2.5 GB a process): at 4
# workers its 2 GB stream tests pass the 7 GB unit cap, and an unbounded-allocation mutant
# otherwise OOM-kills the whole unit rather than its own worker.
# Test temp files go to TMPDIR, which must not be the shared /tmp tmpfs.
# Each clone is a private copy pinned in results/targets.txt (other sessions run on the
# shared ~/repos clones). CLI: the build of the commit under measurement, copied aside so a
# rebuild mid-run cannot change it (CLI="dotnet <dir>/Mutato.Cli.dll"). Targets run in
# sequence, never in parallel. Evidence: docs/wayfinder/UNARY-BITWISE.md.
set -euo pipefail
HARNESS=$(cd "$(dirname "$0")/../../scripts/corpus-ab" && pwd)/run.sh
OUT=${1:-/tmp/e48}
shift || true
[ $# -gt 0 ] && TARGETS=("$@") || TARGETS=(openmcdf aes snappier lunr shouldly)
C=${CORPUS:-/tmp/bitwise-corpus}
mkdir -p "$OUT"

measure() {
  local name=$1 clone=$2; shift 2
  "$HARNESS" flag "$clone" "$OUT/$name" ${FLAGS:---numeric-unary --bitwise} -- -w "${W:-4}" "$@" || true
}

for t in "${TARGETS[@]}"; do
  case $t in
    openmcdf) W=2 DOTNET_GCHeapHardLimit=0xA0000000 measure openmcdf $C/openmcdf \
      --project OpenMcdf/OpenMcdf.csproj --tests-project OpenMcdf.Tests/OpenMcdf.Tests.csproj --tf net10.0 ;;
    aes) measure aes $C/aes \
      --project AesExtra/AesExtra.csproj --tests-project UnitTests/UnitTests.csproj --tf netstandard2.0 ;;
    snappier) measure snappier $C/snappier \
      --project Snappier/Snappier.csproj --tests-project Snappier.Tests/Snappier.Tests.csproj --tf net8.0 ;;
    lunr) measure lunr $C/lunr-core \
      --project LunrCore/LunrCore.csproj --tests-project LunrCoreTests/LunrCoreTests.csproj ;;
    shouldly) measure shouldly $C/shouldly \
      --project src/Shouldly/Shouldly.csproj --tests-project src/Shouldly.Tests/Shouldly.Tests.csproj ;;
    *) echo "unknown target: $t" >&2; exit 2 ;;
  esac
done
