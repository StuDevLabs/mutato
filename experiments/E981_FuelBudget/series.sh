#!/usr/bin/env bash
# usage: series.sh "<tool> <fuel> <suite> <label> [burn]" ...
W=$HOME/.cache/deterministic-fuel-budgets-spike
for spec in "$@"; do
  echo "=== $spec $(date -Is)"
  $W/run.sh $spec
done
