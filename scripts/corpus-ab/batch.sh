#!/bin/bash
# Batch A/B: run.sh flag over several targets from targets.tsv, from a frozen CLI build.
#
#   batch.sh [--force] <out> <target,...|all-ok> --at <rev> <gated flag>... [-- <mutato args…>]
#
# --at <rev>  the commit to measure (commit the gated operator first). Its Debug CLI is built
#             once into ~/.cache/corpus-ab/cli-<sha> (CORPUS_AB_CACHE overrides) through a
#             detached git worktree, and reused by every later batch at that commit.
# targets     comma-separated names from targets.tsv, or all-ok (every status=ok row).
#             broken/unverified rows are refused unless --force; a flaky row's failed run
#             is retried once.
# -- args     appended to every run after the row's own args (an explicit -w/--workers
#             replaces the row's recommended worker count).
#
# Per target: a private clone at the pinned sha in <out>/clones/<name> (from the row's local
# clone when it holds the sha, else upstream), the row's env, then run.sh flag into
# <out>/<name>. TMPDIR is <out>/tmp: never /tmp, a RAM tmpfs every session shares. A failed
# target does not stop the batch; the batch exits 1 if any target failed and always ends
# with a summary table (also saved as <out>/summary.txt). Heavy runs go through `job run`
# (README.md "Standing rules"). Targets run in sequence, never in parallel.
set -euo pipefail
usage() { sed -n '4p' "$0" | sed 's/^# *//' >&2; exit 2; }
HERE=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
TSV=${CORPUS_AB_TARGETS:-$HERE/targets.tsv}
CACHE=${CORPUS_AB_CACHE:-$HOME/.cache/corpus-ab}

FORCE=()
[ "${1:-}" != --force ] || { FORCE=(--force); shift; }
[ $# -ge 4 ] || usage
OUT=$1; TARGETS=$2; shift 2
[ "$1" = --at ] || usage
REV=$2; shift 2
FLAGS=()
while [ $# -gt 0 ] && [ "$1" != -- ]; do FLAGS+=("$1"); shift; done
[ ${#FLAGS[@]} -gt 0 ] || { echo "batch: name at least one gated flag after --at <rev>" >&2; exit 2; }
[ $# -eq 0 ] || shift
EXTRA=("$@")

# Resolve everything that can be wrong before any build or clone is spent.
mapfile -t NAMES < <(python3 "$HERE/batch.py" select "$TSV" ${FORCE[@]+"${FORCE[@]}"} ${TARGETS//,/ })
[ ${#NAMES[@]} -gt 0 ] || exit 2
REPO=$(git -C "$HERE" rev-parse --show-toplevel)
SHA=$(git -C "$REPO" rev-parse --verify --quiet "$REV^{commit}") || { echo "batch: $REV is not a commit in $REPO" >&2; exit 2; }
SHORT=${SHA:0:12}
OVERRIDE_W=0
for a in ${EXTRA[@]+"${EXTRA[@]}"}; do case $a in -w|--workers|-w*|--workers=*) OVERRIDE_W=1 ;; esac; done

mkdir -p "$OUT" "$CACHE"
OUT=$(cd "$OUT" && pwd)
for d in "$OUT" "$CACHE"; do
  [ "$(stat -f -c %T "$d")" != tmpfs ] || { echo "batch: $d is on tmpfs (RAM, shared by every session): use a disk path such as ~/.cache/corpus-ab/<ticket>" >&2; exit 2; }
done
export TMPDIR=$OUT/tmp
mkdir -p "$TMPDIR"
# MSBuild node reuse lets another session's build take this one's child nodes down (E48).
export MSBUILDDISABLENODEREUSE=1

# The frozen CLI. A lock serialises two batches building the same commit; the .ok marker
# means a finished build, so a build that died half-way is redone rather than reused.
SNAP=$CACHE/cli-$SHORT
exec 9>"$SNAP.lock"
flock 9
if [ ! -f "$SNAP/.ok" ]; then
  SRC=$CACHE/src-$SHORT
  echo "batch: building the CLI at $SHORT into $SNAP" >&2
  git -C "$REPO" worktree remove --force "$SRC" 2>/dev/null || rm -rf "$SRC"
  git -C "$REPO" worktree prune
  git -C "$REPO" worktree add --quiet --detach "$SRC" "$SHA"
  rm -rf "$SNAP"
  dotnet build "$SRC/src/Mutato.Cli" -c Debug -o "$SNAP" > "$CACHE/cli-$SHORT.build.log" 2>&1 \
    || { echo "batch: CLI build failed, see $CACHE/cli-$SHORT.build.log" >&2; tail -5 "$CACHE/cli-$SHORT.build.log" >&2; exit 1; }
  git -C "$REPO" worktree remove --force "$SRC"
  echo "$SHA" > "$SNAP/.ok"
fi
exec 9>&-
export CLI="dotnet $SNAP/Mutato.Cli.dll"
echo "batch: CLI $SHORT ($SNAP), targets: ${NAMES[*]}, flags: ${FLAGS[*]}" >&2

# clone <dir>: a private checkout of the target at T_SHA. Reused when already at it.
# Every step checks its own status: measure runs under `|| rc=$?`, where set -e is off.
clone() {
  local dir=$1 src want
  want=$(git -C "$dir" rev-parse --verify --quiet "$T_SHA^{commit}" 2>/dev/null || true)
  if [ -n "$want" ] && [ "$(git -C "$dir" rev-parse HEAD)" = "$want" ]; then return 0; fi
  rm -rf "$dir"
  src=$T_REPO
  if [ -n "$T_LOCAL" ] && git -C "$T_LOCAL" cat-file -e "$T_SHA^{commit}" 2>/dev/null; then src=$T_LOCAL; fi
  echo "  clone $src @ $T_SHA" >&2
  git clone --quiet --no-checkout "$src" "$dir" || return 1
  git -C "$dir" remote set-url origin "$T_REPO" || return 1 # relative submodule URLs resolve upstream
  git -C "$dir" checkout --quiet --detach "$T_SHA" || return 1
  [ ! -f "$dir/.gitmodules" ] || git -C "$dir" submodule update --quiet --init --recursive || return 1
}

# measure <name>: one target, in a subshell so its env cannot leak into the next.
measure() (
  name=$1 dir=$OUT/clones/$1
  vars=$(python3 "$HERE/batch.py" show "$TSV" "$name" "$dir") || exit 2
  eval "$vars"
  clone "$dir" || { echo "batch: $name: could not check out $T_SHA" >&2; exit 1; }
  w=(); [ $OVERRIDE_W = 1 ] || w=(-w "$T_WORKERS")
  echo "== $name ($T_STATUS) ${T_ENV[*]+"${T_ENV[*]} "}${T_ARGS[*]} ${w[*]+"${w[*]}"} ${EXTRA[*]+"${EXTRA[*]}"}" >&2
  env ${T_ENV[@]+"${T_ENV[@]}"} "$HERE/run.sh" flag "$dir" "$OUT/$name" "${FLAGS[@]}" -- \
    "${T_ARGS[@]}" ${w[@]+"${w[@]}"} ${EXTRA[@]+"${EXTRA[@]}"}
)

RESULTS=(); FAILED=()
for name in "${NAMES[@]}"; do
  rc=0
  measure "$name" || rc=$?
  status=$(awk -F'\t' -v n="$name" '!/^#/ && $1 == n { print $10 }' "$TSV")
  # Retry a flaky target only when the run itself failed: with analysis.txt present the
  # failure is the revert check, which is deterministic and must not be retried away.
  if [ $rc -ne 0 ] && [ "$status" = flaky ] && [ ! -f "$OUT/$name/analysis.txt" ]; then
    echo "batch: $name is flaky and its run failed (exit $rc); retrying once" >&2
    rc=0; measure "$name" || rc=$?
  fi
  [ $rc -eq 0 ] || { echo "batch: $name failed (exit $rc)" >&2; FAILED+=("$name"); }
  RESULTS+=("$name=$rc")
done

echo >&2
python3 "$HERE/batch.py" summary "$OUT" "${RESULTS[@]}" | tee "$OUT/summary.txt"
echo "CLI: $SHA  flags: ${FLAGS[*]}  extra: ${EXTRA[*]-}" | tee -a "$OUT/summary.txt"
if [ ${#FAILED[@]} -gt 0 ]; then
  echo "batch: failed: ${FAILED[*]} (see <out>/<name>/{A,B}.log)" >&2
  exit 1
fi
