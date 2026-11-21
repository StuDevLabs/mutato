#!/usr/bin/env bash
# usage: run1.sh <variant: ctl|grd|gv2|wv|aut> <target> <label> <limit_s> [extra mutato args...]
# One perf-run.sh pass under the shared timing lock. Each variant has its own PERF_DIR (own clones,
# so the instrument caches of the two binaries never meet).
set -uo pipefail
S=$HOME/.cache/t3/coop-guard-gaps
here=$(cd "$(dirname "$0")" && pwd)
v=$1; t=$2; l=$3; lim=$4; shift 4
case $v in
  ctl) M=$HOME/realworld/tools/mutato-2ec6599c6/mutato ;;
  grd) M=$HOME/realworld/tools/mutato-60c951482/mutato ;;
  gv2) M=$HOME/realworld/tools/mutato-d36982b79/mutato ;;  # guard v2 (599b8eaf2 lost a cancelled task's exception: gv2-bad)
  wv) M=$HOME/realworld/tools/mutato-bee917007/mutato ;;
  aut) # the guard plus E534's hang-autopsy probe (branch t3/coop-guard-gaps-autopsy)
    M=$HOME/realworld/tools/mutato-9783418a6/mutato
    mkdir -p "$S/autopsy/$l"
    export MUTATO_HANG_AUTOPSY=$S/autopsy/$l MUTATO_DOTNET_DUMP=$HOME/.cache/t3/profile-lane-offcpu-hangs/tools/dotnet-dump ;;
  *) M=${M:?set M for variant $v} ;;
esac
export PERF_DIR=$S/$v M
export TMPDIR=$S/tmp; mkdir -p "$TMPDIR"
# Kevlar's Queued_Reservations_Are_Scheduled_In_Order can hang the unmutated coverage pass (a
# FakeTimeProvider.Advance that lands before the queued delay is registered; mutato's coverage pass
# widens that window to about 30% of runs), and a timing test can turn the baseline red: retry such a run.
for attempt in 1 2 3; do
  echo "== $v/$l start $(date +%T) load: $(cut -d' ' -f1-3 /proc/loadavg) attempt $attempt"
  flock -o "$HOME/.cache/perf-timing.lock" timeout -k 30 "$lim" \
    "$here/../../scripts/realworld/perf-run.sh" "$t" "$l" -- --no-reuse "$@"
  rc=$?; echo "== $v/$l rc=$rc end $(date +%T)"
  grep -qE "coverage pass hung|baseline NOT green" "$PERF_DIR/runs/$l.log" 2>/dev/null || break
  cp "$PERF_DIR/runs/$l.log" "$PERF_DIR/runs/$l.hung$attempt.log"
done
exit $rc
