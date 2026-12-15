#!/usr/bin/env bash
# Humanizer plain/skip/screen interleaved; a run whose baseline goes red (a suite race) is retried, up to 3 tries.
W=$HOME/.cache/infection-screen-spike
try() { for t in 1 2 3; do $W/run.sh $1 $2 $3; grep -q "baseline NOT green" $W/runs/humanizer-$1-$3.log || return 0; cp $W/runs/humanizer-$1-$3.log $W/runs/humanizer-$1-$3.red$t.log; done; }
try plain humanizer 1; try skip humanizer n1; try screen humanizer 2; try plain humanizer 2
