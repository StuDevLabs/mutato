#!/usr/bin/env python3
"""Aggregate the #528 counter's per-target rows into results/summary.txt and results/results.csv."""
import csv, glob, os, statistics, sys

out = sys.argv[1]
CTX = ["const", "carve", "nameof", "return", "coalesce", "conditional", "switcharm", "comparison",
       "equals", "concat", "initializer", "assignment", "argument", "element", "other"]
header = ["target", "files", "lines", "nonEmptyLiterals", "emptyLiterals", "stringEmpty"] + \
    [f"{k}_{c}" for c in CTX for k in ("lit", "empty")]
rows = []
for f in sorted(glob.glob(os.path.join(out, "sites", "*.row.csv"))):
    v = open(f).read().strip().split(",")
    rows.append(dict(zip(header, [v[0]] + [int(x) for x in v[1:]])))
with open(os.path.join(out, "results.csv"), "w", newline="") as fh:
    w = csv.DictWriter(fh, header); w.writeheader(); w.writerows(rows)

L = []
p = L.append
tot = {k: sum(r[k] for r in rows) for k in header[1:]}
p(f"{len(rows)} targets, {tot['files']} files, {tot['lines']} lines")
p(f"{'target':24} {'kLOC':>6} {'lit>0':>6} {'\"\"':>5} {'s.E':>5} {'\"\"/k':>6} {'s.E/k':>6} {'s.E/(s.E+\"\")':>12}")
for r in rows:
    k = r["lines"] / 1000
    both = r["emptyLiterals"] + r["stringEmpty"]
    p(f"{r['target']:24} {k:6.1f} {r['nonEmptyLiterals']:6} {r['emptyLiterals']:5} {r['stringEmpty']:5} "
      f"{r['emptyLiterals']/k:6.2f} {r['stringEmpty']/k:6.2f} {(r['stringEmpty']/both if both else 0):12.2f}")
k = tot["lines"] / 1000
p("")
p(f"pooled: non-empty literals {tot['nonEmptyLiterals']} ({tot['nonEmptyLiterals']/k:.2f}/kLOC), "
  f"\"\" {tot['emptyLiterals']} ({tot['emptyLiterals']/k:.2f}/kLOC), "
  f"string.Empty {tot['stringEmpty']} ({tot['stringEmpty']/k:.2f}/kLOC)")
med = lambda key: statistics.median(r[key] / (r["lines"] / 1000) for r in rows)
p(f"median per kLOC: \"\" {med('emptyLiterals'):.2f}, string.Empty {med('stringEmpty'):.2f}, "
  f"non-empty literals {med('nonEmptyLiterals'):.2f}")
p(f"targets with >=1 string.Empty: {sum(1 for r in rows if r['stringEmpty'])}/{len(rows)}; "
  f"targets where string.Empty outnumbers \"\": {sum(1 for r in rows if r['stringEmpty'] > r['emptyLiterals'])}")
p("")
p(f"{'context':12} {'\"\"':>6} {'%':>6} {'s.Empty':>8} {'%':>6}")
for c in CTX:
    a, b = tot[f"lit_{c}"], tot[f"empty_{c}"]
    p(f"{c:12} {a:6} {100*a/tot['emptyLiterals']:6.1f} {b:8} {100*b/tot['stringEmpty']:6.1f}")
open(os.path.join(out, "summary.txt"), "w").write("\n".join(L) + "\n")
print("\n".join(L))
