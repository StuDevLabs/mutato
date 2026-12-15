#!/usr/bin/env python3
"""cold_mutants.py <trace.jsonl> <out.tsv>: the mutants a mutato run routed to a cold one-shot, with mutato's verdict.

Reads the `mutato.cold.mutant` spans of a MUTATO_TRACE file. Writes `<id>\t<status>\t<route>` per mutant.
"""
import json
import sys

route, status = {}, {}
for line in open(sys.argv[1]):
    e = json.loads(line)
    t = e.get("tags") or {}
    if e.get("name") == "mutato.cold.mutant":
        route[t["id"]] = t.get("route")
    elif e.get("ev") == "stop" and "route" in t and "id" in t:
        status[t["id"]] = t.get("status")
with open(sys.argv[2], "w") as f:
    for i in sorted(route):
        f.write(f"{i}\t{status.get(i)}\t{route[i]}\n")
print(f"{len(route)} cold-routed mutants")
