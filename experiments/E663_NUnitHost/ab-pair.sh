#!/bin/bash
set -u
fail=0
"$(dirname "$0")"/ab.sh nunit --workers 4 || fail=1
"$(dirname "$0")"/ab.sh vstest --workers 4 --host vstest || fail=1
exit $fail
