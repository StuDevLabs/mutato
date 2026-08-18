#!/usr/bin/env python3
"""Decompose what a FILTERED warm rerun costs, as a function of how many tests it filters to (#329).

`SweepBudget.PerTestMs` is derived from the coverage pass — ONE UNFILTERED whole-suite run —
and every consumer spends it on a filtered rerun. #326 measured the two at 0.44 ms/test and
~2.87 ms/test on Giraffe and left the decomposition undone. This does it directly: drive one
warm worker exactly as the orchestrator does, then replay `RUN 0` (mutant id 0 = nothing
activated, so the cost is the host's, not a mutation's) over a LADDER of covering-set sizes.

    elapsed(n) - sum(baselines of the n tests)  =  a  +  b * n

`a` is the per-`RUN` fixed cost (filter re-application, per-run plumbing) and `b` is the
per-test dispatch a rerun actually pays — the number the prediction needs and the coverage
pass cannot see. Both are then compared against `(SuiteWallMs - sum caseMs) / caseCount`,
which is what ships.

    dispatch-bench.py --tests path/to/bin/mutato/Debug/net10.0/X.Tests.dll --host vstest \
                      --ladder 1,2,4,8,16,32,64,128,256 --reps 5 --json-out out.json

Reps are ROUND-ROBIN over the ladder, not blocked per rung: any residual time-trend in the
worker (the thing #259 was) then spreads evenly over the rungs instead of masquerading as
slope. Rep 1 of each rung is reported separately for the same reason in reverse — the first
`RUN` in a process pays JIT that no later one does, and a two-point calibration that swallowed
it would over-read `a`.

Exit codes: 0 = measured, 1 = harness/worker failure (including a truncated rep, which is a
ceiling and not a measurement).
"""
import argparse, json, statistics, sys, tempfile, time
from pathlib import Path

# E39's worker driver is the spawn recipe the orchestrator uses — reuse it rather than
# re-porting WorkerPool a second time. `drift-bench.py` is not an importable module name
# (hyphen), so it loads by path.
import importlib.util as _ilu
_spec = _ilu.spec_from_file_location(
    "driftbench", Path(__file__).resolve().parent.parent / "E39_RerunDrift" / "drift-bench.py")
_db = _ilu.module_from_spec(_spec)
_spec.loader.exec_module(_db)
Worker, read_coverage, instrument = _db.Worker, _db.read_coverage, _db.instrument


def ladder_uids(times, n):
    """n uids, spread evenly over the suite ordered by baseline duration. Stratified rather
    than "the n cheapest": a subset drawn from one end of the duration distribution would make
    sum(baselines) a biased stand-in for the whole suite's, and the fit would absorb the bias
    into `b`."""
    ordered = [u for u, _ in sorted(times.items(), key=lambda kv: (kv[1], kv[0]))]
    N = len(ordered)
    if n >= N:
        return ordered
    if n == 1:
        return [ordered[N // 2]]
    return [ordered[round(i * (N - 1) / (n - 1))] for i in range(n)]


def run_once(w, uids, budget_ms):
    """One filtered rerun with nothing activated. Returns (elapsed_ms, passed, failed)."""
    tests = "".join(f"\t{u}\x1f0" for u in uids)
    t0 = time.monotonic()
    w.send(f"RUN 0 {budget_ms} 0 0{tests}")
    line = w.read_until("RES 0 ", timeout=max(60, budget_ms / 1000 + 30))
    ms = (time.monotonic() - t0) * 1000
    f = line.split(" ")
    return ms, int(f[2]), int(f[3]), f[4] == "1" if len(f) > 4 else False


def fit(points):
    """Ordinary least squares of y on n. Returns (intercept, slope, r2)."""
    n = [p[0] for p in points]
    y = [p[1] for p in points]
    k = len(points)
    mx, my = sum(n) / k, sum(y) / k
    sxx = sum((x - mx) ** 2 for x in n)
    sxy = sum((x - mx) * (v - my) for x, v in zip(n, y))
    b = sxy / sxx if sxx else 0.0
    a = my - b * mx
    ss_res = sum((v - (a + b * x)) ** 2 for x, v in zip(n, y))
    ss_tot = sum((v - my) ** 2 for v in y)
    return a, b, (1 - ss_res / ss_tot if ss_tot else 1.0)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--cli", default="src/Mutato.Cli/bin/Debug/net10.0/Mutato.Cli.dll")
    ap.add_argument("--tests", help="already-instrumented test assembly")
    ap.add_argument("--project"), ap.add_argument("--tests-project"), ap.add_argument("--tf")
    ap.add_argument("--mutate-arg", action="append", default=[])
    ap.add_argument("--host")
    ap.add_argument("--test-class")
    ap.add_argument("--ladder", default="1,2,4,8,16,32,64,128,256")
    ap.add_argument("--reps", type=int, default=5)
    ap.add_argument("--budget-ms", type=int, default=600000)
    ap.add_argument("--label", default="")
    ap.add_argument("--json-out")
    args = ap.parse_args()

    cli = str(Path(args.cli).resolve())
    tests = args.tests or instrument(cli, args.project, args.tests_project, args.tf, args.mutate_arg)
    w = Worker(cli, tests, args.host, args.test_class)
    w.read_until("READY ", timeout=300)

    covfile = tempfile.mktemp(prefix="dispatch-cov-")
    t0 = time.monotonic()
    w.send(f"COVER {covfile}")
    covered = w.read_until("COVERED ", timeout=1800)
    suite_wall_ms = (time.monotonic() - t0) * 1000
    cov, times = read_coverage(covfile)
    sum_case_ms = sum(times.values())
    shipped_term = max(0.0, (suite_wall_ms - sum_case_ms) / len(times)) if times else 0.0
    print(f"COVER: {suite_wall_ms:.0f} ms wall · {len(times)} measured cases · "
          f"sum(caseMs)={sum_case_ms:.0f} · shipped PerTestMs={shipped_term:.2f}", file=sys.stderr)

    rungs = [n for n in (int(x) for x in args.ladder.split(",")) if n <= len(times)]
    if len(times) not in rungs:
        rungs.append(len(times))
    subsets = {n: ladder_uids(times, n) for n in rungs}
    base = {n: sum(times[u] for u in subsets[n]) for n in rungs}

    rows = []
    for rep in range(1, args.reps + 1):
        for n in rungs:
            ms, passed, failed, cancelled = run_once(w, subsets[n], args.budget_ms)
            if cancelled:
                sys.exit(f"rep {rep} rung {n} came back CANCELLED — a ceiling, not a measurement")
            rows.append(dict(rep=rep, n=n, ms=ms, passed=passed, failed=failed,
                             base_ms=base[n], excess_ms=ms - base[n]))
            print(f"  rep {rep:>2} n={n:>4} {ms:8.1f} ms  (base {base[n]:7.1f}, "
                  f"excess {ms - base[n]:8.1f})  passed={passed} failed={failed}", file=sys.stderr)

    stats = None
    try:
        w.send("STATS")
        stats = w.read_until("STATS ", timeout=15)
    except Exception:
        pass
    w.close()

    # The fit uses the MEDIAN over reps 2..N per rung: rep 1 pays the RUN path's JIT and is
    # reported beside it rather than averaged into it.
    med = {n: statistics.median([r["excess_ms"] for r in rows if r["n"] == n and r["rep"] > 1] or
                                [r["excess_ms"] for r in rows if r["n"] == n]) for n in rungs}
    first = {n: next(r["excess_ms"] for r in rows if r["n"] == n and r["rep"] == 1) for n in rungs}
    a, b, r2 = fit([(n, med[n]) for n in rungs])

    out = dict(label=args.label, tests=tests, host=args.host,
               suite_wall_ms=suite_wall_ms, cases=len(times), sum_case_ms=sum_case_ms,
               shipped_per_test_ms=shipped_term, covered=covered, stats=stats,
               rungs=rungs, median_excess_ms=med, rep1_excess_ms=first,
               fixed_ms=a, per_test_ms=b, r2=r2, rows=rows)
    if args.json_out:
        Path(args.json_out).write_text(json.dumps(out, indent=1))

    print(f"\n{'n':>5} {'median excess':>14} {'rep1 excess':>12} {'per test':>10}", file=sys.stderr)
    for n in rungs:
        print(f"{n:>5} {med[n]:>14.1f} {first[n]:>12.1f} {med[n] / n:>10.2f}", file=sys.stderr)
    print(f"\nfit: excess = {a:.1f} ms + {b:.2f} ms/test   (R2={r2:.4f})", file=sys.stderr)
    print(f"shipped term (coverage pass): {shipped_term:.2f} ms/test → "
          f"under-reads the rerun's by {b / shipped_term:.1f}x" if shipped_term else "", file=sys.stderr)


if __name__ == "__main__":
    main()
