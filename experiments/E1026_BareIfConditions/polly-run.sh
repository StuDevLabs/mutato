#!/bin/bash
# #1026 sanity check: a packed local build (OUT=<dir>, FLAGS=--bare-if-conditions or empty) on
# Polly f12ab7bf (a fresh clone at ~/.cache/e1026/polly),
# the four projects the issue's table covers, with the mutato migration's .mutato/config.json.
cd ~/.cache/e1026/polly || exit 1
export MinVerSkip=true SKIP_POLLY_ANALYZERS=true MUTATO_CACHE_DIR=$HOME/.cache/e1026/polly-cache
out=${OUT:?}; mkdir -p $out
for pair in "Core src/Polly.Core/Polly.Core.csproj test/Polly.Core.Tests/Polly.Core.Tests.csproj" \
            "Extensions src/Polly.Extensions/Polly.Extensions.csproj test/Polly.Extensions.Tests/Polly.Extensions.Tests.csproj" \
            "RateLimiting src/Polly.RateLimiting/Polly.RateLimiting.csproj test/Polly.RateLimiting.Tests/Polly.RateLimiting.Tests.csproj" \
            "Legacy src/Polly/Polly.csproj test/Polly.Specs/Polly.Specs.csproj"; do
  set -- $pair
  start=$(date +%s)
  taskset -c 0-3 $HOME/.cache/e1026/tool/mutato --project "$2" --test-project "$3" ${FLAGS:-} -w 4 --plain \
    --json $out/$1.json --html $out/$1.html > $out/$1.log 2>&1
  echo "$1 rc=$? seconds=$(( $(date +%s) - start ))" | tee -a $out/times.txt
done
