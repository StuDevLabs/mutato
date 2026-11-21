#!/usr/bin/env bash
# The guard's inert cost: the unmutated Kevlar suite run directly from the control's instrumented
# build and from the guard's (no mutant active, recording off), alternating, five times each.
S=$HOME/.cache/t3/coop-guard-gaps
mkdir -p "$S/tax"
for i in 1 2 3 4 5; do for v in ctl grd; do
  cd "$S/$v/clones/kevlar/tests/Kevlar.Tests/bin/mutato-release_net10.0" || exit 1
  echo "== $v-$i start $(date +%T) load: $(cut -d' ' -f1-3 /proc/loadavg)"
  flock -o "$HOME/.cache/perf-timing.lock" timeout -k 30 600 /usr/bin/time -v -o "$S/tax/$v-$i.time" ./Kevlar.Tests > "$S/tax/$v-$i.log" 2>&1
  echo "== $v-$i rc=$? $(grep -E 'Elapsed|User time|System time' "$S/tax/$v-$i.time" | awk -F': ' '{printf "%s ",$2}') $(grep -iE 'total:|failed:|succeeded:' "$S/tax/$v-$i.log" | tr '\n' ' ')"
done; done
