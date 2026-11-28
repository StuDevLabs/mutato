#!/bin/bash
# One timed mutato run on ~/.cache/issue-613/markdig, the sweep's run.sh with --no-html.
# Usage: run-markdig.sh <name> <mutato binary>
name=$1; M=$2
O=$HOME/.cache/issue-613/runs
mkdir -p "$O" || exit 1
cd $HOME/.cache/issue-613/markdig || exit 1
echo "## $name $(date -Is) load=$(cut -d' ' -f1-3 /proc/loadavg) M=$M"
/usr/bin/time -v -o $O/$name.time $M --plain --no-html --json $O/$name.json > $O/$name.log 2>&1
rc=$?
echo "## exit $rc $(date -Is)"
grep -E 'Elapsed|Maximum resident|User time|System time' $O/$name.time
exit $([ $rc = 2 ] && echo 0 || echo $rc)
