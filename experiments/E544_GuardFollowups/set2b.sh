#!/usr/bin/env bash
# Set 2b, after set 2 was OOM-killed (12G cap) by its w24 Kevlar run: w24 dropped. Kevlar: the claimed-only
# cold reservation (r), survivors-only drift (s) and the PR build (pc) against control; pc gets a warm-up
# first. Then Dekaf and Shouldly, control against s.
here=$(cd "$(dirname "$0")" && pwd)
rc=0
r() { "$here/run3.sh" "$@" || rc=1; }
r pc kevlar k-0 1500
for i in 2 3 4; do for a in r pc ctl s; do r $a kevlar "k-1$i" 1500; done; done
for a in ctl s; do r $a dekaf d-0 900; done
for i in 1 2 3; do for a in s ctl; do r $a dekaf "d-$i" 900; done; done
for a in ctl s; do r $a shouldly s-0 900; done
for i in 1 2; do for a in s ctl; do r $a shouldly "s-$i" 900; done; done
exit $rc
