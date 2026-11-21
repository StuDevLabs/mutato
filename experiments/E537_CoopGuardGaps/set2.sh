#!/usr/bin/env bash
# Follow-up: control Kevlar runs to replace ctl/k-1 and k-2 , ctl/k-3 and grd/k-2 (coverage hangs, a red baseline),
# Shouldly on the arm-dedup weave, and guard runs with hang autopsies on Polly and Kevlar.
here=$(cd "$(dirname "$0")" && pwd)
for i in 1 2; do "$here/run1.sh" ctl kevlar "k-$i" 1500; done
"$here/run1.sh" grd kevlar k-2 1500
"$here/run1.sh" ctl kevlar k-3 1500
for i in 1 2 3; do "$here/run1.sh" wv shouldly "s-$i" 600; done
"$here/run1.sh" aut polly p-1 600
"$here/run1.sh" aut kevlar k-1 1500
