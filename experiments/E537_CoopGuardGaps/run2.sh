#!/usr/bin/env bash
# usage: run2.sh <variant: c2|g2|g3> <target> <label> <limit_s> [extra mutato args...]
# The merge-ready remeasure (#540): run1.sh's pass on current main (c2) against the gated branch
# (g2), each with its own clones under ~/.cache/t3/coop-guard-gaps-ready. Kevlar's clones are copies
# of the cold-probe measurement clone (soft-reset to the pinned sha) that skip the two tests that
# hang or go red under load (Queued_Reservations_Are_Scheduled_In_Order,
# Concurrent_Callers_Admit_Only_Burst_And_Queue_Capacity).
set -uo pipefail
S=$HOME/.cache/t3/coop-guard-gaps-ready
here=$(cd "$(dirname "$0")" && pwd)
v=$1; t=$2; l=$3; lim=$4; shift 4
case $v in
  c2) M=$HOME/realworld/tools/mutato-0fe7799ea/mutato ;;  # origin/main: #536 cold probe + #543 dedup weave
  g2) M=$HOME/realworld/tools/mutato-b71b9a6da/mutato ;;  # this branch, gated, default-on
  g3) M=$HOME/realworld/tools/mutato-dc28a26ae/mutato ;;  # after the review fixes (GuardSync, run-owned counts)
  *) echo "unknown variant $v" >&2; exit 64 ;;
esac
export PERF_DIR=$S/$v M
export TMPDIR=$S/tmp; mkdir -p "$TMPDIR"
for attempt in 1 2 3; do
  echo "== $v/$l start $(date +%T) load: $(cut -d' ' -f1-3 /proc/loadavg) attempt $attempt"
  flock -o "$HOME/.cache/perf-timing.lock" timeout -k 30 "$lim" \
    "$here/../../scripts/realworld/perf-run.sh" "$t" "$l" -- --no-reuse "$@"
  rc=$?; echo "== $v/$l rc=$rc end $(date +%T)"
  grep -qE "coverage pass hung|baseline NOT green" "$PERF_DIR/runs/$l.log" 2>/dev/null || break
  cp "$PERF_DIR/runs/$l.log" "$PERF_DIR/runs/$l.hung$attempt.log"
done
exit $rc
