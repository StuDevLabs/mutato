#!/usr/bin/env bash
# baseline-only timing: bl.sh <main|spike> <off|observe> <label>
W=$HOME/.cache/deterministic-fuel-budgets-spike
case $1 in main) M=$W/tools/mutato-e9588aec1/mutato ;; spike) M=$W/tools/mutato-38e59a416/mutato ;; esac
[ -n "${TOOL_OVERRIDE:-}" ] && M=$TOOL_OVERRIDE
if [ "$2" != off ]; then export MUTATO_FUEL=$2 MUTATO_FUEL_LOG=$W/runs/$3.fuel; rm -rf $MUTATO_FUEL_LOG; mkdir -p $MUTATO_FUEL_LOG; fi
cd $W/clones/fluid
flock -o $HOME/.cache/perf-timing.lock timeout -k 30 600 bash -c "echo load=\$(cut -d' ' -f1-3 /proc/loadavg); /usr/bin/time -f '%e s wall %U user' $M --plain --no-history --baseline-only --exclude-test-class '*SourceGenerationTests,*SourceGeneratorTests,*MemberAccessorGeneratorTests,Fluid.Tests.ForLoopUsageTests,Fluid.Tests.FilterExpressionTests' 2>&1 | grep -E 'baseline green|s wall|NOT green'" > $W/runs/$3.bl.log 2>&1
cat $W/runs/$3.bl.log
