#!/usr/bin/env bash
# One timed mutato pass over a pinned target, for docs/PERFORMANCE-PLAN.md.
#
#   M=$(scripts/realworld/install-mutato.sh)
#   M=$M scripts/realworld/perf-run.sh <target> <label> [-- <extra mutato args>]
#
# Clones <target> from perf-targets.tsv at its pinned commit, if it isn't there yet, and writes
# <label>.{log,time,json,html,trace.jsonl,cpu.csv} under $PERF_DIR/runs (default ~/.cache/perf-trials).
# PERF_TRACE=off leaves the run trace off, which is what measuring the trace's own cost needs, and what
# a mutato older than the trace ignores either way.
# Exits non-zero when mutato gives no result (exit 1). Exit 2 only means survivors under a threshold.
# Run it under `job`: see docs/agents/stryker-trial.md.
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
target=${1:?usage: perf-run.sh <target> <label> [-- <extra mutato args>]}
label=${2:?usage: perf-run.sh <target> <label> [-- <extra mutato args>]}
shift 2
if [ "${1:-}" = "--" ]; then shift; fi
: "${M:?set M to a mutato binary: M=\$(scripts/realworld/install-mutato.sh)}"

base=${PERF_DIR:-$HOME/.cache/perf-trials}
out=$base/runs
mkdir -p "$out" "$base/clones"

row=$(awk -F'\t' -v t="$target" '$1 == t { print; found = 1 } END { exit !found }' "$here/perf-targets.tsv") \
  || { echo "unknown target: $target (see perf-targets.tsv)" >&2; exit 64; }
IFS=$'\t' read -r _ repo sha dir args envs prebuild <<< "$row"

clone=$base/clones/$target
if [ ! -d "$clone/.git" ]; then
  git clone -q "$repo" "$clone"
  git -C "$clone" checkout -q "$sha"
  if [ "$prebuild" != "-" ]; then
    (cd "$clone/$dir" && bash -c "$prebuild")
  fi
fi
[ "$(git -C "$clone" rev-parse HEAD)" = "$(git -C "$clone" rev-parse "$sha")" ] \
  || { echo "$clone is not at $sha" >&2; exit 65; }

if [ "$envs" != "-" ]; then
  export "${envs//\{clone\}/$clone}"
fi
export DOTNET_CLI_TELEMETRY_OPTOUT=1
# A legacy run under this label may have left a verdict log, which perf-table.py --cost would read as
# this run's timings; and an earlier attempt's report, which a run that dies before writing its own
# would leave beside this run's trace and log.
rm -f "$out/$label.json" "$out/$label.html" "$out/$label.trace.jsonl" "$out/$label.verdicts"
unset MUTATO_VERDICT_LOG
if [ "${PERF_TRACE:-on}" = on ]; then
  export MUTATO_TRACE=$out/$label.trace.jsonl
else
  unset MUTATO_TRACE
fi

python3 -I "$here/perf-table.py" --sample-cpu "$out/$label.cpu.csv" &
sampler=$!
trap 'kill "$sampler" 2>/dev/null || true' EXIT

cd "$clone/$dir"
set +e
# shellcheck disable=SC2086 # args is a word list from the table
/usr/bin/time -v -o "$out/$label.time" "$M" --plain --json "$out/$label.json" --html "$out/$label.html" \
  $args "$@" 2>&1 | python3 -Iu -c '
import sys, time
start = time.time()
for line in sys.stdin:
    sys.stdout.write(f"[{time.time() - start:7.1f}] {line}")
    sys.stdout.flush()' > "$out/$label.log"
rc=${PIPESTATUS[0]}
set -e

python3 -I "$here/perf-table.py" --dir "$out" --only "$label"
if [ "$rc" -ne 0 ] && [ "$rc" -ne 2 ]; then
  echo "$label: mutato exited $rc; see $out/$label.log" >&2
  exit "$rc"
fi
