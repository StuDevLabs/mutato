#!/usr/bin/env bash
# Measurement 3: unmutated Kevlar suite, plain Kevlar.dll vs instrumented (no mutant active, recording off).
S=$HOME/.cache/t3/profile-lane-offcpu-hangs
for i in 1 2 3 4 5; do for v in plain inst; do
  [ $v = plain ] && cd $S/clones/kevlar/artifacts/bin/Kevlar.Tests/release_net10.0 || cd $S/clones/kevlar/tests/Kevlar.Tests/bin/mutato-release_net10.0
  echo "== $v-$i start $(date +%T) load: $(cut -d' ' -f1-3 /proc/loadavg)"
  flock -o $HOME/.cache/perf-timing.lock timeout -k 30 600 /usr/bin/time -v -o $S/tax/$v-$i.time ./Kevlar.Tests > $S/tax/$v-$i.log 2>&1
  echo "== $v-$i rc=$? $(grep -E 'Elapsed|User time|System time' $S/tax/$v-$i.time | awk -F': ' '{printf "%s ",$2}') $(grep -iE 'total:|failed:|succeeded:' $S/tax/$v-$i.log | tr '\n' ' ')"
done; done
