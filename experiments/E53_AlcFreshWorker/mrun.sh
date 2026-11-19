#!/usr/bin/env bash
# mrun.sh <label> <clone> <limit-s> -- <mutato args>   (one timed mutato run under the shared lock)
S=$HOME/.cache/t3/alc-fresh-worker-spike; label=$1; clone=$2; limit=$3; shift 4
O=$S/runs; export MUTATO_VERDICT_LOG=$O/$label.verdicts; rm -f $MUTATO_VERDICT_LOG
cd "$S/clones/$clone" || exit 99
flock -o $HOME/.cache/perf-timing.lock timeout -k 30 $limit /usr/bin/time -v -o "$O/$label.time" \
  dotnet exec $S/cli/Mutato.Cli.dll --plain --json "$O/$label.json" --html "$O/$label.html" "$@" > "$O/$label.log" 2>&1
echo "$label rc=$? $(grep -E 'Elapsed|User time|System time' "$O/$label.time" | sed 's/^\s*//; s/(.*)//' | tr '\n' ' ')"
