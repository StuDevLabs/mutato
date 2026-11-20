#!/usr/bin/env bash
# usage: autopsy-par.sh <dir> — SOS over every dump, 4 at a time; deletes each dump after.
S=$HOME/.cache/t3/profile-lane-offcpu-hangs
one() { d=$1; stem=${d%.dmp}; timeout 300 "$S/tools/dotnet-dump" analyze "$d" -c "clrthreads" -c "clrstack -all" -c "syncblk" -c "dumpasync --coalesce" -c "dumpasync" -c "exit" > "$stem.sos.txt" 2>&1 && [ -s "$stem.sos.txt" ] && rm -f "$d"; }
export -f one; export S
ls "$1"/*.dmp | xargs -P 4 -I{} bash -c 'one {}'
echo done
