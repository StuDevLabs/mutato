#!/usr/bin/env bash
# usage: run.sh <plain|screen|skip> <suite> <rep>  — one timed run under the shared timing lock
set -u
mode=$1; suite=$2; rep=$3
W=$HOME/.cache/infection-screen-spike; C=$W/clones
M=$(cat $W/tool-path)
label=$suite-$mode-$rep
out=$W/runs
case $suite in
  polly)    dir=$C/polly;    lim=900;  args=(--project src/Polly.Core/Polly.Core.csproj --test-project test/Polly.Core.Tests/Polly.Core.Tests.csproj --tf net10.0) ;;
  kevlar)   dir=$C/kevlar;   lim=1800; args=(--project src/Kevlar/Kevlar.csproj --test-project tests/Kevlar.Tests/Kevlar.Tests.csproj -c Release) ;;
  fluid)    dir=$C/fluid;    lim=2700; args=(--exclude-test-class "*SourceGenerationTests,*SourceGeneratorTests,*MemberAccessorGeneratorTests,Fluid.Tests.ForLoopUsageTests,Fluid.Tests.FilterExpressionTests") ;;
  humanizer) dir=$C/humanizer; lim=2700; args=(--exclude-test-class Humanizer.Tests.Localisation.si.SinhalaLocaleParityTests) ;;
  shouldly) dir=$C/shouldly; lim=900;  args=(--project src/Shouldly/Shouldly.csproj --test-project src/Shouldly.Tests/Shouldly.Tests.csproj) ;;
  dtp)      dir=$C/dtp;      lim=900;  args=() ;;
  *) echo "unknown suite $suite" >&2; exit 64 ;;
esac
export DOTNET_CLI_TELEMETRY_OPTOUT=1 MUTATO_TRACE=$out/$label.trace.jsonl
unset MUTATO_SCREEN MUTATO_SCREEN_DUMP
case $mode in
  plain) ;;
  screen) export MUTATO_SCREEN=1 MUTATO_SCREEN_DUMP=$out/$label.dump ;;
  skip)   export MUTATO_SCREEN=skip MUTATO_SCREEN_DUMP=$out/$label.dump ;;
  *) echo "unknown mode $mode" >&2; exit 64 ;;
esac
rm -rf $out/$label.{json,html,trace.jsonl,time,log,dump}
cd "$dir" || exit 1
[ "$suite" = shouldly ] && git clean -fq -- src/ && echo "cleaned: $(git status --porcelain | wc -l) left"
flock -o $HOME/.cache/perf-timing.lock bash -c '
  label=$1; out=$2; lim=$3; M=$4; shift 4
  echo "## $label start=$(date -Is) load=$(cut -d" " -f1-3 /proc/loadavg) tool=$M screen=${MUTATO_SCREEN:-} args=$*" > $out/$label.log
  timeout -k 30 $lim /usr/bin/time -v -o $out/$label.time $M --plain --no-history --json $out/$label.json --html $out/$label.html "$@" 2>&1 \
    | python3 -Iu -c "
import sys, time
s = time.time()
for l in sys.stdin:
    sys.stdout.write(f\"[{time.time()-s:7.1f}] {l}\"); sys.stdout.flush()" >> $out/$label.log
  rc=${PIPESTATUS[0]}
  echo "## exit $rc end=$(date -Is) load=$(cut -d" " -f1-3 /proc/loadavg)" >> $out/$label.log
' _ "$label" "$out" "$lim" "$M" "${args[@]}"
grep -E 'Elapsed|User time|System time|Maximum resident' $out/$label.time 2>/dev/null | sed 's/^/## /' >> $out/$label.log
tail -3 $out/$label.log
