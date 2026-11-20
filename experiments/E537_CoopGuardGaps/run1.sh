#!/usr/bin/env bash
# usage: run1.sh <variant: ctl|grd|...> <target> <label> <limit_s> [extra mutato args...]
# One perf-run.sh pass under the shared timing lock. Each variant has its own PERF_DIR (own clones,
# so the instrument caches of the two binaries never meet).
set -uo pipefail
S=$HOME/.cache/t3/coop-guard-gaps
here=$(cd "$(dirname "$0")" && pwd)
v=$1; t=$2; l=$3; lim=$4; shift 4
case $v in
  ctl) M=$HOME/realworld/tools/mutato-2ec6599c6/mutato ;;
  grd) M=$HOME/realworld/tools/mutato-60c951482/mutato ;;
  *) M=${M:?set M for variant $v} ;;
esac
export PERF_DIR=$S/$v M
export TMPDIR=$S/tmp; mkdir -p "$TMPDIR"
echo "== $v/$l start $(date +%T) load: $(cut -d' ' -f1-3 /proc/loadavg)"
flock -o "$HOME/.cache/perf-timing.lock" timeout -k 30 "$lim" \
  "$here/../../scripts/realworld/perf-run.sh" "$t" "$l" -- --no-reuse "$@"
rc=$?; echo "== $v/$l rc=$rc end $(date +%T)"; exit $rc
