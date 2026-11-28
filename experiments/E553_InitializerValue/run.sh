#!/bin/bash
# The #553 measurement, as run: --initializer-value on four scripts/corpus-ab targets, LunrCore,
# Shouldly and Cake.Core as the ticket names them, and Html2Markdown held out (not used while
# writing the refusals). 708db39 is the gated commit.
# Raw output lands in ~/.cache/corpus-ab/e553/<target>/; results/ keeps each target's
# analysis.txt and survivors.tsv.
set -euo pipefail
job run e553 --mem 8G -- scripts/corpus-ab/batch.sh ~/.cache/corpus-ab/e553 \
  lunr,shouldly,cake,h2m --at 708db39 --initializer-value
job wait e553 --timeout 6000

# The null question (#553: "Decide, and measure, whether null is emitted for nullable-oblivious
# code"). 283f2bb (branch study/553-oblivious-null, not merged) is 708db39 with null admitted
# wherever the local's type is not annotated non-null, as the Return family does. Cake.Core is
# nullable-oblivious (6 of its 467 files opt in), so its run is the measurement.
job run e553n --mem 8G -- scripts/corpus-ab/batch.sh ~/.cache/corpus-ab/e553n \
  cake --at 283f2bb --initializer-value
job wait e553n --timeout 6000

# Wall time, off against on, two rounds each, cold (results/time.txt).
job run e553t --mem 8G -- experiments/E553_InitializerValue/time.sh
job wait e553t --timeout 3000

# The analyses in results/.
E=~/.cache/corpus-ab
R=experiments/E553_InitializerValue/results
python3 experiments/E553_InitializerValue/kills.py $E/e553/lunr $E/e553/shouldly $E/e553/cake $E/e553/h2m > $R/kills.txt
python3 experiments/E553_InitializerValue/kills.py $E/e553n/cake > $R/kills.oblivious-null.txt
python3 experiments/E553_InitializerValue/overlap.py $E/e553/lunr $E/e553/shouldly $E/e553/cake $E/e553/h2m > $R/overlap.txt
# results/composition.tsv is a hand reading of every survivor at its source.

# After review: the review fixes against the measured sites. Run at 5d9959a, and again at
# 1a741b9 after the second pass (results/review-sites.txt is that run).
job run e553r --mem 8G -- experiments/E553_InitializerValue/review-sites.sh 5d9959a
job wait e553r
job run e553r2 --mem 8G -- experiments/E553_InitializerValue/review-sites.sh 1a741b9
job wait e553r2
