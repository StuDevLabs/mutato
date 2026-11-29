#!/bin/bash
# After review (#556): do the review fixes change which InitializerValue sites the four targets
# get? Builds the CLI at a commit, instruments each batch clone with --baseline-only (which
# writes the catalog), and diffs its InitializerValue rows against the measured run B catalog.
# Run as a job:  job run e553r --mem 8G -- experiments/E553_InitializerValue/review-sites.sh <rev>
set -euo pipefail
REV=${1:?usage: review-sites.sh <rev>}
HERE=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
ROOT=$(cd "$HERE/../.." && pwd)
E=$HOME/.cache/corpus-ab/e553
SHA=$(git -C "$ROOT" rev-parse --short=12 "$REV")
CLIDIR=$HOME/.cache/corpus-ab/cli-$SHA
if [ ! -f "$CLIDIR/Mutato.Cli.dll" ]; then
  WT=$HOME/.cache/corpus-ab/wt-$SHA
  git -C "$ROOT" worktree add --detach "$WT" "$SHA" >/dev/null
  dotnet build "$WT/src/Mutato.Cli" -c Debug -o "$CLIDIR" -nologo -v q >/dev/null
  git -C "$ROOT" worktree remove --force "$WT"
fi
export TMPDIR=$E/tmp MSBUILDDISABLENODEREUSE=1
declare -A ARGS=(
  [lunr]="--project LunrCore/LunrCore.csproj --tests-project LunrCoreTests/LunrCoreTests.csproj"
  [shouldly]="--project src/Shouldly/Shouldly.csproj --tests-project src/Shouldly.Tests/Shouldly.Tests.csproj"
  [cake]="--project src/Cake.Core/Cake.Core.csproj --tests-project src/Cake.Core.Tests/Cake.Core.Tests.csproj --tf net10.0"
  [h2m]="--project src/Html2Markdown/Html2Markdown.csproj --tests-project test/Html2Markdown.Test/Html2Markdown.Test.csproj --tf net8.0"
)
for t in lunr shouldly cake h2m; do
  clone=$E/clones/$t
  find "$clone" \( -path '*/obj/mutato/mutants.json' -o -path '*/obj/mutato/mutants.*.json' \) -delete
  ( cd "$clone" && TestPath=$clone/test/Html2Markdown.Test/Files/ \
      dotnet "$CLIDIR/Mutato.Cli.dll" ${ARGS[$t]} -w 4 --no-history --plain --baseline-only \
      > "$E/$t/review.log" 2>&1 )
  cat=$(find "$clone" -path '*/obj/mutato/mutants.json' | head -1)
  python3 - "$E/$t/B.catalog.json" "$cat" "$t" <<'PY'
import json, sys
def rows(p):
    d = json.load(open(p))
    ms = d['Mutants'] if isinstance(d, dict) and 'Mutants' in d else d
    return {(m['File'].split('/clones/')[-1], m['StartLine'], m['StartColumn'], m['Replacement'])
            for m in ms if m['Category'] == 'InitializerValue'}
b, r = rows(sys.argv[1]), rows(sys.argv[2])
print(f'{sys.argv[3]}: measured {len(b)}, at review {len(r)}, gained {len(r - b)}, lost {len(b - r)}')
for x in sorted(r - b): print('  + ', x)
for x in sorted(b - r): print('  - ', x)
PY
done
