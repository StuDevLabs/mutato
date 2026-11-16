#!/bin/bash
# Corpus A/B harness for any gated flag, or for a run against a saved control (#408).
# Generalises experiments/E41_AssignmentRemoval; README.md next to this file says how to
# read the output.
#
#   run.sh flag    <clone> <out> <gated flag>... -- <mutato args…>
#   run.sh capture <clone> <out> -- <mutato args…>
#   run.sh control <clone> <out> <control dir> -- <mutato args…>
#
# flag:    run A instruments with the flag(s) OFF (--baseline-only, no scoring) and keeps its
#          catalog as the per-file count control; run B scores with the flag(s) ON and keeps
#          catalog + Stryker JSON. analyse.py compares B's new mutants against B's shipped
#          ones, and A against B per file and category.
# capture: one scored run, saved as <out>/{catalog,report}.json — a control for later.
# control: capture into <out>, then diff it per file and category against <control dir>
#          (another capture). Two CLI builds: CLI=<old> capture, then CLI=<new> control.
#
# CLI defaults to this checkout's Debug build (build it first). Standing rule: the
# target's own suite must be green on this machine FIRST.
set -euo pipefail
usage() { sed -n '6,8p' "$0" | sed 's/^# *//' >&2; exit 2; }
[ $# -ge 3 ] || usage
MODE=$1; CLONE=$2; OUT=$3; shift 3
CONTROL=; FLAGS=()
case $MODE in
  flag)    while [ $# -gt 0 ] && [ "$1" != -- ]; do FLAGS+=("$1"); shift; done
           [ ${#FLAGS[@]} -gt 0 ] || { echo "flag: name at least one gated flag before --" >&2; exit 2; } ;;
  capture) ;;
  control) [ $# -gt 0 ] && [ "$1" != -- ] || usage; CONTROL=$1; shift ;;
  *)       usage ;;
esac
[ "${1:-}" = -- ] || usage
shift
for a in "$@"; do
  # --shared-output keeps the catalog in a per-run temp file this script cannot find. This
  # catches the flag before any run is spent; run() catches it arriving from a config file.
  [ "$a" != --shared-output ] || { echo "--shared-output is not supported: the catalog must persist in obj/mutato" >&2; exit 2; }
done

# Everything below runs with the CLONE as its working directory, and the CLI writes its
# report there too, so resolve every path to ABSOLUTE before changing directory.
HERE=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
mkdir -p "$OUT"
OUT=$(cd "$OUT" && pwd); CLONE=$(cd "$CLONE" && pwd)
[ -z "$CONTROL" ] || CONTROL=$(cd "$CONTROL" && pwd)
CLI=${CLI:-"dotnet run --project $(cd "$HERE/../.." && pwd)/src/Mutato.Cli -c Debug --no-build --"}
cd "$CLONE"

# A non-Debug configuration writes its catalog as mutants.<cfg>.json beside Debug's (#389).
catalogs() { find . \( -path '*/obj/mutato/mutants.json' -o -path '*/obj/mutato/mutants.*.json' \); }

# The catalog the run just wrote. run() deletes every persisted catalog in the clone first,
# so exactly one must exist now, in the mutated project's obj/mutato. Picking among several
# (newest, first found) could copy another project's stale catalog: a run that reuses its
# cache leaves its own catalog's timestamp alone, so another one can be newer.
catalog() {
  local all n
  all=$(catalogs)
  n=$(printf '%s' "$all" | grep -c . || true)
  [ "$n" -eq 1 ] || { echo "expected exactly one fresh obj/mutato/mutants[.<cfg>].json under $CLONE, found $n:" $all >&2; exit 1; }
  cp "$all" "$1"
}

# run <label> <mutato args…>: one CLI run, log to $OUT/<label>.log, fail loudly. Exit 2
# is not a failure: it is mutato's CI gate for "survivors exist", which a scored run has.
# Deleting the persisted catalogs first costs one forced re-instrumentation (the CLI only
# reuses a build when its catalog exists) and makes catalog() unambiguous.
run() {
  local label=$1 rc=0; shift
  catalogs | while IFS= read -r c; do rm -f "$c"; done
  echo "$label: $CLI $*" >&2
  $CLI "$@" --plain > "$OUT/$label.log" 2>&1 || rc=$?
  [ $rc -eq 0 ] || [ $rc -eq 2 ] || { echo "run $label failed (exit $rc):" >&2; tail -5 "$OUT/$label.log" >&2; exit 1; }
  # The CLI announces the RESOLVED setting, so this also catches shared-output = true in
  # .mutato/config.json or the legacy config, which the argument check above cannot see.
  ! grep -q '^  ! --shared-output:' "$OUT/$label.log" \
    || { echo "run $label resolved --shared-output (from a config file?): its catalog is a temp file, so the run cannot be measured" >&2; exit 1; }
}

case $MODE in
  flag)
    run A "$@" --baseline-only
    catalog "$OUT/A.catalog.json"
    run B "$@" "${FLAGS[@]}" --json "$OUT/B.report.json" --html "$OUT/B.report.html"
    catalog "$OUT/B.catalog.json"
    python3 "$HERE/analyse.py" flag "$OUT/A.catalog.json" "$OUT/B.catalog.json" "$OUT/B.report.json" \
      --survivors-tsv "$OUT/survivors.tsv" | tee "$OUT/analysis.txt" ;;
  capture|control)
    run "$MODE" "$@" --json "$OUT/report.json" --html "$OUT/report.html"
    catalog "$OUT/catalog.json"
    if [ "$MODE" = control ]; then
      # The ${a[@]+…} form: an empty array is "unbound" under set -u in macOS's bash 3.2.
      CONTROL_REPORT=(); [ ! -f "$CONTROL/report.json" ] || CONTROL_REPORT=(--control-report "$CONTROL/report.json")
      python3 "$HERE/analyse.py" diff "$CONTROL/catalog.json" "$OUT/catalog.json" ${CONTROL_REPORT[@]+"${CONTROL_REPORT[@]}"} \
        --run-report "$OUT/report.json" | tee "$OUT/analysis.txt"
    fi ;;
esac
