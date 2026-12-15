#!/usr/bin/env bash
# measure.sh [suite...]: the spike's timed sweep. Per suite: re-dump both images, time start-up alone (probe), then
# read every cold-routed mutant in each arm. Each step holds the shared timing lock on its own, so sibling runs on
# the box interleave between steps instead of waiting out the whole sweep. Resumable: a step whose output exists
# is skipped (the run step resumes per mutant).
# Run it under job: job run criu-spike-measure --mem 8G -E LANG -- experiments/E982_CriuWarmRestore/measure.sh polly dynamicexpresso kevlar
set -uo pipefail
H=$(cd "$(dirname "$0")" && pwd)/criu_harness.py
S=$HOME/.cache/criu-warm-worker-restore-spike
B=$S/runs/baseline
LOCK=$HOME/.cache/perf-timing.lock
locked() { local limit=$1; shift; flock -o "$LOCK" timeout -k 30 "$limit" "$@"; }

for suite in "${@:-polly dynamicexpresso kevlar}"; do
  mf=$S/runs/$suite.mutants
  cat "$B/$suite.cold.tsv" ${B}/$suite.extra.tsv 2>/dev/null | cut -f1 > "$mf"
  n=$(wc -l < "$mf")
  echo "== $suite: $n mutants $(date -Is)"
  # Warm images (parked at READY for protocol commands) for the start-up probes; parked-cold images (parked for one
  # COLD line, which runs mutato's ColdOneShot) for the per-mutant reads.
  for flavour in "" --prejit "--cold" "--cold --prejit"; do
    tag=$suite$(case "$flavour" in *prejit*) echo -n -prejit;; esac)$(case "$flavour" in *cold*) echo -n -cold;; esac)
    [ -f "$S/runs/dump-$tag.json" ] || {
      locked 600 python3 -I "$H" checkpoint "$suite" $flavour > "$S/runs/dump-$tag.log" 2>&1 \
        && cp "$S/images/$tag/meta.json" "$S/runs/dump-$tag.json"
    }
  done
  for arm in "fresh" "restore" "restore --prejit"; do
    label=probe-$suite-$(echo "$arm" | tr -d ' -')
    [ -f "$S/runs/$label.jsonl" ] || locked 900 python3 -I "$H" probe "$suite" --arm $arm --label "$label" --repeat 10 \
      > /dev/null 2>&1
  done
  # cold: mutato's own cold one-shot. freshcold: the parked worker spawned fresh and told at READY. restorecold: the
  # parked image restored. The plain image (no pre-JIT) on a subset only: it differs in start-up cost alone.
  for arm in "cold" "freshcold" "restorecold --prejit" "restorecold"; do
    label=run-$suite-$(echo "$arm" | tr -d ' -')
    file=$mf
    if [ "$arm" = restorecold ]; then head -24 "$mf" > "$mf.sub"; file=$mf.sub; fi
    locked 7200 python3 -I "$H" run "$suite" --arm $arm --label "$label" --mutant-file "$file" > /dev/null 2>&1
    echo "   $label: $(wc -l < "$S/runs/$label.jsonl") $(date -Is)"
  done
done
