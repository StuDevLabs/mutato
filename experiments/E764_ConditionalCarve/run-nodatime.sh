#!/bin/bash
# NodaTime catalog with #764: --baseline-only writes src/NodaTime/obj/mutato/mutants.json.
# Env: NODATIME (a clone of the sweep-1201-gt NodaTime), MUTATO (the after build), OUT.
set -uo pipefail
NODATIME=${NODATIME:-$HOME/.cache/fix-764/NodaTime}
MUTATO=${MUTATO:-$HOME/realworld/tools/mutato-2a947f73a/mutato}
O=${OUT:-$HOME/.cache/fix-764/runs}
export MUTATO_CACHE_DIR=$HOME/.cache/fix-764/mutato-cache TMPDIR=$HOME/.cache/fix-764/tmp
mkdir -p "$TMPDIR" "$O"
cd "$NODATIME" || exit 1
rm -f src/NodaTime/obj/mutato/mutants.json "$O/noda-after-mutants.json"
/usr/bin/time -v -o "$O/noda-after.time" "$MUTATO" --plain --no-history --baseline-only > "$O/noda-after.log" 2>&1
rc=$?
echo "## exit $rc $(grep Elapsed "$O/noda-after.time")"
tail -15 "$O/noda-after.log"
[ $rc -eq 0 ] || { echo "baseline-only failed (exit $rc)" >&2; exit 1; }
cp src/NodaTime/obj/mutato/mutants.json "$O/noda-after-mutants.json" || exit 1
