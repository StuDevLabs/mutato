#!/usr/bin/env bash
# Guard v2 after the cancellation fix: Polly and Kevlar, with a few more interleaved controls.
here=$(cd "$(dirname "$0")" && pwd)
for i in 1 2 3 4; do
  if [ "$i" -le 2 ]; then "$here/run1.sh" ctl polly "p-$((11 + i))" 600; fi
  "$here/run1.sh" gv2 polly "p-$i" 600
done
for i in 1 2 3; do
  "$here/run1.sh" gv2 kevlar "k-$i" 1500
  if [ "$i" = 2 ]; then "$here/run1.sh" ctl kevlar k-4 1500; fi
done
