#!/usr/bin/env bash
W=$HOME/.cache/deterministic-fuel-budgets-spike
for r in 1 2; do $W/bl.sh main off bl-main-$r; $W/bl.sh spike observe bl-obs-$r; $W/bl.sh spike off bl-off-$r; done
