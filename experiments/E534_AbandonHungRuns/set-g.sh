#!/usr/bin/env bash
# Abandon on vs off on main with the await guard (#542), interleaved.
S=$HOME/.cache/t3/abandon-hung-runs
W=/home/stu/.t3/worktrees/mutato/t3-abandon-hung-runs-0d9f6035df33a2b8
(cd $W && dotnet test --project tests/Engine.Tests 2>&1 | tee $S/logs/engine-g.log | tail -5)
for x in off:g-off-1 on:g-on-1 off:g-off-2 on:g-on-2 off:g-off-3 on:g-on-3; do
  $S/try.sh kevlar ${x#*:} 1500 ${x%%:*} || $S/try.sh kevlar ${x#*:}c 1500 ${x%%:*}
done
