#!/usr/bin/env bash
# usage: run3.sh <arm> <target> <label> <limit_s> [extra mutato args...]
# One perf-run.sh --no-reuse pass under the timing lock, for the guard follow-ups (E544). Each arm has
# its own clones under ~/.cache/t3/guard-followups/<arm>; Kevlar's are copies of the E537 measurement
# clone (pinned sha, the two load-flaky tests skipped). Arms:
#   ctl  origin/main fb21e0c (the await guard merged, default-on)
#   d    prototype 399e648: guard kills kept out of the drift watch
#   dp   d + the parked-guard early overstay (300 ms in, parked 200 ms, 50 ms watchdog tick)
#   df   d + a plain 300 ms early overstay for floor-budget tests (no parked condition)
#   s    prototype b3c6638: only survivors feed the drift watch (kills bail, so their elapsed isn't pace)
#   r    prototype 11a8925: lane memory reserved only for cold runs past the probe (running or awaiting admission)
#   pc   the PR branch 77dfdcf (parked overstay + guard kills out of the drift watch), knobs at defaults
#   pon / poff  the PR build on ONE shared clone (dir 'pshared'), --no-history, parked overstay on / off
#               (MUTATO_PARKED_OVERSTAY=0): same binary and same test order, so only the rule differs
#   snap 7a62c13 (branch t3/snapshot-controls-parallel): snapshot controls for different files run side by side
#   w24  origin/main at -w 24
set -uo pipefail
S=$HOME/.cache/t3/guard-followups
here=$(cd "$(dirname "$0")" && pwd)
a=$1; t=$2; l=$3; lim=$4; shift 4
CTL=$HOME/realworld/tools/mutato-fb21e0c9a/mutato
PROTO=$HOME/realworld/tools/mutato-399e64816/mutato
PROTO2=$HOME/realworld/tools/mutato-b3c663808-dirty-8f1dd2e0/mutato
PROTO3=$HOME/realworld/tools/mutato-11a89255a-dirty-1ec64868/mutato
PR=$HOME/realworld/tools/mutato-77dfdcf76/mutato
SNAP=$HOME/realworld/tools/mutato-7a62c13d1/mutato
extra=()
dir=
unset MUTATO_PARKED_OVERSTAY MUTATO_COLD_RESERVE_PENDING MUTATO_DRIFT_SURVIVORS_ONLY MUTATO_DRIFT_SKIP_GUARD MUTATO_PARK_EARLY_MS MUTATO_PARK_MIN_MS MUTATO_WD_TICK_MS MUTATO_PARK_LOG
case $a in
  ctl) M=$CTL ;;
  w24) M=$CTL; extra=(-w 24) ;;
  s)   M=$PROTO2; export MUTATO_DRIFT_SURVIVORS_ONLY=1 ;;
  r)   M=$PROTO3; export MUTATO_COLD_RESERVE_PENDING=claimed ;;
  pc)  M=$PR ;;
  snap) M=$SNAP ;;
  pon)  M=$PR; dir=pshared; extra=(--no-history) ;;
  poff) M=$PR; dir=pshared; extra=(--no-history); export MUTATO_PARKED_OVERSTAY=0 ;;
  d)   M=$PROTO; export MUTATO_DRIFT_SKIP_GUARD=1 ;;
  dp)  M=$PROTO; export MUTATO_DRIFT_SKIP_GUARD=1 MUTATO_PARK_EARLY_MS=300 MUTATO_PARK_MIN_MS=200 MUTATO_WD_TICK_MS=50 ;;
  df)  M=$PROTO; export MUTATO_DRIFT_SKIP_GUARD=1 MUTATO_PARK_EARLY_MS=300 MUTATO_PARK_MIN_MS=-1 MUTATO_WD_TICK_MS=50 ;;
  *) echo "unknown arm $a" >&2; exit 64 ;;
esac
export PERF_DIR=$S/${dir:-$a} M
export TMPDIR=$S/tmp; mkdir -p "$TMPDIR" "$PERF_DIR/runs"
if [ "$t" = kevlar ] && [ ! -d "$PERF_DIR/clones/kevlar" ]; then
  mkdir -p "$PERF_DIR/clones"
  # Without the prepared clone, perf-run.sh would fetch a plain one that runs the two load-flaky tests. A copy that
  # fails part-way is removed, so the next run doesn't take the partial directory for a clone.
  cp -a "$HOME/.cache/t3/coop-guard-gaps-ready/c2/clones/kevlar" "$PERF_DIR/clones/kevlar" \
    || { rm -rf "$PERF_DIR/clones/kevlar"; echo "cannot copy the prepared Kevlar clone" >&2; exit 66; }
fi
for attempt in 1 2 3; do
  case $a in dp|df) export MUTATO_PARK_LOG=$PERF_DIR/runs/$l.park; rm -f "$MUTATO_PARK_LOG" ;; esac
  echo "== $a/$l start $(date +%T) load: $(cut -d' ' -f1-3 /proc/loadavg) attempt $attempt"
  flock -o "$HOME/.cache/perf-timing.lock" timeout -k 30 "$lim" \
    "$here/../../scripts/realworld/perf-run.sh" "$t" "$l" -- --no-reuse "${extra[@]}" "$@"
  rc=$?; echo "== $a/$l rc=$rc end $(date +%T) load: $(cut -d' ' -f1-3 /proc/loadavg)"
  grep -qE "coverage pass hung|baseline NOT green" "$PERF_DIR/runs/$l.log" 2>/dev/null || break
  cp "$PERF_DIR/runs/$l.log" "$PERF_DIR/runs/$l.hung$attempt.log"
done
exit $rc
