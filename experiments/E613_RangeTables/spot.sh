#!/bin/bash
# Catalog A/B on three targets: instrument + baseline with the base CLI (A) and the PR's CLI (B),
# keeping each run's catalog. Usage: spot.sh <A mutato> <B mutato>
A=$1; B=$2; S=$HOME/.cache/issue-613/spot
set -u
one() { # name src sha args...
  local name=$1 src=$2 sha=$3; shift 3
  local d=$S/clones/$name
  [ -d $d ] || { git clone -q $src $d && git -C $d checkout -q $sha; }
  for side in A B; do
    local M; [ $side = A ] && M=$A || M=$B
    rm -f $S/$name.$side.catalog.json
    find $d -path '*obj/mutato/mutants*.json' -delete
    (cd $d && $M --plain --baseline-only "$@" > $S/$name.$side.log 2>&1); echo "$name $side exit=$?"
    # Kept even when the baseline is red (exit 1): the catalog is written at instrumentation, before
    # the baseline runs, and a catalog is all this compares. No catalog at all is a failure.
    local c=$(find $d -path '*obj/mutato/mutants*.json' | head -1)
    [ -n "$c" ] || { echo "  no catalog written"; return 1; }
    cp "$c" $S/$name.$side.catalog.json && echo "  $(python3 -c "import json;print(len(json.load(open('$S/$name.$side.catalog.json'))))") mutants"
  done
}
mkdir -p $S/clones
rc=0
one shouldly ~/repos/shouldly ff69151d --project src/Shouldly/Shouldly.csproj --tests-project src/Shouldly.Tests/Shouldly.Tests.csproj || rc=1
one yamldotnet ~/realworld/clones/sweep-1124/YamlDotNet 4f7e6e3 --project YamlDotNet/YamlDotNet.csproj --tests-project YamlDotNet.Test/YamlDotNet.Test.csproj || rc=1
one scriban ~/realworld/clones/sweep-1124/scriban 2c2dc65 --project src/Scriban/Scriban.csproj --tests-project src/Scriban.Tests/Scriban.Tests.csproj || rc=1
exit $rc
