#!/usr/bin/env bash
# Set 3: the PR build on Polly with the parked overstay on and off, on one shared clone with --no-history,
# so both arms see the same test order (Polly's xUnit v3 uids, and so the order of equal-baseline covering
# tests, depend on the clone path: 15 vs 44 hard kills from the path alone, E544). Then one more Kevlar
# round of pc against control (pc/k-12 failed its build).
here=$(cd "$(dirname "$0")" && pwd)
rc=0
r() { "$here/run3.sh" "$@" || rc=1; }
r pon polly on-0 600
for i in 1 2 3 4 5; do r poff polly "off-$i" 600; r pon polly "on-$i" 600; done
for a in pc ctl; do r $a kevlar k-15 1500; done
exit $rc
