#!/usr/bin/env bash
# bench.sh [key...] -- for each project of projects.tsv (default: all, in order): Stryker.NET once, then mutato's
# run 1 (empty cache, so no history and no precompiled images) and run 2 (same cache, no code changes). Both
# tools at their defaults; on an 8-core/16-thread box each runs 8 test processes. Each timed run holds the
# shared timing lock (flock -o ~/.cache/perf-timing.lock), so no other timed run overlaps it.
# Skips a step whose .time file already exists: delete it to redo that step.
#   BENCH_DIR  clones (from setup.sh) and output (default ~/realworld/stryker-bench)
#   REP        name of this pass (default 1): output in $BENCH_DIR/runs/rep$REP, own mutato cache dirs
#   STRYKER    dotnet-stryker to run (default ~/realworld/tools/stryker-5.2.0/dotnet-stryker)
#   MUTATO     mutato to run (default: scripts/realworld/install-mutato.sh's install of this worktree)
set -u
here=$(cd "$(dirname "$0")" && pwd)
B=${BENCH_DIR:-$HOME/realworld/stryker-bench}; C=$B/clones
REP=${REP:-1}; R=$B/runs/rep$REP; mkdir -p "$R"
S=${STRYKER:-$HOME/realworld/tools/stryker-5.2.0/dotnet-stryker}
M=${MUTATO:-$("$here/../install-mutato.sh")}
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_TELEMETRY_OPTOUT=1
echo "## rep $REP: stryker $($S --version 2>/dev/null | grep -o '[0-9][0-9.]*' | head -1), mutato $M" | tee -a "$R/versions.txt"
want=" $* "
timed() { # timed <label> <limit-s> <dir> cmd...
  local label=$1 lim=$2 dir=$3; shift 3
  [ -s "$R/$label.time" ] && { echo "#### $label: already done, skipping"; return 0; }
  echo "#### $label waiting for lock $(date -Is)"
  ( cd "$dir" && flock -o "$HOME/.cache/perf-timing.lock" bash -c '
      label=$1; R=$2; lim=$3; shift 3
      echo "## $label start=$(date -Is) load=$(cut -d" " -f1-3 /proc/loadavg) cmd=$*"
      timeout -k 30 "$lim" /usr/bin/time -v -o "$R/$label.time.tmp" "$@"
      rc=$?; echo "## $label exit=$rc end=$(date -Is) load=$(cut -d" " -f1-3 /proc/loadavg)"
      mv "$R/$label.time.tmp" "$R/$label.time"
      echo "exit=$rc" >> "$R/$label.time"' _ "$label" "$R" "$lim" "$@" ) > "$R/$label.log" 2>&1
  echo "#### $label done $(date -Is) $(grep -h -E 'Elapsed|^exit=' "$R/$label.time" | awk '{print $NF}' | tr '\n' ' ')"
}
grep -v '^#' "$here/projects.tsv" | while IFS=$'\t' read -r key url sha lib tests tf extra; do
  [ "$want" != "  " ] && [[ "$want" != *" $key "* ]] && continue
  export MUTATO_CACHE_DIR=$B/cache/rep$REP-$key
  # Polly's CI environment, for Polly only: MinVerSkip blanks the version of other MinVer users (Markdig).
  if [ "$key" = polly ]; then export MinVerSkip=true SKIP_POLLY_ANALYZERS=true; else unset MinVerSkip SKIP_POLLY_ANALYZERS; fi
  # Markdig sets AssemblyVersion from MinVer's output in a target. Stryker's project analysis never runs that
  # target, so it compiles AssemblyVersion("..0.0") and stops; MinVer's real build overrides these two.
  if [ "$key" = markdig ]; then export MinVerMajor=1 MinVerMinor=6; else unset MinVerMajor MinVerMinor; fi
  tfa=(); stf=(); [ "$tf" != - ] && tfa=(--tf "$tf") && stf=(--target-framework "$tf")
  # shellcheck disable=SC2206 # extra flags are meant to split
  sx=($extra)
  # Stryker.NET on Humanizer takes about 11 hours: its MTP runner captures coverage one test at a time (61k tests).
  slim=14400; [ "$key" = humanizer ] && slim=50400
  # Stryker runs from the target's folder with --test-project: from the tests' folder it would pick up a
  # solution file there (Stateless has one) and run in solution mode.
  rel=$(cd "$C/$key-stryker" && realpath --relative-to="$(dirname "$lib")" "$tests")
  timed "$key-stryker" "$slim" "$C/$key-stryker/$(dirname "$lib")" \
    "$S" --test-project "$rel" "${stf[@]}" "${sx[@]}" -r Json -r Html -r Progress --output "$R/$key-stryker-out"
  for n in 1 2; do
    timed "$key-mutato-r$n" 7200 "$C/$key-mutato" \
      "$M" --plain --project "$lib" --test-project "$tests" "${tfa[@]}" --json "$R/$key-mutato-r$n.json" --html "$R/$key-mutato-r$n.html"
  done
done
echo "#### ALL DONE $(date -Is)"
