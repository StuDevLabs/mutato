#!/bin/bash
# Null handling A/B (#413, --null-handling) through the corpus harness's batch mode
# (scripts/corpus-ab/batch.sh): run A instruments with the flag off, run B scores with it on,
# per target. The new set is category NullHandling. Any lost mutant in a pre-existing category
# is a backstop revert and fails the check.
#
#   experiments/E413_NullHandling/run.sh [out-dir] [gated commit]
#
# Targets (scripts/corpus-ab/targets.tsv): lunr, shouldly, cake; otel-api held out (not read
# while the refusals were written). Results: results/<target>.txt and .survivors.tsv.
# Evidence: docs/wayfinder/NULL-HANDLING.md.
set -euo pipefail
OUT=${1:-$HOME/.cache/corpus-ab/e413}
AT=${2:-616fdd6}
ROOT=$(cd "$(dirname "$0")/../.." && pwd)
exec job run t3-bbbdd6e9-e413 --mem 8G -- "$ROOT/scripts/corpus-ab/batch.sh" "$OUT" \
  lunr,shouldly,cake,otel-api --at "$AT" --null-handling
