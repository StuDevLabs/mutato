#!/bin/bash
# The #1026 measurement, as run: --bare-if-conditions (the bare-bool `if` and `if`/`else`
# slice of --force-conditionals, gated) on the #453 targets (Html2Markdown, LunrCore, Shouldly,
# Cake.Core), Polly.Core (the issue's motivating target: Stryker's negate-condition mutants
# there have no mutato counterpart) and OpenTelemetry.Api, held out (no forcing run had used
# it). afd6925e is this PR's first (gated) commit as measured, before any rebase. Symbols read
# `force if true (bare)` / `force if-else false (bare)`, so analysis.txt splits by direction and
# by else. Raw output lands in ~/.cache/corpus-ab/e1026/<target>/; results/ keeps each target's
# analysis.txt and survivors.tsv.
job run e1026-measure --mem 9G -- flock -o $HOME/.cache/perf-timing.lock \
  scripts/corpus-ab/batch.sh ~/.cache/corpus-ab/e1026 h2m,lunr,shouldly,cake,polly,otel-api \
  --at afd6925e --bare-if-conditions
# The split by sub-shape with every new survivor listed (results/pool.txt), and by condition class
# (results/classes.txt):
python3 -I experiments/E1026_BareIfConditions/pool.py ~/.cache/corpus-ab/e1026 h2m lunr shouldly cake polly otel-api
python3 -I experiments/E1026_BareIfConditions/classes.py ~/.cache/corpus-ab/e1026 h2m lunr shouldly cake polly otel-api
