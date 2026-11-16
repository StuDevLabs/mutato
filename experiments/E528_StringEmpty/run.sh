#!/bin/bash
# #528 A/B: --string-empty measured through scripts/corpus-ab batch mode, at the gated commit.
# Run A instruments with the flag off, run B scores with it on; a lost mutant in a
# pre-existing category is a backstop revert and fails the check.
#   experiments/E528_StringEmpty/run.sh [named|heldout]
# Named targets: the densest string.Empty users in targets.tsv, plus Dekaf, whose 2026-11-15
# Stryker benchmark raised the ticket. h2m is held out: it ran only after the named batch
# settled the operator's refusals.
set -euo pipefail
cd "$(dirname "$0")/../.."
AT=7741251
case ${1:-named} in
  named)   job run e528 --mem 8G -- scripts/corpus-ab/batch.sh ~/.cache/corpus-ab/e528 \
             cake,shouldly,otel-api,dekaf --at $AT --string-empty ;;
  # dekaf failed in the first named batch on a harness bug (a Release catalog is
  # mutants.Release.json, #389); fixed in run.sh and re-run alone.
  dekaf)   job run e528-dekaf --mem 8G -- scripts/corpus-ab/batch.sh ~/.cache/corpus-ab/e528 \
             dekaf --at $AT --string-empty ;;
  heldout) job run e528-h2m --mem 8G -- scripts/corpus-ab/batch.sh ~/.cache/corpus-ab/e528-h2m \
             h2m --at $AT --string-empty ;;
esac
