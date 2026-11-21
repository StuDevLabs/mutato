#!/usr/bin/env bash
# Does the guard build's unmutated Kevlar suite hang on Hedge_Predicate_Context_Is_Frozen_Before_Classification
# more often than main's? (2 of 8 guard-build mutato runs hung their second unmutated pass on it, 0 of 40 main.)
# Runs the instrumented test binary of each build directly, alternating: the whole suite, then the test alone.
S=$HOME/.cache/t3/coop-guard-gaps-ready
out=$S/hedge-hang; mkdir -p "$out"
run() { # variant label args...
  local v=$1 l=$2; shift 2
  cd "$S/$v/clones/kevlar/tests/Kevlar.Tests/bin/mutato-release_net10.0" || exit 1
  timeout -k 5 90 ./Kevlar.Tests "$@" > "$out/$v-$l.log" 2>&1
  echo "$v $l rc=$? $(grep -E '^ *(failed|succeeded):' "$out/$v-$l.log" | tr -s ' ' | tr '\n' ' ')"
}
for i in $(seq 1 6); do for v in c2 g3; do run $v full-$i; done; done
for i in $(seq 1 40); do for v in c2 g3; do
  run $v one-$i --treenode-filter "/*/*/ContextAwarePredicateTests/Hedge_Predicate_Context_Is_Frozen_Before_Classification"
done; done
