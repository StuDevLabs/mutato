#!/usr/bin/env bash
# baseline-run.sh <suite>: one plain mutato run on a spike clone, with the trace on, so the harness has an
# instrumented build, the cold-routed mutants and mutato's own verdicts to compare restores against.
# Run it under job (pass LANG: a unit starts with none, and an invariant culture fails culture-sensitive suites):
# job run criu-spike-base-<suite> --mem 8G -E MSBUILDDISABLENODEREUSE=1 -E LANG -- experiments/E982_CriuWarmRestore/baseline-run.sh <suite>
set -euo pipefail
suite=$1; shift
S=$HOME/.cache/criu-warm-worker-restore-spike
M=${M:-$(ls -d $HOME/realworld/tools/mutato-8156143c8-dirty-583c09e2)/mutato}
R=$S/runs/baseline; mkdir -p "$R"
case $suite in
  kevlar) cd $S/clones/kevlar; args=(--project src/Kevlar/Kevlar.csproj --test-project tests/Kevlar.Tests/Kevlar.Tests.csproj -c Release) ;;
  polly) cd $S/clones/polly; args=(--project src/Polly.Core/Polly.Core.csproj --test-project test/Polly.Core.Tests/Polly.Core.Tests.csproj --tf net10.0) ;;
  dynamicexpresso) cd $S/clones/dynamicexpresso; args=(--project src/DynamicExpresso.Core/DynamicExpresso.Core.csproj --test-project test/DynamicExpresso.UnitTest/DynamicExpresso.UnitTest.csproj) ;;
  *) echo "unknown suite $suite" >&2; exit 64 ;;
esac
export DOTNET_CLI_TELEMETRY_OPTOUT=1 MUTATO_TRACE=$R/$suite.trace.jsonl
rm -f "$R/$suite.trace.jsonl"
set +e
/usr/bin/time -v -o "$R/$suite.time" "$M" --plain --no-history --json "$R/$suite.json" "${args[@]}" "$@" > "$R/$suite.log" 2>&1
rc=$?
echo "rc=$rc" >> "$R/$suite.log"
# mutato exits 2 when survivors exist: a normal result.
[ $rc -le 2 ]
