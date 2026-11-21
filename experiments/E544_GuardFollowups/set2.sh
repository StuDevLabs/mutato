#!/usr/bin/env bash
# Set 2 (run under a 12G cap, the E537 memory budget): pending-only cold reservation (r), survivors-only drift
# watch (s) and 24 lanes (w24) against control. Kevlar ctl/r/s x3 and w24 x2; Dekaf ctl/s/w24 x2; Shouldly
# ctl/s x2. Each arm gets a warm-up run on its fresh clone first (dropped).
here=$(cd "$(dirname "$0")" && pwd)
rc=0
r() { "$here/run3.sh" "$@" || rc=1; }
for a in r s w24; do r $a kevlar k-0 1500; done
for i in 1 2 3; do for a in r ctl s w24; do
  [ "$a" = w24 ] && [ "$i" = 3 ] && continue
  r $a kevlar "k-1$i" 1500
done; done
for a in ctl s w24; do r $a dekaf d-0 900; done
for i in 1 2; do for a in s w24 ctl; do r $a dekaf "d-$i" 900; done; done
for a in ctl s; do r $a shouldly s-0 900; done
for i in 1 2; do for a in s ctl; do r $a shouldly "s-$i" 900; done; done
exit $rc
