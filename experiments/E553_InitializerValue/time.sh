#!/bin/bash
# Wall time with --initializer-value off and on (#553): each target's own args, two rounds of
# off then on, cold every time (--no-history), from the gated commit's frozen CLI and the
# batch's own clones. Prints the CLI's "wall" line per run; results/time.txt is its output.
# Run as a job:  job run e553t --mem 8G -- experiments/E553_InitializerValue/time.sh
set -uo pipefail
CLI="dotnet $HOME/.cache/corpus-ab/cli-708db3920939/Mutato.Cli.dll"
C=$HOME/.cache/corpus-ab/e553/clones
OUT=$HOME/.cache/corpus-ab/e553/time
mkdir -p "$OUT"
export TMPDIR=$HOME/.cache/corpus-ab/e553/tmp MSBUILDDISABLENODEREUSE=1
declare -A ARGS=(
  [lunr]="--project LunrCore/LunrCore.csproj --tests-project LunrCoreTests/LunrCoreTests.csproj"
  [shouldly]="--project src/Shouldly/Shouldly.csproj --tests-project src/Shouldly.Tests/Shouldly.Tests.csproj"
  [cake]="--project src/Cake.Core/Cake.Core.csproj --tests-project src/Cake.Core.Tests/Cake.Core.Tests.csproj --tf net10.0"
  [h2m]="--project src/Html2Markdown/Html2Markdown.csproj --tests-project test/Html2Markdown.Test/Html2Markdown.Test.csproj --tf net8.0"
)
for t in lunr shouldly cake h2m; do
  for round in 1 2; do
    for flag in off on; do
      extra=(); [ $flag = on ] && extra=(--initializer-value)
      log=$OUT/$t.$flag.$round.log
      # mutato exits 2 when survivors exist (the CI gate), so 0 and 2 are both a finished run.
      status=0
      ( cd "$C/$t" && TestPath=$C/h2m/test/Html2Markdown.Test/Files/ \
          $CLI ${ARGS[$t]} -w 4 --no-history --plain --no-html "${extra[@]}" > "$log" 2>&1 ) || status=$?
      if [ $status -ne 0 ] && [ $status -ne 2 ]; then
        echo "$t round $round $flag: mutato exited $status, see $log" >&2
        exit 1
      fi
      wall=$(grep -m1 -oE 'wall +[0-9.]+s' "$log" | grep -oE '[0-9.]+s') || true
      mutants=$(grep -m1 -oE '[0-9,]+ mutants' "$log") || true
      if [ -z "$wall" ] || [ -z "$mutants" ]; then
        echo "$t round $round $flag: no wall time or mutant count in $log" >&2
        exit 1
      fi
      echo "$t round $round $flag: wall $wall, $mutants"
    done
  done
done
