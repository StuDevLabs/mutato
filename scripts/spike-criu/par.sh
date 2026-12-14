#!/usr/bin/env bash
# par.sh [suite...]: K=8 cold reads at once, as mutato's cold phase runs them: restores of ONE parked-cold pre-JIT image
# (each in its own pid namespace) against mutato's own cold one-shots, over the same mutants. Under the timing lock.
set -uo pipefail
H=$(cd "$(dirname "$0")" && pwd)/criu_harness.py
S=$HOME/.cache/criu-warm-worker-restore-spike
for suite in "$@"; do
  for arm in "cold" "restorecold --prejit"; do
    label=par-$suite-$(echo "$arm" | tr -d ' -')
    [ -f "$S/runs/$label.summary.json" ] || flock -o "$HOME/.cache/perf-timing.lock" timeout -k 30 1800 \
      python3 -I "$H" par "$suite" --arm $arm --k 8 --label "$label" --mutant-file "$S/runs/$suite.mutants"
  done
done
