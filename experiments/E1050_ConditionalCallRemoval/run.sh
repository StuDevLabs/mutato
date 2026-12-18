#!/bin/bash
# E1050: BlockRemoval/CallRemoval read `x?.M();` through to its call (default-on, no gate).
# A widening of a default-on operator has no flag for batch.sh to toggle, so A is the
# catalog main's CLI writes (--baseline-only) and B is a scored run of the branch's CLI.
# analyse.py flag then reads exactly as for a gated operator: revert check, new vs shipped.
#
#   run.sh <out> <main rev> <branch rev> <target,...>
set -euo pipefail
OUT=$1 MAIN=$2 BRANCH=$3 TARGETS=$4
HERE=$(cd "$(dirname "$0")" && pwd)
AB=$(cd "$HERE/../../scripts/corpus-ab" && pwd)
REPO=$(git -C "$HERE" rev-parse --show-toplevel)
CACHE=${CORPUS_AB_CACHE:-$HOME/.cache/corpus-ab}
mkdir -p "$OUT"; OUT=$(cd "$OUT" && pwd)
export TMPDIR=$OUT/tmp MSBUILDDISABLENODEREUSE=1; mkdir -p "$TMPDIR"

cli() { # cli <rev>: batch.sh's frozen-CLI convention, so later batches can reuse the build
  local sha short snap src
  sha=$(git -C "$REPO" rev-parse "$1^{commit}"); short=${sha:0:12}; snap=$CACHE/cli-$short
  exec 9>"$snap.lock"; flock 9
  if [ ! -f "$snap/.ok" ]; then
    src=$CACHE/src-$short
    git -C "$REPO" worktree remove --force "$src" 2>/dev/null || rm -rf "$src"
    git -C "$REPO" worktree prune; git -C "$REPO" worktree add --quiet --detach "$src" "$sha"
    rm -rf "$snap"
    if ! dotnet build "$src/src/Mutato.Cli" -c Debug -o "$snap" > "$CACHE/cli-$short.build.log" 2>&1; then
      git -C "$REPO" worktree remove --force "$src"; echo "build of $short failed: $CACHE/cli-$short.build.log" >&2; return 1
    fi
    git -C "$REPO" worktree remove --force "$src"; echo "$sha" > "$snap/.ok"
  fi
  exec 9>&-; echo "dotnet $snap/Mutato.Cli.dll"
}
CLI_A=$(cli "$MAIN"); CLI_B=$(cli "$BRANCH")

for name in ${TARGETS//,/ }; do
  dir=$OUT/clones/$name out=$OUT/$name
  eval "$(python3 "$AB/batch.py" show "$AB/targets.tsv" "$name" "$dir")"
  if [ ! -d "$dir/.git" ]; then
    src=$T_REPO; [ -n "$T_LOCAL" ] && git -C "$T_LOCAL" cat-file -e "$T_SHA^{commit}" 2>/dev/null && src=$T_LOCAL
    git clone --quiet --no-checkout "$src" "$dir"; git -C "$dir" remote set-url origin "$T_REPO"
    git -C "$dir" checkout --quiet --detach "$T_SHA"
    [ ! -f "$dir/.gitmodules" ] || git -C "$dir" submodule update --quiet --init --recursive
  fi
  mkdir -p "$out"
  echo "== $name" >&2
  # A: main's catalog only. B: the branch, scored. Same argument list for both.
  ( cd "$dir"; find . -path '*/obj/mutato/mutants*.json' -delete
    env ${T_ENV[@]+"${T_ENV[@]}"} $CLI_A "${T_ARGS[@]}" -w "$T_WORKERS" --plain --baseline-only > "$out/A.log" 2>&1 || [ $? -eq 2 ]
    cp "$(find . -path '*/obj/mutato/mutants*.json')" "$out/A.catalog.json"
    find . -path '*/obj/mutato/mutants*.json' -delete
    env ${T_ENV[@]+"${T_ENV[@]}"} $CLI_B "${T_ARGS[@]}" -w "$T_WORKERS" --plain \
      --json "$out/B.report.json" --html "$out/B.report.html" > "$out/B.log" 2>&1 || [ $? -eq 2 ]
    cp "$(find . -path '*/obj/mutato/mutants*.json')" "$out/B.catalog.json" )
  python3 "$AB/analyse.py" flag "$out/A.catalog.json" "$out/B.catalog.json" "$out/B.report.json" \
    --survivors-tsv "$out/survivors.tsv" > "$out/analysis.txt"
  head -30 "$out/analysis.txt" >&2
done
