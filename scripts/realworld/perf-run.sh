#!/usr/bin/env bash
# One timed mutato pass over a pinned target, for docs/PERFORMANCE-PLAN.md.
#
#   M=$(scripts/realworld/install-mutato.sh)
#   M=$M scripts/realworld/perf-run.sh <target> <label> [-- <extra mutato args>]
#
# Clones <target> from perf-targets.tsv at its pinned commit, if it isn't there yet, and writes
# <label>.{log,time,json,html,verdicts,cpu.csv} under $PERF_DIR/runs (default ~/.cache/perf-trials).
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
export MUTATO_VERDICT_LOG=$out/$label.verdicts DOTNET_CLI_TELEMETRY_OPTOUT=1
rm -f "$MUTATO_VERDICT_LOG"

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
