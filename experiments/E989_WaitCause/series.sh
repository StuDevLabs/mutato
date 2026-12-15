#!/usr/bin/env bash
W=$HOME/.cache/wait-cause-spike
for spec in "$@"; do
  IFS=: read mode suite label burn <<<"$spec"
  echo "=== $(date -Is) $label"
  $W/run.sh $mode $suite $label ${burn:-0}
done
