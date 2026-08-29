#!/usr/bin/env python3
import csv, glob, os
OUT = "/tmp/corpus354/out"
DEST = "/Users/stuart/conductor/repos/mutation-testing-play/.claude/worktrees/agent-ad73a41c3319661c1/experiments/E38_SiteHistogram/results.csv"
MUT = {"a.Polly.Core":394,"a.NSubstitute":743,"a.Cake.Core":2198,"a.OpenMcdf":1119,
       "a.Serilog.AspNetCore":20,"a.Carter":143,"a.Alba":345,"a.FastEndpoints":1347,
       "a.Swashbuckle.Swagger":30,"a.Spackle":293,"a.Splat.Drawing":117,"a.RESPite":579,
       "a.Dekaf":3162,"a.ZLinq":1786,"a.SuperLinq":1883,"a.Shouldly":1844,"a.LunrCore":661,
       "a.Nerdbank.MessagePack":3545,"a.ParsecSharp":220,"a.LocalSqsSnsMessaging":657}
COLS = ["files","lines","initMember","initMemberInert","initMemberQuiet","initMemberEcho",
        "guardThrow","guardReturnBare","guardReturnValue","guardLeading","guardCondInert",
        "guardQuiet","callStmt","guardCallNamed","enumLower","enumUpper","assignStmt",
        "plainAssign","plainAssignQuiet","coalesceAssign","blindUnion","biteTotal","numericLiteral"]
rows = []
for p in sorted(glob.glob(os.path.join(OUT, "*.files.csv"))):
    name = os.path.basename(p)[:-len(".files.csv")]
    with open(p) as f:
        rs = list(csv.DictReader(f))
    t = {k: sum(int(r[k]) for r in rs) for k in COLS if k != "files"}
    t["files"] = len(rs)
    t["target"] = name
    t["mutantsEmitted"] = MUT.get(name, "")
    rows.append(t)
with open(DEST, "w", newline="") as f:
    w = csv.DictWriter(f, fieldnames=["target"] + COLS + ["mutantsEmitted"])
    w.writeheader()
    for r in sorted(rows, key=lambda r: r["target"]):
        w.writerow(r)
print("wrote", DEST, len(rows), "targets")
