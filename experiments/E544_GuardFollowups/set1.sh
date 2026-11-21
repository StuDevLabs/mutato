#!/usr/bin/env bash
# Set 1: control against the drift fix (d) and the parked early overstay (dp), interleaved.
# Kevlar: a warm-up each (dropped), then 3 rounds; Polly: a warm-up each, then 4 rounds.
here=$(cd "$(dirname "$0")" && pwd)
rc=0
r() { "$here/run3.sh" "$@" || rc=1; }
for a in ctl d dp; do r $a kevlar k-0 1500; done
for i in 1 2 3; do for a in ctl dp d; do r $a kevlar "k-$i" 1500; done; done
for a in ctl d dp; do r $a polly p-0 600; done
for i in 1 2 3 4; do for a in dp ctl d; do r $a polly "p-$i" 600; done; done
exit $rc
