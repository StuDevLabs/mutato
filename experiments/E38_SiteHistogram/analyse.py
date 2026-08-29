#!/usr/bin/env python3
"""Aggregate the site-histogram CSVs for #354."""
import csv, glob, os, statistics

OUT = "/tmp/corpus354/out"

# Mutants emitted, from docs/REALWORLD-*.md. Only WHOLE-PROJECT (unscoped) runs are
# joined; scoped runs are left as None so the table shows a hole rather than a wrong ratio.
MUTANTS = {
    "a.Polly.Core": (394, "unscoped"),
    "a.NSubstitute": (743, "unscoped"),
    "a.Cake.Core": (2198, "unscoped"),
    "a.OpenMcdf": (1119, "unscoped"),
    "a.Serilog.AspNetCore": (20, "unscoped"),
    "a.Carter": (143, "unscoped"),
    "a.Alba": (345, "unscoped"),
    "a.FastEndpoints": (1347, "unscoped, emitted only (run aborted, no score)"),
    "a.Swashbuckle.Swagger": (30, "unscoped"),
    "a.Spackle": (293, "unscoped"),
    "a.Splat.Drawing": (117, "unscoped whole-Splat.Drawing run"),
    "a.RESPite": (579, "unscoped"),
    "a.Dekaf": (3162, "unscoped whole-library"),
    "a.ZLinq": (1786, "unscoped"),
    "a.SuperLinq": (1883, "unscoped"),
    "a.Shouldly": (1844, "unscoped"),
    "a.LunrCore": (661, "--filter Lunr = root namespace, effectively whole-library"),
    "a.Nerdbank.MessagePack": (3545, "unscoped"),
    "a.ParsecSharp": (220, "unscoped"),
    "a.LocalSqsSnsMessaging": (657, "unscoped, post generated-code exclusion"),
    "a.Brighter": (None, "no whole-project total in docs/"),
    "a.Humanizer": (None, "every documented run is --filter'd; no whole-project total exists"),
    "a.PolyType.Examples": (None, "both runs --files-scoped to 8 of the Examples areas"),
    "a.EnumerableAsyncProc": (None, "no whole-project total in docs/"),
    "a.Funcky": (None, "not a scored corpus target; site counts only"),
}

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

print("== per-target ==")
print("\t".join(["target","files","kLOC","init","initInert","initEcho","gThrow","gRetBare","gRetVal",
                 "gLeading","gCall","callStmt","enumLo","enumHi","plain","blind","bite","mutants",
                 "blind/bite","mut/bite","blind/mut"]))
for n in sorted(targets):
    t = targets[n]
    m = MUTANTS.get(n, (None, ""))[0]
    print("\t".join(str(x) for x in [
        n, t["files"], f"{t['lines']/1000:.1f}", t["initMember"], t["initMemberInert"], t["initMemberEcho"],
        t["guardThrow"], t["guardReturnBare"], t["guardReturnValue"], t["guardLeading"],
        t["guardCallNamed"], t["callStmt"], t["enumLower"], t["enumUpper"], t["plainAssign"],
        t["blindUnion"], t["biteTotal"], m if m else "-",
        f"{t['blindUnion']/t['biteTotal']:.2f}" if t["biteTotal"] else "-",
        f"{m/t['biteTotal']:.2f}" if m and t["biteTotal"] else "-",
        f"{t['blindUnion']/m:.2f}" if m else "-"]))

def popsum(prefix):
    rows = [r for n, rs in rows_by_target.items() if n.startswith(prefix) for r in rs]
    return tot(rows), rows

for pref, label in (("a.", "population (a) — existing scored corpus"),
                    ("b.", "population (b) — weighted options/config/DTO/DI"),
                    ("", "BOTH POPULATIONS")):
    t, rows = popsum(pref)
    L = t["lines"] / 1000
    print(f"\n== {label} ==")
    print(f"files {t['files']}  lines {t['lines']}  ({L:.1f} kLOC)")
    print(f"  S1 initializer members   {t['initMember']:6d}  inert {t['initMemberInert']:6d}"
          f"  echo(A=A) {t['initMemberEcho']:5d}   inert/kLOC {t['initMemberInert']/L:.2f}")
    print(f"  S2 guard-with-jump       {t['guardJump']:6d}  throw {t['guardThrow']}"
          f"  return; {t['guardReturnBare']}  return v; {t['guardReturnValue']}"
          f"  leading {t['guardLeading']}   /kLOC {t['guardJump']/L:.2f}")
    print(f"     contrast guard-as-call {t['guardCallNamed']:5d}  of {t['callStmt']} stmt-level calls"
          f"   /kLOC {t['guardCallNamed']/L:.2f}   ratio jump:call = {t['guardJump']/max(1,t['guardCallNamed']):.2f}")
    print(f"  S3 enum assignment       {t['enumLower']:6d}..{t['enumUpper']}"
          f"   /kLOC {t['enumLower']/L:.2f}..{t['enumUpper']/L:.2f}")
    print(f"  S4 plain assignment stmt {t['plainAssign']:6d}  of {t['assignStmt']} assignment stmts"
          f"  ({100*t['plainAssign']/t['assignStmt']:.0f}%)   /kLOC {t['plainAssign']/L:.2f}")
    print(f"  BLIND (union)            {t['blindUnion']:6d}   /kLOC {t['blindUnion']/L:.2f}")
    print(f"  BITE  (upper bound)      {t['biteTotal']:6d}   /kLOC {t['biteTotal']/L:.2f}"
          f"   blind:bite {t['blindUnion']/t['biteTotal']:.3f}")

# ---- calibration: real mutants vs the bite upper bound -----------------------
print("\n== calibration: emitted mutants / bite upper bound ==")
cal = [(n, MUTANTS[n][0] / targets[n]["biteTotal"]) for n in MUTANTS
       if MUTANTS[n][0] and targets.get(n, {}).get("biteTotal")]
for n, c in sorted(cal, key=lambda x: x[1]):
    print(f"  {n:26s} {c:.3f}")
vals = [c for _, c in cal]
print(f"  n={len(vals)}  median {statistics.median(vals):.3f}  mean {statistics.mean(vals):.3f}"
      f"  IQR {sorted(vals)[len(vals)//4]:.3f}-{sorted(vals)[3*len(vals)//4]:.3f}")

ta, _ = popsum("a.")
tb, _ = popsum("b.")
tall, _ = popsum("")
med = statistics.median(vals)
print(f"\n  -> if every blind site emitted exactly ONE mutant, the mutant population would grow by")
print(f"     {100*tall['blindUnion']/(tall['biteTotal']*med):.0f}% (blind / (bite x median calibration))")

# ---- per-file distribution --------------------------------------------------
print("\n== per-file distribution ==")
allrows = [r for rs in rows_by_target.values() for r in rs]
big = [r for r in allrows if r["lines"] >= 50]
def pct(vals, q):
    vals = sorted(vals); i = int(round(q * (len(vals) - 1))); return vals[i]
share = [r["blindUnion"] / (r["blindUnion"] + r["biteTotal"])
         for r in big if (r["blindUnion"] + r["biteTotal"]) > 0]
print(f"files {len(allrows)}, >=50 lines {len(big)}; blind share percentiles:")
for q in (0.25, 0.5, 0.75, 0.9, 0.95, 0.99):
    print(f"  p{int(q*100):>2} = {pct(share, q):.3f}")
print(f"  mean {statistics.mean(share):.3f}")

fco = [r for r in rows_by_target["b.FusionCache"] if r["file"].endswith("FusionCacheOptions.cs")][0]
fs = fco["blindUnion"] / (fco["blindUnion"] + fco["biteTotal"])
print(f"\nFusionCacheOptions.cs blind={fco['blindUnion']} bite={fco['biteTotal']} share={fs:.3f}"
      f"  percentile {100*sum(1 for b in share if b < fs)/len(share):.1f}")
print(f"  init={fco['initMember']} inert={fco['initMemberInert']} echo={fco['initMemberEcho']}"
      f" gThrow={fco['guardThrow']} gRet={fco['guardReturnBare']+fco['guardReturnValue']}"
      f" enum={fco['enumLower']} plain={fco['plainAssign']}")

for key, label in (("blundUnion", None),):
    pass
for key in ("blindUnion", "initMemberInert", "enumLower"):
    rank = sorted(allrows, key=lambda r: -r[key])
    pos = next(i for i, r in enumerate(rank) if r is fco)
    print(f"  rank by {key}: #{pos+1} of {len(allrows)} files"
          f"  (top {100*(pos+1)/len(allrows):.2f}%)  value={fco[key]}")

print("\n  top 12 files by inert initializer members:")
for r in sorted(allrows, key=lambda r: -r["initMemberInert"])[:12]:
    o = [n for n, rs in rows_by_target.items() if r in rs][0]
    print(f"    {o:24s} {r['file'][-58:]:58s} inert={r['initMemberInert']:4d} echo={r['initMemberEcho']:4d}")

print("\n  top 12 files by blind sites:")
for r in sorted(allrows, key=lambda r: -r["blindUnion"])[:12]:
    o = [n for n, rs in rows_by_target.items() if r in rs][0]
    print(f"    {o:24s} {r['file'][-58:]:58s} blind={r['blindUnion']:4d} bite={r['biteTotal']:5d}"
          f" share={r['blindUnion']/(r['blindUnion']+r['biteTotal']):.2f}")

# ---- files that emit nothing -------------------------------------------------
print("\n== files >=50 lines with bite == 0 ==")
for pref in ("a.", "b."):
    rs = [r for n, x in rows_by_target.items() if n.startswith(pref) for r in x if r["lines"] >= 50]
    dead = [r for r in rs if r["biteTotal"] == 0]
    db = [r for r in dead if r["blindUnion"] > 0]
    print(f"  {pref} {len(dead)}/{len(rs)} ({100*len(dead)/len(rs):.1f}%) emit nothing;"
          f" {len(db)} of those hold {sum(r['blindUnion'] for r in db)} blind sites")

print("\n== concentration of blind sites ==")
for pref in ("a.", "b."):
    rs = [r for n, x in rows_by_target.items() if n.startswith(pref) for r in x]
    tb2 = sum(r["blindUnion"] for r in rs); srt = sorted(rs, key=lambda r: -r["blindUnion"])
    for frac in (0.01, 0.05, 0.10):
        k = max(1, int(len(srt) * frac))
        print(f"  {pref} top {frac*100:>4.0f}% ({k:4d} files) hold {100*sum(r['blindUnion'] for r in srt[:k])/tb2:.1f}%")

print("\n== shape 1: files by inert-initializer-member count ==")
for pref in ("a.", "b."):
    rs = [r for n, x in rows_by_target.items() if n.startswith(pref) for r in x]
    for thr in (1, 5, 10, 20, 40):
        n = sum(1 for r in rs if r["initMemberInert"] >= thr)
        print(f"  {pref} >= {thr:2d}: {n:5d} / {len(rs)} ({100*n/len(rs):.2f}%)")

print("\n== per-shape share of the total blind set (both populations) ==")
t = tall
comp = {"S1 initializer (inert)": t["initMemberInert"], "S2 guard-with-jump": t["guardJump"],
        "S3 enum assignment (lower)": t["enumLower"], "S4 plain assignment stmt": t["plainAssign"]}
s = sum(comp.values())
for k, v in comp.items():
    print(f"  {k:30s} {v:6d}  {100*v/s:5.1f}% of the (overlapping) shape sum; blind union = {t['blindUnion']}")

print("\n== targets where a shape is ENTIRELY ABSENT ==")
for shape, key in (("S1 inert initializer", "initMemberInert"), ("S2 guard-with-jump", "guardJump"),
                   ("S3 enum (lower)", "enumLower"), ("S4 plain assignment", "plainAssign")):
    zero = [n for n in sorted(targets) if targets[n][key] == 0]
    lo = [n for n in sorted(targets) if 0 < targets[n][key] * 1000 / targets[n]["lines"] < 1]
    print(f"  {shape:22s} absent in {len(zero):2d}/{len(targets)} targets {zero}")
    print(f"  {'':22s} <1 per kLOC in {len(lo)} more")
