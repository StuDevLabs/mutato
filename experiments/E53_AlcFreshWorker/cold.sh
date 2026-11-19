#!/usr/bin/env bash
# cold.sh <arm alc|proc> <label> <test.dll> <ids-file> <deadline-ms> [cli-dir]
# Runs each mutant id with the mutant active from the start: arm alc = fresh collectible ALC per mutant in one
# long-lived process (restarted after a hang); arm proc = one fresh process per mutant.
S=$HOME/.cache/t3/alc-fresh-worker-spike
arm=$1; label=$2; T=$3; ids=$4; dl=$5; CLI=${6:-$S/cli-dev}
out=$S/cold/$label.jsonl; : > $out
export DOTNET_TieredPGO=0 MUTATO_SPIKE_OUT=$out MUTATO_SPIKE_CLEAR=1 MUTATO_SPIKE_SCRUB=1 MUTATO_SPIKE_DEADLINE_MS=$dl MUTATO_ALC_SPIKE=cold
unset MUTANT_ACTIVE_ID
left=$S/cold/$label.left; cp $ids $left
while [ -s $left ]; do
  if [ $arm = proc ]; then head -1 $left > $left.one; export MUTATO_SPIKE_MUTANTS=$left.one; else head -${CHUNK:-100000} $left > $left.chunk; export MUTATO_SPIKE_MUTANTS=$left.chunk; fi
  timeout -k 10 $(( dl/1000*3 + 600 )) dotnet exec $CLI/Mutato.Cli.dll --worker --tests $T > $S/cold/$label.stdout 2>&1
  rc=$?
  python3 -I - "$out" "$left" <<'PY'
import json,sys
done={json.loads(l)['id'] for l in open(sys.argv[1]) if '"kind": "cold"' in l or '"kind":"cold"' in l}
ids=[l.strip() for l in open(sys.argv[2]) if l.strip()]
rest=[i for i in ids if int(i) not in done]
# a crash with no record for the head id: record it as a crash and move on
if len(rest)==len(ids) and rest:
    open(sys.argv[1],'a').write(json.dumps({"kind":"cold","iter":-1,"id":int(rest[0]),"verdict":"crash"})+"\n"); rest=rest[1:]
open(sys.argv[2],'w').write("".join(i+"\n" for i in rest))
PY
  [ $rc -ne 0 ] && [ $arm = alc ] && echo "restart after rc=$rc ($(wc -l < $left) left)"
done
echo "$label done: $(grep -c '"kind": "cold"\|"kind":"cold"' $out) records"
