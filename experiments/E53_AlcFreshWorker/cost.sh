#!/usr/bin/env bash
# cost.sh <label> <test.dll> <uids> <subset> <proc-reps> <alc-iters> <limit-s>
# proc arm: <proc-reps> fresh processes, each one ALC (create + first run), measured whole by /usr/bin/time.
# alc arm: one process, <alc-iters> fresh ALCs in a row. Every invocation holds the shared timing lock.
S=$HOME/.cache/t3/alc-fresh-worker-spike; label=$1; T=$2; U=$3; sub=$4; reps=$5; iters=$6; lim=$7
O=$S/cost; mkdir -p $O
export DOTNET_TieredPGO=0 MUTATO_SPIKE_UIDS=$U MUTATO_SPIKE_CLEAR=1 MUTATO_SPIKE_SCRUB=1 MUTATO_ALC_SPIKE=cost MUTATO_SPIKE_SUBSET=$sub
unset MUTANT_ACTIVE_ID
for r in $(seq 1 $reps); do
  MUTATO_SPIKE_SETTLE=0 MUTATO_SPIKE_OUT=$O/$label-proc.jsonl MUTATO_SPIKE_ITERS=1 flock -o $HOME/.cache/perf-timing.lock timeout -k 30 $lim \
    /usr/bin/time -f "%e %U %S %M" -a -o $O/$label-proc.time dotnet exec $S/cli-v2/Mutato.Cli.dll --worker --tests $T >/dev/null 2>>$O/$label.err
done
MUTATO_SPIKE_OUT=$O/$label-alc.jsonl MUTATO_SPIKE_ITERS=$iters flock -o $HOME/.cache/perf-timing.lock timeout -k 30 $lim \
  /usr/bin/time -f "%e %U %S %M" -a -o $O/$label-alc.time dotnet exec $S/cli-v2/Mutato.Cli.dll --worker --tests $T >/dev/null 2>>$O/$label.err
echo "cost $label done"
