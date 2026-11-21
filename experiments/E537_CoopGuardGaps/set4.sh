#!/usr/bin/env bash
# Guard v2 (one inline promise per wait): Polly interleaved with four more controls, then Kevlar.
here=$(cd "$(dirname "$0")" && pwd)
for i in 1 2 3 4; do "$here/run1.sh" ctl polly "p-$((7 + i))" 600; "$here/run1.sh" gv2 polly "p-$i" 600; done
for i in 1 2 3; do "$here/run1.sh" gv2 kevlar "k-$i" 1500; done
