#!/usr/bin/env bash
# Polly's guard tax: four more alternating control / guard pairs (rounds 4-7).
here=$(cd "$(dirname "$0")" && pwd)
for i in 4 5 6 7; do for v in ctl grd; do "$here/run1.sh" "$v" polly "p-$i" 600; done; done
