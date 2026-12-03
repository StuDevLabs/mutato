#!/bin/bash
# semver before/after #764: the sweep build vs this branch, no history, private cache.
# Env: SEMVER (a clone of semver at 4e10217), TOOLS (holds mutato-<build>/mutato), OUT, BEFORE, AFTER.
set -uo pipefail
SEMVER=${SEMVER:-$HOME/.cache/fix-764/semver}
TOOLS=${TOOLS:-$HOME/realworld/tools}
O=${OUT:-$HOME/.cache/fix-764/runs}
export MUTATO_CACHE_DIR=$HOME/.cache/fix-764/mutato-cache DOTNET_ROLL_FORWARD=Major TMPDIR=$HOME/.cache/fix-764/tmp
mkdir -p "$TMPDIR" "$O"
cd "$SEMVER" || exit 1
for b in ${BEFORE:-d52fec6a1} ${AFTER:-2a947f73a}; do
  echo "## semver $b $(date -Is)"
  rm -f "$O/semver-$b.json"
  /usr/bin/time -v -o "$O/semver-$b.time" "$TOOLS/mutato-$b/mutato" --plain --no-history --json "$O/semver-$b.json" \
    --exclude-test-class FrameworkCharacterizationTests > "$O/semver-$b.log" 2>&1
  rc=$?
  echo "## exit $rc $(grep Elapsed "$O/semver-$b.time")"
  tail -15 "$O/semver-$b.log"
  # mutato exits 2 when survivors exist; anything else is a failed run.
  if [ $rc -ne 0 ] && [ $rc -ne 2 ]; then echo "semver $b failed (exit $rc)" >&2; exit 1; fi
  [ -s "$O/semver-$b.json" ] || { echo "semver $b wrote no report" >&2; exit 1; }
done
