#!/usr/bin/env bash
# Cost and savings on this tool: plain, screen and skip interleaved per suite (screen-1 is the screens job's run).
W=$HOME/.cache/infection-screen-spike
for s in "$@"; do
  $W/run.sh plain $s 1
  $W/run.sh skip $s n1
  $W/run.sh screen $s 2
  $W/run.sh plain $s 2
done
