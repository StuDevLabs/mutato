#!/usr/bin/env bash
# usage: set.sh <first round> <last round> [variants...]: interleaved control / guard runs.
here=$(cd "$(dirname "$0")" && pwd)
a=$1; b=$2; shift 2; vs=${*:-ctl grd}
for i in $(seq "$a" "$b"); do
  for t in kevlar:k:1500 polly:p:600 shouldly:s:600; do
    IFS=: read -r name short lim <<< "$t"
    for v in $vs; do "$here/run1.sh" "$v" "$name" "$short-$i" "$lim"; done
  done
done
