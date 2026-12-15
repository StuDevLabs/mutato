#!/usr/bin/env bash
# Baseline-only Humanizer, screened and plain interleaved: is the screened baseline's red a flake?
W=$HOME/.cache/infection-screen-spike; M=$(cat $W/tool-path); cd $W/clones/humanizer || exit 1
export DOTNET_CLI_TELEMETRY_OPTOUT=1
for i in 1 2 3; do for mode in 1 plain; do
  if [ $mode = plain ]; then unset MUTATO_SCREEN; else export MUTATO_SCREEN=1; fi
  flock -o $HOME/.cache/perf-timing.lock $M --plain --no-history --baseline-only --exclude-test-class Humanizer.Tests.Localisation.si.SinhalaLocaleParityTests > $W/runs/hum-base-$mode-$i.log 2>&1
  echo "$mode $i exit=$? $(grep -o 'baseline NOT green[^—]*' $W/runs/hum-base-$mode-$i.log | head -1) $(grep -A6 'first failures' $W/runs/hum-base-$mode-$i.log | grep -o '^\[.*\]   [A-Za-z_]* ' | awk '{print $2}' | sort -u | tr '\n' ' ')"
done; done
