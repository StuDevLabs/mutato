#!/usr/bin/env bash
W=$HOME/.cache/infection-screen-spike
for s in "$@"; do $W/run.sh screen $s 1; done
