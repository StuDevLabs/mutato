#!/bin/bash
# The #1000 measurement, as run: --wide-comparisons and --pattern-bounds (the gates as they
# stood before the default-on commit) on four scripts/corpus-ab targets. Shouldly is held out:
# nothing in the operator was tuned on it. bba6f6fd is this PR's first (gated) commit as
# measured, before any rebase. The symbols carry the operand family ([time], [enum], [numeric?],
# [user], ...) and pattern bounds read `is >=  ->  is >`, so analysis.txt splits the parts.
# Raw output landed in ~/.cache/corpus-ab/e1000/<target>/; results/ keeps each target's
# analysis.txt and survivors.tsv.
job run fix-1000-measure --mem 9G -- flock -o $HOME/.cache/perf-timing.lock \
  scripts/corpus-ab/batch.sh ~/.cache/corpus-ab/e1000 justsaying,polly,cake,shouldly \
  --at bba6f6fd --wide-comparisons --pattern-bounds
# 2. After the Return fix (5e61c2e4, which only keeps Return's `!(e)` where the operands are lifted
#    or the swap doesn't bind): Humanizer scoped to its relational-pattern-dense files (the
#    humanizer-bounds row, new here), and JustSaying again with its timing-flaky ChannelsTests
#    class left out (its baseline failed both tries in batch 1:
#    results/justsaying.at-bba6f6fd.baseline-red.log).
job run fix-1000-measure2 --mem 10G -- flock -o $HOME/.cache/perf-timing.lock bash -c '
  scripts/corpus-ab/batch.sh --force ~/.cache/corpus-ab/e1000b humanizer-bounds \
    --at 5e61c2e4 --wide-comparisons --pattern-bounds
  scripts/corpus-ab/batch.sh ~/.cache/corpus-ab/e1000b justsaying \
    --at 5e61c2e4 --wide-comparisons --pattern-bounds \
    -- --exclude-test-class JustSaying.UnitTests.Messaging.Channels.ChannelsTests'
# 3. The split by part, beside the shipped numeric row in the same runs (results/boundary.txt),
#    and the kills by cause (results/kills.txt):
python3 experiments/E1000_WideComparisons/boundary.py ~/.cache/corpus-ab/e1000/{polly,cake,shouldly} \
  ~/.cache/corpus-ab/e1000b/{humanizer-bounds,justsaying}
python3 experiments/E527_ExprIncrement/kills.py ~/.cache/corpus-ab/e1000/{polly,cake,shouldly} \
  ~/.cache/corpus-ab/e1000b/{humanizer-bounds,justsaying}
