#!/bin/bash
# ab.sh <name> [mutato args...] -- traced Markdig run of the #663 build; outputs ~/.cache/issue-663/ab/<name>.*
name=$1; shift
O=${OUT:-$HOME/.cache/issue-663/ab}; mkdir -p $O
M=${M:-$HOME/realworld/tools/mutato-f04faed34/mutato}
export MUTATO_CACHE_DIR=$O/cache-$name
export MUTATO_TRACE=$O/$name.trace.jsonl
rm -f $MUTATO_TRACE
cd ${MARKDIG:-$HOME/.cache/issue-663/markdig} || exit 1
echo "## $name $(date -Is) load=$(cut -d' ' -f1-3 /proc/loadavg) args=$*"
flock -o $HOME/.cache/perf-timing.lock timeout -k 30 ${LIMIT:-3000} /usr/bin/time -v -o $O/$name.time $M --plain --no-history --json $O/$name.json "$@"
rc=$?
echo "## exit $rc $(date -Is)"
cp .mutato/reports/mutation-report.html $O/$name.html 2>/dev/null
exit $rc
