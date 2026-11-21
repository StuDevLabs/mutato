#!/usr/bin/env bash
# The merge-ready remeasure, interleaved: Kevlar x3 and Polly x4 per variant, and lunr (held out:
# never run in E537) x3, each preceded by a warm-up run on the fresh clone that compare.py drops.
here=$(cd "$(dirname "$0")" && pwd)
for v in c2 g2; do "$here/run2.sh" $v kevlar k-0 1500; done
for i in 1 2 3; do for v in c2 g2; do "$here/run2.sh" $v kevlar "k-$i" 1500; done; done
for v in c2 g2; do "$here/run2.sh" $v polly p-0 600; done
for i in 1 2 3 4; do for v in g2 c2; do "$here/run2.sh" $v polly "p-$i" 600; done; done
for v in c2 g2; do "$here/run2.sh" $v lunr l-0 900; done
for i in 1 2 3; do for v in g2 c2; do "$here/run2.sh" $v lunr "l-$i" 900; done; done
