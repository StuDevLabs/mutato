#!/bin/bash
# E613: range tables (#613). The exact commands behind docs/wayfinder/RANGE-TABLES.md.
set -euo pipefail
HERE=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
W=${WORK:-$HOME/.cache/issue-613}
SWEEP=$HOME/realworld/runs/sweep-1124
mkdir -p "$W/scan"

# 1. The scanner (syntax only).
dotnet build "$HERE/scan" -c Release -v q -nologo
B="$HERE/scan/bin/Release/net10.0/range-scan"

# 2. Chains in every file each sweep target scored (the keys of its r1 report), joined to that
#    run's verdicts: results/joined.tsv (by status) and results/kinds.tsv (edge flips apart).
cd "$W/scan"
for t in cronos erroror fluentvalidation fluid guardclauses markdig morelinq nodatimefix parlotfix pidgin \
  scriban stateless superpower yamldotnet; do
  python3 -c "import json; print('\n'.join(json.load(open('$SWEEP/$t-r1.json'))['files']))" > $t.files
  "$B" < $t.files > $t.chains.tsv
done
python3 "$HERE/join.py" > joined.tsv
echo "$HOME/.cache/corpus-ab/e553/clones/shouldly/src/Shouldly/DifferenceHighlighting/GraphemeClusterHelper.cs" \
  | "$B" > shouldly-e553.chains.tsv
args="shouldly:shouldly-e553.chains.tsv:$HOME/.cache/corpus-ab/e553/shouldly/B.report.json"
for f in *.chains.tsv; do
  t=${f%.chains.tsv}
  [ -f "$SWEEP/$t-r1.json" ] && [ "$(wc -l < "$f")" -gt 1 ] && args="$args $t:$f:$SWEEP/$t-r1.json"
done
python3 "$HERE/kinds.py" $args > kinds.tsv

# 3. The wide corpus: every C# repo cloned on this box (one checkout per origin), non-test sources.
#    results/wide-corpus-chains.tsv, results/wide-corpus-repos.txt
for d in ~/repos/* ~/oss/* ~/realworld/clones/*/* ~/realworld/bench-*/clones/* ~/.cache/bitwise/corpus/*; do
  [ -e "$d/.git" ] || continue
  u=$(git -C "$d" remote get-url origin 2>/dev/null | sed 's/\.git$//; s|.*github.com[:/]||' | tr 'A-Z' 'a-z')
  [ -n "$u" ] && echo "$u $d"
done | sort -u -k1,1 > repos.txt
: > wide.tsv
while read -r u d; do
  find "$d" -name '*.cs' -not -path '*/obj/*' -not -path '*/bin/*' -not -ipath '*test*' -not -ipath '*benchmark*' \
    -not -path '*/.git/*' -size -4M | "$B" | tail -n +2 | sed "s|^|$u\t|" >> wide.tsv
done < repos.txt

# 4. Markdig before/after. Before: the sweep's $SWEEP/markdig-r1.* (mutato 1a6e808, df722d0).
#    After: the PR's commit, packed with scripts/realworld/install-mutato.sh, same clone SHA and
#    .mutato/config.json, first run (no history), --no-html, under the shared timing lock.
#      git clone ~/realworld/clones/sweep-1124/markdig $W/markdig && git -C $W/markdig checkout df722d0
#      cp ~/realworld/clones/sweep-1124/markdig/.mutato/config.json $W/markdig/.mutato/
#      (cd $W/markdig && dotnet build src/Markdig.Tests -nodeReuse:false)
#      export MSBUILDDISABLENODEREUSE=1
#      job run issue-613-markdig --mem 12G -E MSBUILDDISABLENODEREUSE -- \
#        flock -o ~/.cache/perf-timing.lock $W/run-markdig.sh markdig-613 ~/realworld/tools/mutato-<sha>/mutato
#    run-markdig.sh is $SWEEP/run.sh with --no-html: /usr/bin/time -v <mutato> --plain --no-html --json <out>.
