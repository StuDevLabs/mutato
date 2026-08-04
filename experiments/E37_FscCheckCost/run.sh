#!/usr/bin/env bash
# E37 driver: replay each captured fsc compile through FCS in three shapes, plus a
# real-fsc baseline for the denominator. One process per measurement so peak working
# set is attributable.
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
probe="$here/Probe/bin/Release/net10.0/fsc-checkcost.dll"
real="${MUTATO_REAL_FSC:-/usr/local/share/dotnet/sdk/10.0.302/FSharp/fsc.dll}"
scratch="$here/scratch"
mkdir -p "$scratch"

# Without nullglob an empty argv/ leaves the pattern literal, and the loop runs once on
# a path that does not exist — jq then dies under `set -e` with no explanation.
shopt -s nullglob
dumps=("$here"/argv/*.argv.json)
shopt -u nullglob
if [ ${#dumps[@]} -eq 0 ]; then
  echo "E37: no argv dumps under $here/argv — run the capture pass first (see README)." >&2
  exit 1
fi

for dump in "${dumps[@]}"; do
  name="$(basename "$dump" .argv.json)"

  # real-fsc baseline: the same argv, output redirected into scratch
  cwd="$(jq -r .cwd "$dump")"
  rsp="$scratch/$name.rsp"
  jq -r --arg out "$scratch" '.argv[] | if startswith("-o:") then "-o:" + $out + "/" + (split("/")|last) else . end' "$dump" > "$rsp"
  start=$(python3 -c 'import time;print(int(time.time()*1000))')
  (cd "$cwd" && dotnet "$real" "@$rsp" > /dev/null 2>&1) || true
  end=$(python3 -c 'import time;print(int(time.time()*1000))')
  echo -e "RESULT\t$name\trealfsc\t$((end-start))ms\tpeakWS=-\talloc=-\t-"

  for mode in parse project symbols perfile project-lean symbols-lean perfile-lean; do
    dotnet "$probe" --measure "$dump" "$mode" 2>"$scratch/$name.$mode.err" || echo "FAILED $name $mode"
  done
done
