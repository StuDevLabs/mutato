#!/usr/bin/env python3
"""Robust (median-across-targets) view, and population (a) without Dekaf."""
import csv, glob, os, statistics

OUT = "/tmp/corpus354/out"
rows_by_target = {}
for p in sorted(glob.glob(os.path.join(OUT, "*.files.csv"))):
    name = os.path.basename(p)[: -len(".files.csv")]
    with open(p) as f:
        rows = list(csv.DictReader(f))
    for r in rows:
        for k, v in r.items():
            if k != "file":
                r[k] = int(v)
    rows_by_target[name] = rows

INT = [k for k in next(iter(rows_by_target.values()))[0] if k != "file"]

def tot(rows):
    t = {k: sum(r[k] for r in rows) for k in INT}
    t["files"] = len(rows)
    t["guardJump"] = t["guardThrow"] + t["guardReturnBare"] + t["guardReturnValue"]
    return t

targets = {n: tot(rs) for n, rs in rows_by_target.items()}

SHAPES = [("S1 initializer member (all)", "initMember"),
          ("S1 inert initializer member", "initMemberInert"),
          ("S1 initializer member, emits 0", "initMemberQuiet"),
          ("S1a  of which `A = A` copy", "initMemberEcho"),
          ("S2 guard-with-jump", "guardJump"),
          ("S2a  of which throw", "guardThrow"),
          ("S2b  of which in guard position", "guardLeading"),
          ("S2c  of which cond inert (strict)", "guardCondInert"),
          ("S2d  of which WHOLE guard emits 0", "guardQuiet"),
          ("S2* contrast: guard-as-call", "guardCallNamed"),
          ("S3 enum assignment (lower)", "enumLower"),
          ("S3' enum assignment (upper)", "enumUpper"),
          ("S4 plain assignment stmt (strict)", "plainAssign"),
          ("S4 assignment stmt, emits 0", "plainAssignQuiet"),
          ("S4 assignment stmts (all)", "assignStmt"),
          ("blind union", "blindUnion"),
          ("bite (upper bound)", "biteTotal")]

def report(label, names):
    ts = [targets[n] for n in names]
    L = sum(t["lines"] for t in ts) / 1000
    print(f"\n### {label}  ({len(ts)} targets, {L:.0f} kLOC)")
    print(f"{'shape':32s} {'total':>7s} {'/kLOC pooled':>13s} {'/kLOC median':>13s} "
          f"{'/kLOC p25':>10s} {'/kLOC p75':>10s} {'targets>0':>10s}")
    for lbl, k in SHAPES:
        rates = sorted(1000 * t[k] / t["lines"] for t in ts)
        tot_ = sum(t[k] for t in ts)
        q = lambda f: rates[int(round(f * (len(rates) - 1)))]
        print(f"{lbl:32s} {tot_:7d} {tot_/L:13.2f} {statistics.median(rates):13.2f} "
              f"{q(0.25):10.2f} {q(0.75):10.2f} {sum(1 for t in ts if t[k] > 0):6d}/{len(ts)}")

A = [n for n in targets if n.startswith("a.")]
B = [n for n in targets if n.startswith("b.")]
report("population (a) — existing scored corpus", A)
report("population (a) MINUS Dekaf", [n for n in A if n != "a.Dekaf"])
report("population (b) — weighted options/config/DTO/DI", B)
report("both populations", list(targets))

print("\n### calibration excluding Dekaf")
MUT = {"a.Polly.Core":394,"a.NSubstitute":743,"a.Cake.Core":2198,"a.OpenMcdf":1119,
       "a.Serilog.AspNetCore":20,"a.Carter":143,"a.Alba":345,"a.FastEndpoints":1347,
       "a.Swashbuckle.Swagger":30,"a.Spackle":293,"a.Splat.Drawing":117,"a.RESPite":579,
       "a.ZLinq":1786,"a.SuperLinq":1883,"a.Shouldly":1844,"a.LunrCore":661,
       "a.Nerdbank.MessagePack":3545,"a.ParsecSharp":220,"a.LocalSqsSnsMessaging":657}
cal = sorted(MUT[n] / targets[n]["biteTotal"] for n in MUT)
print(f"  n={len(cal)} median {statistics.median(cal):.3f} mean {statistics.mean(cal):.3f}")
mut_per_kloc = sorted(1000 * MUT[n] / targets[n]["lines"] for n in MUT)
print(f"  emitted mutants / kLOC: median {statistics.median(mut_per_kloc):.1f} "
      f"p25 {mut_per_kloc[len(cal)//4]:.1f} p75 {mut_per_kloc[3*len(cal)//4]:.1f}")
blind_per_kloc = sorted(1000 * targets[n]["blindUnion"] / targets[n]["lines"] for n in MUT)
print(f"  blind sites     / kLOC: median {statistics.median(blind_per_kloc):.1f} "
      f"p25 {blind_per_kloc[len(cal)//4]:.1f} p75 {blind_per_kloc[3*len(cal)//4]:.1f}")
ratio = sorted(targets[n]["blindUnion"] / MUT[n] for n in MUT)
print(f"  blind : emitted-mutants ratio per target: median {statistics.median(ratio):.2f} "
      f"min {ratio[0]:.2f} max {ratio[-1]:.2f}")

# per-shape blind sites per emitted mutant, on the 19 targets with a real mutant total
print("\n### per-shape sites per 100 emitted mutants (19 unscoped-run targets)")
for lbl, k in SHAPES[:9]:
    v = sorted(100 * targets[n][k] / MUT[n] for n in MUT)
    print(f"  {lbl:32s} median {statistics.median(v):6.1f}  p25 {v[len(v)//4]:6.1f}  p75 {v[3*len(v)//4]:6.1f}")
