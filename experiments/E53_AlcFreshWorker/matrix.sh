#!/usr/bin/env bash
S=$HOME/.cache/t3/alc-fresh-worker-spike; B=$S/bin; C=$S/clones
KEV=$C/kevlar/tests/Kevlar.Tests/bin/mutato-release_net10.0/Kevlar.Tests.dll
POL=$C/polly/test/Polly.Core.Tests/bin/mutato-debug_net10.0/Polly.Core.Tests.dll
LUN=$C/lunr/LunrCoreTests/bin/mutato-Debug/net10.0/LunrCoreTests.dll
CSL=$C/csla/csla/CslaRepro.Tests/bin/mutato-Debug/net10.0/CslaRepro.Tests.dll
mkdir -p $S/cost
# uid lists (untimed)
for p in kevlar:$KEV polly:$POL lunr:$LUN; do n=${p%%:*}; T=${p#*:}
  [ -s $S/cost/$n.uids ] || MUTATO_ALC_SPIKE=list MUTATO_SPIKE_UIDS=$S/cost/$n.uids MUTATO_SPIKE_OUT=$S/cost/$n-list.jsonl DOTNET_TieredPGO=0 \
    timeout 900 dotnet exec $S/cli-v2/Mutato.Cli.dll --worker --tests $T > /dev/null 2>&1; echo "list $n $(wc -l < $S/cost/$n.uids)"; done
# cost matrix (timed, under the lock)
for sub in 1 25; do
  $B/cost.sh kevlar-$sub $KEV $S/cost/kevlar.uids $sub 6 7 600
  $B/cost.sh polly-$sub $POL $S/cost/polly.uids $sub 6 7 600
  $B/cost.sh lunr-$sub $LUN $S/cost/lunr.uids $sub 6 7 600
done
$B/cost.sh polly-all $POL $S/cost/polly.uids all 4 5 600
$B/cost.sh lunr-all $LUN $S/cost/lunr.uids all 4 5 600
$B/cost.sh kevlar-all $KEV $S/cost/kevlar.uids all 3 4 1500
# verdicts (untimed)
CHUNK=100000 $B/cold.sh alc csla-alc $CSL $S/cold/csla.ids 20000 $S/cli-v2
$B/cold.sh proc csla-proc $CSL $S/cold/csla.ids 20000 $S/cli-v2
$B/cold.sh alc lunr-alc $LUN $S/cold/lunr.ids 20000 $S/cli-v2
$B/cold.sh alc polly-alc $POL $S/cold/polly.ids 30000 $S/cli-v2
CHUNK=25 $B/cold.sh alc kevlar-alc $KEV $S/cold/kevlar.ids 60000 $S/cli-v2
echo matrix done
