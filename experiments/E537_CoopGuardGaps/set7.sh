#!/usr/bin/env bash
# After the #542 review fixes (sync waits through GuardSync, run-owned firing counts): the fixed
# build (g3) on Kevlar x3 and Polly x3 after a warm-up each, interleaved with more main (c2) runs.
here=$(cd "$(dirname "$0")" && pwd)
# Every run goes ahead whatever an earlier one returned; the set fails if any run did.
rc=0
r() { "$here/run2.sh" "$@" || rc=1; }
r g3 kevlar k-0 1500
for i in 1 2 3; do
  r g3 kevlar "k-$i" 1500
  if [ "$i" -lt 3 ]; then r c2 kevlar "k-$((3 + i))" 1500; fi
done
r g3 polly p-0 600
for i in 1 2 3; do
  r g3 polly "p-$i" 600
  if [ "$i" -lt 3 ]; then r c2 polly "p-$((4 + i))" 600; fi
done
exit $rc
