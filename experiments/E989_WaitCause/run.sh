#!/usr/bin/env bash
# usage: run.sh <off|observe|observe-all> <suite> <label> [burners]
# One timed run under the perf lock. Burners: N busy-loop shells for the whole run (load test).
set -u
mode=$1; suite=$2; label=$3; burn=${4:-0}
W=$HOME/.cache/wait-cause-spike; C=$W/clones
M=${TOOL:-$W/tools/mutato-91f3a3f62/mutato}
out=$W/runs
case $suite in
  polly)    dir=$C/polly;    lim=1200; args=(--project src/Polly.Core/Polly.Core.csproj --test-project test/Polly.Core.Tests/Polly.Core.Tests.csproj --tf net10.0) ;;
  kevlar)   dir=$C/kevlar;   lim=2400; args=(--project src/Kevlar/Kevlar.csproj --test-project tests/Kevlar.Tests/Kevlar.Tests.csproj -c Release) ;;
  fluid)    dir=$C/fluid;    lim=3000; args=(--exclude-test-class "*SourceGenerationTests,*SourceGeneratorTests,*MemberAccessorGeneratorTests,Fluid.Tests.ForLoopUsageTests,Fluid.Tests.FilterExpressionTests") ;;
  humanizer) dir=$C/humanizer; lim=3000; args=(--exclude-test-class Humanizer.Tests.Localisation.si.SinhalaLocaleParityTests) ;;
  dtp)      dir=$C/dtp;      lim=1200; args=() ;;
  *) echo "unknown suite $suite" >&2; exit 64 ;;
esac
export DOTNET_CLI_TELEMETRY_OPTOUT=1 MUTATO_TRACE=$out/$label.trace.jsonl MSBUILDDISABLENODEREUSE=1
rm -rf $out/$label.{json,html,trace.jsonl,time,log,wait}
if [ "$mode" != off ]; then
  export MUTATO_WAIT_CAUSE=$mode MUTATO_WAIT_CAUSE_LOG=$out/$label.wait
  mkdir -p $MUTATO_WAIT_CAUSE_LOG
fi
cd "$dir" || exit 1
flock -o $HOME/.cache/perf-timing.lock bash -c '
  label=$1; out=$2; lim=$3; M=$4; burn=$5; shift 5
  pids=()
  for i in $(seq 1 $burn); do timeout $lim bash -c "while :; do :; done" & pids+=($!); done
  echo "## $label start=$(date -Is) load=$(cut -d" " -f1-3 /proc/loadavg) burn=$burn mode=${MUTATO_WAIT_CAUSE:-off} tool=$M args=$*" > $out/$label.log
  timeout -k 30 $lim /usr/bin/time -v -o $out/$label.time $M --plain --no-history --json $out/$label.json --html $out/$label.html "$@" 2>&1 \
    | python3 -Iu -c "
import sys, time
s = time.time()
for l in sys.stdin:
    sys.stdout.write(f\"[{time.time()-s:7.1f}] {l}\"); sys.stdout.flush()" >> $out/$label.log
  rc=${PIPESTATUS[0]}
  for p in "${pids[@]}"; do kill $p 2>/dev/null; done
  echo "## exit $rc end=$(date -Is) load=$(cut -d" " -f1-3 /proc/loadavg)" >> $out/$label.log
' _ "$label" "$out" "$lim" "$M" "$burn" "${args[@]}"
grep -E 'Elapsed|User time|System time|Maximum resident' $out/$label.time 2>/dev/null | sed 's/^/## /' >> $out/$label.log
tail -3 $out/$label.log
