#!/usr/bin/env python3
"""What does the FIRST `RUN` in a freshly-spawned lane cost, against the tenth? (#329)

A sweep worker never runs a coverage pass — it spawns and is handed a mutant. So its first
`RUN` executes those tests for the first time in that process: discovery, JIT, whatever the
suite does once. The coverage pass's per-case baselines were measured under exactly the same
one-time costs, in a DIFFERENT process, and are then spent predicting reruns in a warm one.

This replays one mutant's covering set N times in a fresh worker with no `COVER` in front of
it — the sweep's actual shape — and prints the series. Point it at the widest covered mutant
(LPT hands those out first, so they land where the worker is coldest) and at a narrow one.

    lane-warmup-probe.py --tests .../X.Tests.dll --host vstest --covfile /tmp/cov --reps 10
"""
import argparse, json, statistics, sys, time
from pathlib import Path
import importlib.util as _ilu

_spec = _ilu.spec_from_file_location(
    "driftbench", Path(__file__).resolve().parent.parent / "E39_RerunDrift" / "drift-bench.py")
_db = _ilu.module_from_spec(_spec)
_spec.loader.exec_module(_db)
Worker, read_coverage = _db.Worker, _db.read_coverage


def series(cli, tests, host, uids, reps, budget_ms, cover_first=False):
    w = Worker(cli, tests, host)
    w.read_until("READY ", timeout=300)
    cover_ms = None
    if cover_first:
        import tempfile
        t0 = time.monotonic()
        w.send(f"COVER {tempfile.mktemp(prefix='warmup-cov-')}")
        w.read_until("COVERED ", timeout=1800)
        cover_ms = (time.monotonic() - t0) * 1000
    out = []
    body = "".join(f"\t{u}\x1f0" for u in uids)
    for _ in range(reps):
        t0 = time.monotonic()
        w.send(f"RUN 0 {budget_ms} 0 0{body}")
        w.read_until("RES 0 ", timeout=600)
        out.append((time.monotonic() - t0) * 1000)
    w.close()
    return out, cover_ms


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--cli", default="src/Mutato.Cli/bin/Debug/net10.0/Mutato.Cli.dll")
    ap.add_argument("--tests", required=True)
    ap.add_argument("--host")
    ap.add_argument("--covfile", required=True, help="a coverage file from an earlier pass")
    ap.add_argument("--widths", default="0,6,1", help="covering-set widths to probe; 0 = the widest")
    ap.add_argument("--reps", type=int, default=10)
    ap.add_argument("--budget-ms", type=int, default=600000)
    ap.add_argument("--also-covered", action="store_true",
                    help="repeat each width in a worker that ran COVER first, for the contrast")
    ap.add_argument("--json-out")
    args = ap.parse_args()

    cli = str(Path(args.cli).resolve())
    cov, times = read_coverage(args.covfile)
    out = []
    for want in [int(x) for x in args.widths.split(",")]:
        mid, uids = max(cov.items(), key=lambda kv: len(kv[1])) if want == 0 else \
            min(cov.items(), key=lambda kv: (abs(len(kv[1]) - want), kv[0]))
        base = sum(times.get(u, 0) for u in uids)
        for covered in ([False, True] if args.also_covered else [False]):
            s, cover_ms = series(cli, args.tests, args.host, uids, args.reps, args.budget_ms, covered)
            row = dict(mutant=mid, covering=len(uids), sum_baseline_ms=round(base, 1),
                       cover_first=covered, cover_ms=cover_ms, series=[round(x, 1) for x in s],
                       first_ms=round(s[0], 1), median_rest_ms=round(statistics.median(s[1:]), 1) if len(s) > 1 else None)
            out.append(row)
            print(f"#{mid} n={len(uids)} base={base:.0f}ms cover_first={covered}: "
                  f"first={s[0]:.0f} ms · rest median={row['median_rest_ms']} ms · "
                  f"series {[round(x) for x in s]}", file=sys.stderr)
    if args.json_out:
        Path(args.json_out).write_text(json.dumps(out, indent=1))


if __name__ == "__main__":
    main()
