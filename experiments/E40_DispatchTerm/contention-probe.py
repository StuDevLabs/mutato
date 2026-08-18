#!/usr/bin/env python3
"""What does a wide mutant's rerun cost as a function of how many lanes share the machine (#329)?

`dispatch-bench.py` measures one worker ALONE. A real sweep runs `ProcessorCount - 1` warm
lanes and overlaps the cold phase on top, and the 1388 ms #320 recorded for Giraffe's widest
mutant is an in-sweep number. This probe holds the RUN fixed — the same covering set, the same
worker, nothing activated — and varies only the number of BACKGROUND lanes replaying the same
work, so whatever moves is the machine and not the mutant.

    contention-probe.py --tests .../X.Tests.dll --host vstest --lanes 0,2,4,7,10 --reps 5

Background lanes need no COVER: `RUN` filters by uid and never reads the coverage map, so a
freshly-spawned worker can start replaying the probe's own covering set immediately. Each
level is measured only after the background has been running long enough to be past its own
first-touch costs, so what the probe sees is steady-state pressure rather than 10 processes
JIT-ing at once.
"""
import argparse, json, statistics, sys, tempfile, threading, time
from pathlib import Path
import importlib.util as _ilu

_spec = _ilu.spec_from_file_location(
    "driftbench", Path(__file__).resolve().parent.parent / "E39_RerunDrift" / "drift-bench.py")
_db = _ilu.module_from_spec(_spec)
_spec.loader.exec_module(_db)
Worker, read_coverage, instrument = _db.Worker, _db.read_coverage, _db.instrument


# A probe run counts as a sample only if it passed at least this fraction of the tests it was
# handed — see the check at the measurement loop.
MIN_PASSED_FRAC = 0.9


def run_cmd(uids, budget_ms, per_test_ms=0):
    tests = "".join(f"\t{u}\x1f{per_test_ms}" for u in uids)
    return f"RUN 0 {budget_ms} 0 0{tests}"


def timed_run(w, uids, budget_ms):
    t0 = time.monotonic()
    w.send(run_cmd(uids, budget_ms))
    line = w.read_until("RES 0 ", timeout=max(60, budget_ms / 1000 + 30))
    return (time.monotonic() - t0) * 1000, line


class Background:
    """L worker processes replaying the same RUN in a loop until stopped.

    A lane that dies takes its load with it, and the probe would go on labelling the level with
    the number of lanes it ASKED for — attributing 7 lanes' contention to `lanes=10`, in the one
    direction that makes the finding look bigger. So a dying lane records its error instead of
    exiting quietly, and `unhealthy()` is what the caller checks before accepting any samples.
    """

    def __init__(self, cli, tests, host, uids, budget_ms, lanes):
        self.stop = threading.Event()
        self.workers, self.threads, self.reps = [], [], [0] * lanes
        self.errors = [None] * lanes
        for i in range(lanes):
            w = Worker(cli, tests, host)
            w.read_until("READY ", timeout=300)
            self.workers.append(w)
            t = threading.Thread(target=self._loop, args=(i, w, uids, budget_ms), daemon=True)
            t.start()
            self.threads.append(t)

    def _loop(self, i, w, uids, budget_ms):
        while not self.stop.is_set():
            try:
                w.send(run_cmd(uids, budget_ms))
                w.read_until("RES 0 ", timeout=600)
                self.reps[i] += 1
            except Exception as e:
                if not self.stop.is_set():
                    self.errors[i] = f"{type(e).__name__}: {e}"
                return

    def unhealthy(self, since=None):
        """(lane, why) for every lane that failed, died, or — given a `since` snapshot of the rep
        counters — did not complete a single rerun over the window. The last catches an alive but
        wedged lane, which applies no load while still counting towards the level."""
        out = []
        for i, t in enumerate(self.threads):
            if self.errors[i]:
                out.append((i, self.errors[i]))
            elif not t.is_alive():
                out.append((i, "lane thread exited"))
            elif since is not None and self.reps[i] <= since[i]:
                out.append((i, f"no rerun completed during the level (still at {self.reps[i]})"))
        return out

    def close(self):
        self.stop.set()
        for w in self.workers:
            try: w.p.kill()
            except Exception: pass


def fail_level(bg, lanes, when, since=None):
    """Abort rather than record a level whose lane count is not what it says. A level measured
    under fewer lanes than requested is worse than a missing one: it lands in the table as
    evidence for a contention curve it did not experience."""
    bad = bg.unhealthy(since)
    if not bad:
        return
    bg.close()
    sys.exit(f"lanes={lanes}: {len(bad)} of {lanes} background lane(s) unhealthy {when} — "
             + "; ".join(f"lane {i}: {why}" for i, why in bad)
             + f". The level cannot be measured at {lanes} lanes; nothing recorded.")


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--cli", default="src/Mutato.Cli/bin/Debug/net10.0/Mutato.Cli.dll")
    ap.add_argument("--tests", required=True)
    ap.add_argument("--host")
    ap.add_argument("--lanes", default="0,2,4,7,10")
    ap.add_argument("--reps", type=int, default=5)
    ap.add_argument("--settle-s", type=float, default=6.0)
    ap.add_argument("--budget-ms", type=int, default=600000)
    ap.add_argument("--covering", type=int, default=0, help="0 = the widest covered mutant")
    ap.add_argument("--json-out")
    args = ap.parse_args()

    cli = str(Path(args.cli).resolve())
    probe = Worker(cli, args.tests, args.host)
    probe.read_until("READY ", timeout=300)
    covfile = tempfile.mktemp(prefix="contention-cov-")
    t0 = time.monotonic()
    probe.send(f"COVER {covfile}")
    probe.read_until("COVERED ", timeout=1800)
    suite_wall_ms = (time.monotonic() - t0) * 1000
    cov, times = read_coverage(covfile)

    target = max(cov.items(), key=lambda kv: len(kv[1])) if not args.covering else \
        min(((abs(len(u) - args.covering), m, u) for m, u in cov.items()), key=lambda t: t[0])[1:]
    mid, uids = (target[0], target[1]) if isinstance(target, tuple) else target
    base = sum(times.get(u, 0) for u in uids)
    print(f"COVER {suite_wall_ms:.0f} ms · {len(times)} cases · sum(caseMs)={sum(times.values()):.0f}\n"
          f"probe mutant #{mid}: {len(uids)} covering tests, sum baselines {base:.1f} ms", file=sys.stderr)

    levels = [int(x) for x in args.lanes.split(",")]
    results = []
    for lanes in levels:
        bg = Background(cli, args.tests, args.host, uids, args.budget_ms, lanes) if lanes else None
        if bg:
            time.sleep(args.settle_s)
            fail_level(bg, lanes, "during settle")
        before = list(bg.reps) if bg else None
        series = []
        for r in range(args.reps):
            ms, line = timed_run(probe, uids, args.budget_ms)
            # Short or truncated only, and fractional: `passed` above the uid count is a
            # parameterised test's rows expanding, and a few uids never resolve to a runnable case.
            f = line.split()
            if int(f[3]) or int(f[2]) < MIN_PASSED_FRAC * len(uids) or (len(f) > 4 and f[4] == "1"):
                sys.exit(f"lanes={lanes} rep {r + 1}: probe RES {line.strip()!r} against "
                         f"{len(uids)} requested tests — a short or truncated run, not a sample")
            series.append(ms)
        # Only now are the samples admissible: every background lane has to have survived the
        # whole level AND turned over at least once inside it, or `lanes` is a fiction.
        if bg:
            fail_level(bg, lanes, "during the measurement", since=before)
        bg_reps = sum(bg.reps) if bg else 0
        if bg:
            bg.close()
            time.sleep(1.0)
        med = statistics.median(series)
        results.append(dict(lanes=lanes, median_ms=med, series=[round(s, 1) for s in series],
                            bg_reps=bg_reps))
        print(f"  lanes={lanes:>3}  median {med:8.1f} ms  "
              f"({', '.join(f'{s:.0f}' for s in series)})  bg reruns={bg_reps}", file=sys.stderr)

    probe.close()
    quiet = results[0]["median_ms"] if levels[0] == 0 else None
    out = dict(tests=args.tests, host=args.host, suite_wall_ms=suite_wall_ms,
               cases=len(times), sum_case_ms=sum(times.values()), mutant=mid,
               covering=len(uids), sum_baseline_ms=base, results=results)
    if args.json_out:
        Path(args.json_out).write_text(json.dumps(out, indent=1))
    if quiet:
        print("\nlanes  median ms  vs quiet", file=sys.stderr)
        for r in results:
            print(f"{r['lanes']:>5} {r['median_ms']:>10.1f} {r['median_ms'] / quiet:>9.2f}x", file=sys.stderr)


if __name__ == "__main__":
    main()
