#!/usr/bin/env bash
# Set 4: Shouldly, the parallel snapshot controls (snap) against control. A warm-up for snap, then 3 rounds.
here=$(cd "$(dirname "$0")" && pwd)
rc=0
r() { "$here/run3.sh" "$@" || rc=1; }
r snap shouldly s-0 900
for i in 1 2 3; do for a in snap ctl; do r $a shouldly "s-1$i" 900; done; done
exit $rc
