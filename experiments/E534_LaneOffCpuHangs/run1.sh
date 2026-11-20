#!/usr/bin/env bash
# usage: run1.sh <target> <label> <limit_s> [extra mutato args...]; env AUTOPSY=1 for dumps, NOPROBE=1 for no schedstat
set -uo pipefail
S=$HOME/.cache/t3/profile-lane-offcpu-hangs
M=/home/stu/realworld/tools/mutato-90f8dc62d/mutato
W=/home/stu/.t3/worktrees/mutato/t3-profile-lane-offcpu--1ce64848d786dabe
t=$1; l=$2; lim=$3; shift 3
export PERF_DIR=$S M
if [ "${NOPROBE:-0}" = 1 ]; then unset MUTATO_SCHEDSTAT; else export MUTATO_SCHEDSTAT=$S/runs/$l.sched.csv; fi
if [ "${AUTOPSY:-0}" = 1 ]; then mkdir -p $S/autopsy/$l; export MUTATO_HANG_AUTOPSY=$S/autopsy/$l; fi
export MUTATO_DOTNET_DUMP=$S/tools/dotnet-dump
export TMPDIR=$S/tmp; mkdir -p $TMPDIR
echo "== $l start $(date +%T) load: $(cut -d' ' -f1-3 /proc/loadavg)"
flock -o $HOME/.cache/perf-timing.lock timeout -k 30 $lim $W/scripts/realworld/perf-run.sh $t $l -- --no-reuse "$@"
rc=$?; echo "== $l rc=$rc end $(date +%T)"; exit $rc
