#!/usr/bin/env bash
# usage: run.sh <main|spike> <off|observe|k,c> <suite> <label> [burners]
# One timed run under the HEAVY lock. Burners: N busy-loop shells for the whole run (load test).
set -u
tool=$1; fuel=$2; suite=$3; label=$4; burn=${5:-0}
W=$HOME/.cache/deterministic-fuel-budgets-spike; C=$W/clones
case $tool in
  main) M=$W/tools/mutato-e9588aec1/mutato ;;
  spike) M=$W/tools/mutato-3a96a7e4d/mutato ;;
  spike0) M=$W/tools/mutato-38e59a416/mutato ;;
esac
[ -n "${TOOL_OVERRIDE:-}" ] && M=$TOOL_OVERRIDE
out=$W/runs
case $suite in
  polly)    dir=$C/polly;    lim=900;  args=(--project src/Polly.Core/Polly.Core.csproj --test-project test/Polly.Core.Tests/Polly.Core.Tests.csproj --tf net10.0) ;;
  kevlar)   dir=$C/kevlar;   lim=1500; args=(--project src/Kevlar/Kevlar.csproj --test-project tests/Kevlar.Tests/Kevlar.Tests.csproj -c Release) ;;
  fluid)    dir=$C/fluid;    lim=2700; args=(--exclude-test-class "*SourceGenerationTests,*SourceGeneratorTests,*MemberAccessorGeneratorTests,Fluid.Tests.ForLoopUsageTests,Fluid.Tests.FilterExpressionTests") ;;
  humanizer) dir=$C/humanizer; lim=2700; args=(--exclude-test-class Humanizer.Tests.Localisation.si.SinhalaLocaleParityTests) ;;
  dtp)      dir=$C/dtp;      lim=900;  args=() ;;
  *) echo "unknown suite $suite" >&2; exit 64 ;;
esac
export DOTNET_CLI_TELEMETRY_OPTOUT=1 MUTATO_TRACE=$out/$label.trace.jsonl
rm -rf $out/$label.{json,html,trace.jsonl,time,log,fuel}
if [ "$fuel" != off ]; then
  export MUTATO_FUEL=$fuel MUTATO_FUEL_LOG=$out/$label.fuel
  mkdir -p $MUTATO_FUEL_LOG
fi
cd "$dir" || exit 1
flock -o $HOME/.cache/perf-timing.lock bash -c '
  label=$1; out=$2; lim=$3; M=$4; burn=$5; shift 5
  pids=()
  for i in $(seq 1 $burn); do timeout $lim bash -c "while :; do :; done" & pids+=($!); done
  echo "## $label start=$(date -Is) load=$(cut -d" " -f1-3 /proc/loadavg) burn=$burn fuel=${MUTATO_FUEL:-off} tool=$M args=$*" > $out/$label.log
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
