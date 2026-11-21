#!/usr/bin/env bash
# The merge-ready remeasure, interleaved: Kevlar x3 and Polly x4 per variant, and lunr (held out:
# never run in E537) x3, each preceded by a warm-up run on the fresh clone that compare.py drops.
here=$(cd "$(dirname "$0")" && pwd)
# Every run goes ahead whatever an earlier one returned; the set fails if any run did.
rc=0
r() { "$here/run2.sh" "$@" || rc=1; }
for v in c2 g2; do r $v kevlar k-0 1500; done
for i in 1 2 3; do for v in c2 g2; do r $v kevlar "k-$i" 1500; done; done
for v in c2 g2; do r $v polly p-0 600; done
for i in 1 2 3 4; do for v in g2 c2; do r $v polly "p-$i" 600; done; done
for v in c2 g2; do r $v lunr l-0 900; done
for i in 1 2 3; do for v in g2 c2; do r $v lunr "l-$i" 900; done; done
exit $rc
