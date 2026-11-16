#!/bin/bash
# The #527 measurement, as run: --expression-increments (the gate as it stood before the
# default-on commit, when it held every non-statement slot) on six scripts/corpus-ab targets.
# Since that commit only the for incrementor is gated, as --for-increments; the same mutant set
# is the default plus --for-increments.
# 1fd0ed8 and c2ccabd are this PR's first two commits as measured, before the branch was rebased
# over #528 (which landed the same run.sh catalog fix first); the rebase gave them new SHAs.
# Raw output landed in ~/.cache/corpus-ab/e527{,b,c}/<target>/; results/ keeps each target's
# analysis.txt and survivors.tsv, results/kills.txt is kills.py over all six.
#
# 1. The first batch, at the gated commit. -w 2 because another thread's batch shared the box.
#    lunr, shouldly and cake (held out) measured here; dekaf-protocol hit run.sh's Debug-only
#    catalog glob (fixed in c2ccabd) and otel-sdk's full suite ran out of memory.
job run e527 --mem 8G -- scripts/corpus-ab/batch.sh --force ~/.cache/corpus-ab/e527 \
  dekaf-protocol,lunr,otel-sdk,shouldly,cake --at 1fd0ed8 --expression-increments -- -w 2
# 2. dekaf-protocol after the glob fix (measured here), with otel-sdk still on its wider
#    13-file scope: OOM-killed at 14G, then at 12G on a 5-file scope (e527c). Each attempt
#    edited the otel-sdk row's args in targets.tsv; e527d ran the row as committed (one file,
#    one test class) and measured it. Same operator commit throughout.
job run e527b --mem 14G -- scripts/corpus-ab/batch.sh --force ~/.cache/corpus-ab/e527b \
  dekaf-protocol,otel-sdk --at 1fd0ed8 --expression-increments
job run e527c --mem 12G -- scripts/corpus-ab/batch.sh --force ~/.cache/corpus-ab/e527b \
  otel-sdk --at 1fd0ed8 --expression-increments
job run e527d --mem 12G -- scripts/corpus-ab/batch.sh --force ~/.cache/corpus-ab/e527b \
  otel-sdk --at 1fd0ed8 --expression-increments
# 3. superlinq. At 1fd0ed8 its revert check failed on `for (i--; ...)` (e527e, results/
#    superlinq.at-1fd0ed8.txt); c2ccabd gives a for initializer the statement schema.
job run e527e --mem 8G -- scripts/corpus-ab/batch.sh --force ~/.cache/corpus-ab/e527b \
  superlinq --at 1fd0ed8 --expression-increments
job run e527f --mem 8G -- scripts/corpus-ab/batch.sh --force ~/.cache/corpus-ab/e527c \
  superlinq --at c2ccabd --expression-increments
# The kill split:
E=~/.cache/corpus-ab
python3 experiments/E527_ExprIncrement/kills.py $E/e527b/dekaf-protocol $E/e527b/otel-sdk \
  $E/e527c/superlinq $E/e527/lunr $E/e527/shouldly $E/e527/cake > experiments/E527_ExprIncrement/results/kills.txt
