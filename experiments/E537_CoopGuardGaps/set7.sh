#!/usr/bin/env bash
# After the #542 review fixes (sync waits through GuardSync, run-owned firing counts): the fixed
# build (g3) on Kevlar x3 and Polly x3 after a warm-up each, interleaved with more main (c2) runs.
here=$(cd "$(dirname "$0")" && pwd)
"$here/run2.sh" g3 kevlar k-0 1500
for i in 1 2 3; do
  "$here/run2.sh" g3 kevlar "k-$i" 1500
  if [ "$i" -lt 3 ]; then "$here/run2.sh" c2 kevlar "k-$((3 + i))" 1500; fi
done
"$here/run2.sh" g3 polly p-0 600
for i in 1 2 3; do
  "$here/run2.sh" g3 polly "p-$i" 600
  if [ "$i" -lt 3 ]; then "$here/run2.sh" c2 polly "p-$((4 + i))" 600; fi
done
