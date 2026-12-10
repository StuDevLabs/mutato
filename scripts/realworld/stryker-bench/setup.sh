#!/usr/bin/env bash
# setup.sh [key...] -- clone each project of projects.tsv twice (one copy per tool) at its pinned commit, then
# restore and build its tests, so no timed run downloads packages. Re-run it before a repeat pass: it cleans
# both clones (git clean -xfd) and builds again, so every pass starts from the same state.
#   BENCH_DIR  clones go under $BENCH_DIR/clones (default ~/realworld/stryker-bench)
set -u
here=$(cd "$(dirname "$0")" && pwd)
B=${BENCH_DIR:-$HOME/realworld/stryker-bench}; mkdir -p "$B/clones"
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_TELEMETRY_OPTOUT=1
want=" $* "
grep -v '^#' "$here/projects.tsv" | while IFS=$'\t' read -r key url sha lib tests tf extra; do
  [ "$want" != "  " ] && [[ "$want" != *" $key "* ]] && continue
  env=(); [ "$key" = polly ] && env=(MinVerSkip=true SKIP_POLLY_ANALYZERS=true)   # Polly's CI environment
  for side in stryker mutato; do
    d=$B/clones/$key-$side
    [ -d "$d" ] || git clone -q "$url" "$d"
    git -C "$d" checkout -q -f "$sha" && git -C "$d" clean -xfdq && git -C "$d" submodule update --init -q
    # Markdig's first build generates its spec tests and fails; the second one builds them.
    for _ in 1 2; do (cd "$d" && env "${env[@]}" dotnet build "$tests" -nodeReuse:false -v q -nologo >/dev/null 2>&1) && break; done \
      || echo "!! $key-$side: build failed" >&2
    # Scriban's TestAot runs `dotnet publish` of an AOT app inside the clone and reaches no mutant. Parallel test
    # runs race on that app's build folders, and Mutato's cold runs stall on it (#926). Without the app's project
    # the test ignores itself, in both tools alike (Stryker.NET's --test-case-filter breaks its initial run here).
    [ "$key" = scriban ] && rm "$d/src/Scriban.Tests.Aot/Scriban.Tests.Aot.csproj"
    echo "$key-$side ready @ $(git -C "$d" rev-parse --short=9 HEAD)"
  done
done
