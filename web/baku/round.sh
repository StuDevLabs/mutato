#!/usr/bin/env bash
# Runs one baku program against the mascot session and prints the compact result.
#   ./round.sh <program.js> '<params json>'
# The root is web/, since Baku only writes under it and the GLB goes to web/public/.
set -eo pipefail
cd "$(dirname "$0")"
out=$(ba --session "${BA_SESSION:-potato}" script --timeout_ms 600000 --root "$(dirname "$PWD")" --module_paths "$PWD" --params "$2" "$PWD/$1") || { echo "$out"; exit 1; }
echo "$out" | python3 -c "import json,sys;d=json.load(sys.stdin);print(json.dumps({k:d.get(k) for k in ('result','warnings','problems','previews')},indent=1))"
