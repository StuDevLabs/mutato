#!/usr/bin/env bash
S=$HOME/.cache/t3/alc-fresh-worker-spike; K=$S/clones/kevlar/tests/Kevlar.Tests/bin/mutato-release_net10.0/Kevlar.Tests.dll
CHUNK=6 $S/bin/cold.sh alc kevlar-alcA $K $S/cold/kvA.ids 60000 $S/cli-v2 &
CHUNK=6 $S/bin/cold.sh alc kevlar-alcB $K $S/cold/kvB.ids 60000 $S/cli-v2 &
wait; echo kevlar done
