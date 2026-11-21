#!/usr/bin/env bash
# Swap test: d's env in dp's clone and dp's env in d's clone (Polly), plus proto binary with no knobs in d's clone.
set -u
H=/home/stu/.t3/worktrees/mutato/t3-guard-followups-7e81050e11d061e3
P=$HOME/realworld/tools/mutato-399e64816/mutato
rc=0
one() { # dir label env...
  local dir=$1 label=$2 status; shift 2
  env -u MUTATO_PARK_EARLY_MS -u MUTATO_WD_TICK_MS -u MUTATO_DRIFT_SKIP_GUARD "$@" PERF_DIR=$HOME/.cache/t3/guard-followups/$dir M=$P TMPDIR=$HOME/.cache/t3/guard-followups/tmp \
    flock -o $HOME/.cache/perf-timing.lock timeout -k 30 600 $H/scripts/realworld/perf-run.sh polly $label -- --no-reuse
  status=$?
  [ "$status" -eq 0 ] || rc=1
  grep -h "hangs" $HOME/.cache/t3/guard-followups/$dir/runs/$label.log
}
one dp xd-in-dp MUTATO_DRIFT_SKIP_GUARD=1
one d xdp-in-d MUTATO_DRIFT_SKIP_GUARD=1 MUTATO_PARK_EARLY_MS=300 MUTATO_PARK_MIN_MS=200 MUTATO_WD_TICK_MS=50
one d xnone-in-d
one d xtick-in-d MUTATO_WD_TICK_MS=50
exit $rc
