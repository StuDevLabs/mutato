#!/bin/bash
# The three same-run measurements behind docs/wayfinder/ASSIGNMENT-REMOVAL.md (#361).
# Generalised for any gated flag (and a control-catalog mode) in scripts/corpus-ab (#408).
#
# Per target: run A instruments with the flag OFF (--baseline-only, no scoring) and keeps
# its catalog as the per-file COUNT control; run B scores with --assignment-removal on and
# keeps its catalog + Stryker JSON. analyse.py then compares B against itself (removal
# mutants vs shipped mutants, same run, same verdict pass) and checks A vs B per file, which
# is how a backstop whole-file revert shows up (#357: the score barely moves, the file list
# does).
#
#   CLI=... ./run.sh <name> <clone-dir> <out-dir> <mutato args…>
#
# Standing rule: the target's own suite must be green on this machine FIRST.
set -eu
NAME=$1; CLONE=$2; OUT=$3; shift 3

# Everything below runs with the CLONE as its working directory, and the CLI writes its
# report there too, so resolve the script, the clone and the output directory to ABSOLUTE
# paths before changing directory — a relative out-dir (or a relative path to analyse.py)
# would otherwise be read as living inside the clone.
HERE=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
mkdir -p "$OUT"
OUT=$(cd "$OUT" && pwd); CLONE=$(cd "$CLONE" && pwd)
CLI=${CLI:-"dotnet run --project $(cd "$HERE/../.." && pwd)/src/Mutato.Cli -c Debug --no-build --"}
cd "$CLONE"
$CLI "$@" --plain --baseline-only > "$OUT/A.log" 2>&1 || { echo "$NAME: run A failed"; tail -5 "$OUT/A.log"; exit 1; }
cp "$(find . -path '*/obj/mutato/*' -name mutants.json | head -1)" "$OUT/A.catalog.json"
$CLI "$@" --plain --assignment-removal --json "$OUT/B.report.json" --html "$OUT/B.report.html" > "$OUT/B.log" 2>&1 || { echo "$NAME: run B failed"; tail -5 "$OUT/B.log"; exit 1; }
cp "$(find . -path '*/obj/mutato/*' -name mutants.json | head -1)" "$OUT/B.catalog.json"
python3 "$HERE/analyse.py" "$OUT/A.catalog.json" "$OUT/B.catalog.json" "$OUT/B.report.json" | tee "$OUT/analysis.txt"

# As run on 2026-09-03 (macOS, load avg ~7):
#   FusionCache @ cfe6339  --project src/ZiggyCreatures.FusionCache/ZiggyCreatures.FusionCache.csproj
#                          --tests-project tests/ZiggyCreatures.FusionCache.Tests/ZiggyCreatures.FusionCache.Tests.csproj
#                          --test-class FusionCacheTests.DependencyInjectionTests --host mtp
#   Shouldly    @ fc3a26d  --project src/Shouldly/Shouldly.csproj --tests-project src/Shouldly.Tests/Shouldly.Tests.csproj
#   OpenMcdf    @ 7897fa6  --project OpenMcdf/OpenMcdf.csproj --tests-project OpenMcdf.Tests/OpenMcdf.Tests.csproj --tf net10.0
