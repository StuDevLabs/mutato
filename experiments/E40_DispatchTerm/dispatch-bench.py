#!/usr/bin/env python3
"""Decompose what a FILTERED warm rerun costs, as a function of how many tests it filters to (#329).

`SweepBudget.PerTestMs` is derived from the coverage pass — ONE UNFILTERED whole-suite run —
and every consumer spends it on a filtered rerun. #326 measured the two at 0.44 ms/test and
~2.87 ms/test on Giraffe and left the decomposition undone. This does it directly: drive one
warm worker exactly as the orchestrator does, then replay `RUN 0` (mutant id 0 = nothing
activated, so the cost is the host's, not a mutation's) over a LADDER of covering-set sizes.

    elapsed(n)  =  a  +  b * n  +  c * sum(baselines of the n tests)

`a` is the per-`RUN` fixed cost (filter re-application, per-run plumbing), `b` is the per-test
dispatch a rerun actually pays — the number the prediction needs and the coverage pass cannot
see — and `c` is how much of a coverage-pass baseline survives into a rerun at all. `b` is then
compared against `(SuiteWallMs - sum caseMs) / caseCount`, which is what ships.

`Σbaseline` is a REGRESSOR, not a subtraction. Regressing `elapsed - Σbaseline` on `n` alone
would hardcode `c = 1`, and on Giraffe `c` measures 0.009 — so `b` would silently absorb
`-0.99 × Σbaseline` spread over the ladder and report a per-test cost that is mostly the
baselines' shape. Two regressors over a ladder are near-collinear by construction, so the fit
also reports the correlation, the VIF, and `b`'s own standard error, and REFUSES to quote a
per-test term when the residuals cannot resolve it (which is what happens on NSubstitute).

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


def fit1(xs, ys):
    """Ordinary least squares of y on ONE regressor. Returns (intercept, slope, r2)."""
    k = len(xs)
    mx, my = sum(xs) / k, sum(ys) / k
    sxx = sum((x - mx) ** 2 for x in xs)
    sxy = sum((x - mx) * (v - my) for x, v in zip(xs, ys))
    b = sxy / sxx if sxx else 0.0
    a = my - b * mx
    ss_res = sum((v - (a + b * x)) ** 2 for x, v in zip(xs, ys))
    ss_tot = sum((v - my) ** 2 for v in ys)
    return a, b, (1 - ss_res / ss_tot if ss_tot else 1.0)


def fit2(ns, bases, ys):
    """OLS of y on BOTH n and Σbaseline: y = a + b·n + c·Σbaseline.

    Also returns the collinearity diagnostics, because a ladder makes `n` and `Σbaseline` rise
    together by construction and a high correlation alone does not settle whether the split is
    readable. What settles it is two things, neither of them the VIF:

    - `b` against its own standard error. A fit whose residuals are a few ms can pin a coefficient
      that a correlation of 0.99 would suggest is hopeless; a noisier one cannot.
    - the SIGN of both coefficients. `b` and `c` are costs, so a negative one is not a discovery —
      it is the collinearity trading the two off, one absorbing the other's share and the second
      going negative to compensate. NSubstitute fits `1.04·Σbaseline − 0.75·n` this way.

    `separable` is both, and `blockers` says which failed.
    """
    k = len(ys)
    mn, mb, my = sum(ns) / k, sum(bases) / k, sum(ys) / k
    dn = [x - mn for x in ns]
    db = [x - mb for x in bases]
    dy = [x - my for x in ys]
    snn = sum(x * x for x in dn)
    sbb = sum(x * x for x in db)
    snb = sum(x * y for x, y in zip(dn, db))
    sny = sum(x * y for x, y in zip(dn, dy))
    sby = sum(x * y for x, y in zip(db, dy))
    det = snn * sbb - snb * snb
    if not det or k < 4:
        # One regressor is constant, or there are too few rungs to spend a degree of freedom on
        # the second: fall back to n alone and say so rather than dividing by ~0.
        a, b, r2 = fit1(ns, ys)
        return dict(fixed_ms=a, per_test_ms=b, base_coef=None, r2=r2, pearson=None, vif=None,
                    per_test_se=None, separable=False,
                    blockers=["degenerate design: n and Σbaseline are collinear to machine "
                              "precision, or there are too few rungs to fit both"],
                    note="degenerate design (collinear or too few rungs) — fitted on n alone")
    b = (sbb * sny - snb * sby) / det
    c = (snn * sby - snb * sny) / det
    a = my - b * mn - c * mb
    resid = [v - (a + b * x + c * z) for x, z, v in zip(ns, bases, ys)]
    ss_res = sum(r * r for r in resid)
    ss_tot = sum(v * v for v in dy)
    r = snb / (snn * sbb) ** 0.5
    vif = 1 / (1 - r * r) if abs(r) < 1 else float("inf")
    # s2 spends 3 degrees of freedom (a, b, c); Var(b) = s2 * Sbb / det is the standard
    # two-regressor result, and it is the term the collinearity inflates.
    s2 = ss_res / (k - 3)
    se_b = (s2 * sbb / det) ** 0.5
    blockers = []
    if not se_b or abs(b) <= 2 * se_b:
        blockers.append(f"the per-test coefficient ({b:.3f}) is inside its own 2× standard error "
                        f"(±{2 * se_b:.3f})")
    if b < 0:
        blockers.append(f"the per-test coefficient is negative ({b:.3f} ms/test) — a cost is not")
    if c < 0:
        blockers.append(f"the Σbaseline coefficient is negative ({c:.3f}) — a cost is not")
    return dict(fixed_ms=a, per_test_ms=b, base_coef=c,
                r2=(1 - ss_res / ss_tot if ss_tot else 1.0),
                pearson=r, vif=vif, per_test_se=se_b,
                separable=not blockers, blockers=blockers, note=None,
                max_abs_residual_ms=max(abs(x) for x in resid))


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
    ap.add_argument("--min-passed-frac", type=float, default=0.9,
                    help="drop a rung whose RUN passes fewer than this fraction of the tests it "
                         "was handed (default 0.9: tolerates the few uids a host will not resolve, "
                         "rejects a rung that ran a different, smaller job than it is labelled with)")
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

    rows, short = [], {}
    for rep in range(1, args.reps + 1):
        for n in rungs:
            ms, passed, failed, cancelled = run_once(w, subsets[n], args.budget_ms)
            if cancelled:
                sys.exit(f"rep {rep} rung {n} came back CANCELLED — a ceiling, not a measurement")
            # RUN 0 activates nothing, so a rung that comes back with FEWER passes than it asked
            # for timed a SHORTER run than the one it is labelled with, and the fit would read it
            # as a cheap rung. The bound is one-sided and fractional, for two reasons: `passed`
            # ABOVE the uid count is normal (a parameterised test's rows share one uid), and a
            # handful of uids never resolve to a runnable case at all — NSubstitute skips 8 of its
            # 788 on this platform, a stable 1% that must not condemn the whole ladder. What the
            # gate is for is the collapse: a stale coverage file, or a bail that ran almost nothing.
            if failed or passed < args.min_passed_frac * n:
                short.setdefault(n, []).append((rep, passed, failed))
            rows.append(dict(rep=rep, n=n, ms=ms, passed=passed, failed=failed,
                             short=passed < args.min_passed_frac * n,
                             base_ms=base[n], excess_ms=ms - base[n]))
            print(f"  rep {rep:>2} n={n:>4} {ms:8.1f} ms  (base {base[n]:7.1f}, "
                  f"excess {ms - base[n]:8.1f})  passed={passed} failed={failed}"
                  + ("  SHORT" if passed < args.min_passed_frac * n or failed else ""),
                  file=sys.stderr)

    stats = None
    try:
        w.send("STATS")
        stats = w.read_until("STATS ", timeout=15)
    except Exception:
        pass
    w.close()

    # The fit uses the MEDIAN over reps 2..N per rung: rep 1 pays the RUN path's JIT and is
    # reported beside it rather than averaged into it.
    med = {n: statistics.median([r["ms"] for r in rows if r["n"] == n and r["rep"] > 1] or
                                [r["ms"] for r in rows if r["n"] == n]) for n in rungs}
    first = {n: next(r["ms"] for r in rows if r["n"] == n and r["rep"] == 1) for n in rungs}
    # A short rung is dropped rather than fitted: its elapsed belongs to a smaller run than its
    # `n` and `Σbaseline` claim, which is precisely the bias the two-regressor fit exists to avoid.
    # Dropped loudly — a silently narrower ladder is a worse instrument than a smaller one.
    fitted = [n for n in rungs if n not in short]
    for n, reps_short in short.items():
        r, p, fl = reps_short[0]
        print(f"DROPPED rung n={n}: {len(reps_short)}/{args.reps} reps ran short (rep {r}: "
              f"{p} passed / {fl} failed of {n} requested, floor "
              f"{args.min_passed_frac:.0%}) — uids the host would not resolve, or a failure the "
              f"run bailed on. Not fitted, not quoted.", file=sys.stderr)
    if len(fitted) < 4:
        sys.exit(f"only {len(fitted)} of {len(rungs)} rungs measured a full run — no ladder left "
                 f"to fit. Re-run the coverage pass, or narrow --ladder to widths that resolve.")

    f = fit2(fitted, [base[n] for n in fitted], [med[n] for n in fitted])
    # The one-regressor fit on `elapsed - Σbaseline`, kept only as a contrast: it is what
    # assuming every baseline is paid again in full does to the per-test term.
    ea, eb, er2 = fit1(fitted, [med[n] - base[n] for n in fitted])

    out = dict(label=args.label, tests=tests, host=args.host,
               suite_wall_ms=suite_wall_ms, cases=len(times), sum_case_ms=sum_case_ms,
               shipped_per_test_ms=shipped_term, covered=covered, stats=stats,
               rungs=rungs, fitted_rungs=fitted,
               short_rungs={n: v for n, v in short.items()},
               sum_baseline_ms=base, median_ms=med, rep1_ms=first,
               excess_fit=dict(fixed_ms=ea, per_test_ms=eb, r2=er2,
                               note="elapsed-Σbaseline on n alone; assumes base_coef=1, NOT the finding"),
               rows=rows, **f)
    if args.json_out:
        Path(args.json_out).write_text(json.dumps(out, indent=1))

    print(f"\n{'n':>5} {'Σbaseline':>10} {'median':>9} {'rep1':>9} {'÷Σbase':>7}", file=sys.stderr)
    for n in rungs:
        print(f"{n:>5} {base[n]:>10.1f} {med[n]:>9.1f} {first[n]:>9.1f} "
              f"{(med[n] / base[n] if base[n] else float('nan')):>7.2f}"
              + ("   (short — dropped)" if n in short else ""), file=sys.stderr)
    if f["base_coef"] is None:
        print(f"\nfit: {f['note']} — rerun = {f['fixed_ms']:.1f} ms + "
              f"{f['per_test_ms']:.3f} ms/test  (R2={f['r2']:.4f})", file=sys.stderr)
    else:
        print(f"\nfit: rerun = {f['fixed_ms']:.1f} ms + {f['per_test_ms']:.3f}·n + "
              f"{f['base_coef']:.3f}·Σbaseline   (R2={f['r2']:.4f}, "
              f"max |residual| {f['max_abs_residual_ms']:.1f} ms)", file=sys.stderr)
        print(f"     collinearity: r(n, Σbaseline)={f['pearson']:.4f}  VIF={f['vif']:.1f}  "
              f"se(per-test)=±{f['per_test_se']:.3f} ms/test", file=sys.stderr)
    print(f"     excess-on-n contrast (base_coef pinned to 1): {ea:.1f} ms + {eb:.3f} ms/test",
          file=sys.stderr)
    if not f["separable"]:
        print("\nNO per-test term quoted — n and Σbaseline are not separable on this ladder:\n  - "
              + "\n  - ".join(f["blockers"])
              + "\nThe split between dispatch and surviving baseline is unreadable here; the "
                "÷Σbase column is the finding.", file=sys.stderr)
    elif shipped_term:
        print(f"\nper-test dispatch {f['per_test_ms']:.2f} ms/test vs shipped term (coverage pass) "
              f"{shipped_term:.2f} → shipped under-reads by "
              f"{f['per_test_ms'] / shipped_term:.1f}x", file=sys.stderr)


if __name__ == "__main__":
    main()
