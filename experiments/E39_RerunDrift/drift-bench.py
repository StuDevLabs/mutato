#!/usr/bin/env python3
"""Measure the warm worker's per-rerun slowdown (#259/#294), one host at a time.

Drives ONE warm worker over its stdio protocol exactly as the orchestrator does —
spawn, COVER, then the SAME `RUN` replayed N times — and emits a per-rep timing
series. Nothing is scored: budgets are deliberately generous so no rep can be
truncated, and the mutant is never changed between reps, so any growth in the series
belongs to the host, not to the code under test.

    # instrument + bench in one go (a project pair from the corpus or tests/fixtures)
    drift-bench.py --project src/Lib/Lib.csproj --tests-project tests/Lib.Tests/Lib.Tests.csproj \
                   --host vstest --reps 40 --csv out.csv

    # bench an already-instrumented test assembly (skip the mutato build)
    drift-bench.py --tests path/to/bin/mutato-Debug/net10.0/Lib.Tests.dll --host mtp --reps 40

    # CI shape: 10 reps, fail if the last rep costs more than 3x the first
    drift-bench.py --tests ... --host xunit --reps 10 --fail-over 3.0

Exit codes: 0 = measured (and under --fail-over, within budget), 1 = harness/worker
failure — including a rep truncated by its budget, which is not a measurement, 3 = the
drift ratio exceeded --fail-over.
"""
import argparse, json, os, queue, shutil, statistics, subprocess, sys, tempfile, threading, time
from pathlib import Path

# ---------------------------------------------------------------- worker plumbing

class Worker:
    """One `dotnet exec Mutato.Cli.dll --worker` process, spoken to line by line.

    The spawn recipe mirrors WorkerPool.WorkerPsi/BuildWorkerRuntimeConfig: same
    runtimeconfig synthesis (a test project with an extra shared framework — ASP.NET
    Core — cannot start under mutato's own config) and the same env scrub, so what is
    measured here is the process the orchestrator actually runs.
    """

    def __init__(self, cli, tests, host, test_class=None):
        self.rc = self._runtimeconfig(cli, tests)
        argv = ["dotnet", "exec"]
        if self.rc:
            argv += ["--runtimeconfig", self.rc]
        argv += [cli, "--worker", "--tests", tests]
        if host:
            argv += ["--host", host]
        if test_class:
            argv += ["--test-class", test_class]
        env = dict(os.environ)
        env["TESTINGPLATFORM_TELEMETRY_OPTOUT"] = "1"
        env["DiffEngine_Disabled"] = "true"
        env["Verify_DisableClipboard"] = "true"
        env["TUNIT_DISABLE_HTML_REPORTER"] = "true"
        for k in ("GITHUB_STEP_SUMMARY", "TUNIT_AGGREGATE_DIR", "TUNIT_AGGREGATE_REPORTS"):
            env.pop(k, None)
        self.stderr_file = tempfile.NamedTemporaryFile(prefix="drift-worker-", suffix=".err", delete=False)
        self.p = subprocess.Popen(argv, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                  stderr=self.stderr_file, text=True, bufsize=1, env=env)
        # Drain stdout on a thread into a queue. A bare readline() blocks until a line or EOF,
        # so a worker that is ALIVE but silent — the exact failure this harness exists to catch —
        # would never let read_until recheck its deadline. Queued lines make every timeout real.
        self.lines = queue.Queue()
        threading.Thread(target=self._pump, daemon=True).start()

    def _pump(self):
        try:
            for line in self.p.stdout:
                self.lines.put(line)
        finally:
            self.lines.put(None)   # EOF: the worker's stdout closed

    @staticmethod
    def _runtimeconfig(cli, tests):
        """Port of WorkerPool.BuildWorkerRuntimeConfig: keep mutato's own runtimeconfig but
        add every extra shared framework the TEST assembly references."""
        test_rc, self_rc = Path(tests).with_suffix(".runtimeconfig.json"), Path(cli).with_suffix(".runtimeconfig.json")
        if not test_rc.exists() or not self_rc.exists():
            return None
        extra = [f["name"] for f in json.loads(test_rc.read_text())
                 .get("runtimeOptions", {}).get("frameworks", [])
                 if f.get("name", "").lower() != "microsoft.netcore.app"]
        if not extra:
            return None
        node = json.loads(self_rc.read_text())
        ro = node["runtimeOptions"]
        version = (ro.get("framework") or {}).get("version", "10.0.0")
        ro.pop("framework", None)
        ro["frameworks"] = [{"name": n, "version": version}
                            for n in ["Microsoft.NETCore.App"] + list(dict.fromkeys(extra))]
        out = Path(tempfile.mkstemp(prefix="drift-worker-", suffix=".runtimeconfig.json")[1])
        out.write_text(json.dumps(node))
        return str(out)

    def send(self, line):
        self.p.stdin.write(line + "\n")
        self.p.stdin.flush()

    def read_until(self, prefix, timeout=600):
        """Next line starting with `prefix`, or raise. Lines that don't match (PRG heartbeats,
        a late reply to a probe that already timed out) are skipped, never buffered as data."""
        deadline = time.monotonic() + timeout
        while True:
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise TimeoutError(f"no {prefix!r} within {timeout}s:\n" + self.stderr_tail(dying=False))
            try:
                line = self.lines.get(timeout=remaining)
            except queue.Empty:
                continue
            if line is None:
                raise RuntimeError("worker died:\n" + self.stderr_tail())
            if line.startswith(prefix):
                return line.rstrip("\n")

    def stderr_tail(self, n=40, dying=True):
        # On the EOF path the worker is on its way out: give it a moment to finish writing its
        # stack trace, or the diagnostic is empty exactly when it matters. On a TIMEOUT the pipe
        # is still open and the worker is alive-but-silent — waiting there would just pad every
        # advertised timeout by five seconds and report a duration the caller never asked for.
        if dying:
            try:
                self.p.wait(timeout=5)
            except Exception:
                pass
        try:
            self.stderr_file.flush()
            return "\n".join(Path(self.stderr_file.name).read_text(errors="replace").splitlines()[-n:])
        except Exception:
            return "(no stderr)"

    def close(self):
        try:
            self.send("BYE")
            self.p.wait(timeout=10)
        except Exception:
            self.p.kill()
        for f in (self.rc, self.stderr_file.name):
            if f:
                try: os.unlink(f)
                except OSError: pass


# ---------------------------------------------------------------- instrumentation

def instrument(cli, project, tests_project, tf, extra):
    """`mutato --baseline-only` = instrument + baseline, then stop. Leaves the
    instrumented test assembly in the project's private bin/mutato-<config> tree (build-output
    isolation, #160), which is what the worker is then pointed at."""
    argv = ["dotnet", "exec", cli, "--project", project, "--tests-project", tests_project,
            "--baseline-only", "--plain", "--no-html"] + list(extra)
    if tf:
        argv += ["--tf", tf]
    print(f"$ {' '.join(argv)}", file=sys.stderr)
    r = subprocess.run(argv, text=True, capture_output=True)
    if r.returncode != 0:
        sys.exit(f"instrumentation failed (exit {r.returncode}):\n{r.stdout}\n{r.stderr}")
    name = Path(tests_project).stem
    root = Path(tests_project).parent / "bin"
    # bin/mutato-<config>/<tfm>/ normally, but a repo on ArtifactsPath lays it out differently.
    # Search every bin/mutato-* tree and take the newest. An old bin/mutato/ is deliberately out
    # of scope: it can only hold a stale assembly.
    hits = sorted(root.glob(f"mutato-*/**/{name}.dll"), key=lambda p: p.stat().st_mtime, reverse=True)
    if not hits:
        sys.exit(f"no instrumented {name}.dll under {root}/mutato-* — did --baseline-only run?")
    return str(hits[0])


# ---------------------------------------------------------------- coverage / picking

def read_coverage(covfile):
    cov = {}
    for line in Path(covfile).read_text().splitlines():
        parts = line.split("\t")
        if parts and parts[0]:
            cov[int(parts[0])] = [u for u in parts[1:] if u]
    times = {}
    tf = Path(covfile + ".time")
    if tf.exists():
        for line in tf.read_text().splitlines():
            uid, _, ms = line.rpartition("\t")
            if uid:
                times[uid] = float(ms)
    return cov, times


def pick_mutant(cov, times, want_covering, explicit):
    """The mutant whose RUN is replayed. Default: the CHEAPEST single-covered mutant —
    the same choice #259 made (RUN 24, one covering test), so that whatever the series
    shows is host cost rather than test cost."""
    if explicit is not None:
        if explicit not in cov:
            sys.exit(f"mutant {explicit} has no coverage (covered mutants: {len(cov)})")
        return explicit, cov[explicit]
    cands = [(sum(times.get(u, 1e9) for u in uids), mid, uids)
             for mid, uids in cov.items() if len(uids) == want_covering]
    if not cands:   # no mutant with exactly that many covering tests — take the nearest
        cands = [(abs(len(uids) - want_covering) * 1e12 + sum(times.get(u, 1e9) for u in uids), mid, uids)
                 for mid, uids in cov.items() if uids]
    if not cands:
        # The suite ran but nothing recorded coverage: the host executed the tests somewhere
        # the injected MutantContext could not see them (a host that shells out rather than
        # loading in-process, e.g. xunit.runner.visualstudio against an xunit v3 assembly).
        sys.exit("no covered mutants — the host ran the suite without recording any coverage")
    _, mid, uids = min(cands)
    return mid, uids


# ---------------------------------------------------------------- the measurement

def bench(args):
    cli = str(Path(args.cli).resolve())
    tests = args.tests or instrument(cli, args.project, args.tests_project, args.tf, args.mutate_arg)
    tests = str(Path(tests).resolve())
    print(f"host={args.host or 'auto'}  tests={tests}", file=sys.stderr)

    w = Worker(cli, tests, args.host, args.test_class)
    t0 = time.perf_counter()
    ready = w.read_until("READY", timeout=args.spawn_timeout)
    spawn_s = time.perf_counter() - t0

    cov_path = tempfile.mktemp(prefix="drift-cov-")
    t0 = time.perf_counter()
    w.send(f"COVER {cov_path}")
    covered = w.read_until("COVERED ", timeout=args.cover_timeout)
    cover_s = time.perf_counter() - t0
    print(f"spawn->READY {spawn_s:.2f}s ({ready}) · COVER {cover_s:.2f}s ({covered})", file=sys.stderr)
    cov, times = read_coverage(cov_path)
    mid, uids = pick_mutant(cov, times, args.covering, args.mutant)
    baseline_ms = sum(times.get(u, 0.0) for u in uids)
    print(f"replaying mutant #{mid}: {len(uids)} covering test(s), baseline {baseline_ms:.1f}ms", file=sys.stderr)

    # Deliberately generous, and identical every rep: this measures cost, it scores nothing.
    budget = args.budget_ms
    cmd = (f"RUN {mid} {budget} {budget} 0"
           + "".join(f"\t{u}\u001f{budget}" for u in uids))

    rows, stats_ok, truncated = [], args.stats, None
    for rep in range(1, args.reps + 1):
        t0 = time.perf_counter()
        w.send(cmd)
        res = w.read_until(f"RES {mid} ", timeout=args.rep_timeout)
        ms = (time.perf_counter() - t0) * 1000
        f = res.split()
        row = {"rep": rep, "ms": round(ms, 2), "passed": int(f[2]), "failed": int(f[3]),
               "cancelled": int(f[4]) if len(f) > 4 else 0}
        if stats_ok:
            row.update(probe_stats(w) or {})
            stats_ok = "asm" in row
        rows.append(row)
        if args.verbose:
            print(f"  rep {rep:3d}  {ms:8.1f} ms" + (f"  asm={row.get('asm')} alc={row.get('alc')}"
                                                     f" heapMB={row.get('heapMB')} binds={row.get('binds')}"
                                                     if "asm" in row else ""),
                  file=sys.stderr)
        # A cancelled rep was cut off at the budget, so its time is the BUDGET, not the cost —
        # it can neither extend the series nor decide --fail-over. Stop rather than average a
        # ceiling in: the run needs a bigger --budget-ms, not more reps.
        if row["cancelled"]:
            truncated = rep
            break

    final_cover_s = None
    if args.final_cover and truncated is None:
        t0 = time.perf_counter()
        w.send(f"COVER {cov_path}2")
        w.read_until("COVERED ", timeout=args.cover_timeout)
        final_cover_s = time.perf_counter() - t0

    w.close()

    summary = summarise(rows, args, mid, uids, baseline_ms, spawn_s, cover_s, final_cover_s, tests, covered)
    emit(rows, summary, args)
    if truncated is not None:
        sys.stdout.flush()   # the summary is on stdout; keep the verdict UNDER it when piped
        print(f"ABORT: rep {truncated} of {args.reps} came back cancelled — the worker cut it off at "
              f"the {budget}ms budget, so it is a ceiling, not a measurement. Re-run with a larger "
              f"--budget-ms (the series above stops at the truncated rep).", file=sys.stderr)
        return 1
    if args.fail_over and summary["ratio"] is not None and summary["ratio"] > args.fail_over:
        print(f"FAIL: rerun cost grew {summary['ratio']:.2f}x (limit {args.fail_over}x)", file=sys.stderr)
        return 3
    return 0


def probe_stats(w):
    """Ask the worker what its process looks like right now (#298's leads: loaded
    assemblies and AssemblyLoadContext.All). Optional on both sides — a worker that
    doesn't answer just turns the columns off."""
    try:
        w.send("STATS")
        line = w.read_until("STATS ", timeout=15)
    except Exception:
        return None
    out = {}
    for kv in line.split()[1:]:
        k, _, v = kv.partition("=")
        try:
            out[k] = int(v)
        except ValueError:
            out[k] = v
    if "heap" in out:
        out["heapMB"] = round(out.pop("heap") / 1e6, 1)
    if "ws" in out:
        out["wsMB"] = round(out.pop("ws") / 1e6, 1)
    return out


def summarise(rows, args, mid, uids, baseline_ms, spawn_s, cover_s, final_cover_s, tests, covered):
    ms = [r["ms"] for r in rows]
    at = lambda n: ms[n - 1] if len(ms) >= n else None
    # Ratio from the MEDIAN of the first/last three reps, not the two endpoints: one
    # unlucky rep at either end must not decide a 13x claim (or a CI failure).
    k = min(3, len(ms))
    first, last = statistics.median(ms[:k]), statistics.median(ms[-k:])
    return {
        "host": args.host or "auto", "tests": tests, "reps": len(ms), "mutant": mid,
        "coveringTests": len(uids), "baselineMs": round(baseline_ms, 1),
        "spawnReadyS": round(spawn_s, 3), "coverS": round(cover_s, 3),
        "finalCoverS": None if final_cover_s is None else round(final_cover_s, 3),
        "coveredReply": covered,
        "rep1": at(1), "rep10": at(10), "rep20": at(20), "rep40": at(40), "repLast": ms[-1],
        "medianFirst3": round(first, 1), "medianLast3": round(last, 1),
        # Unrounded: --fail-over compares this, and rounding first turns 3.004 into 3.00 and a
        # real threshold violation into a pass. Rounding happens where it belongs, in emit().
        "ratio": last / first if first else None,
        "slopeMsPerRep": round(slope(ms), 2), "medianMs": round(statistics.median(ms), 1),
        "cancelled": sum(r["cancelled"] for r in rows),
    }


def slope(ms):
    """Least-squares ms-per-rep. The headline in #259 is a ratio, but the ratio of two
    small numbers is fragile and the slope is what a budget would have to track."""
    n = len(ms)
    if n < 2:
        return 0.0
    mx = (n - 1) / 2
    my = sum(ms) / n
    den = sum((i - mx) ** 2 for i in range(n))
    return sum((i - mx) * (v - my) for i, v in enumerate(ms)) / den if den else 0.0


def emit(rows, summary, args):
    if args.csv:
        cols = ["rep", "ms", "passed", "failed", "cancelled"] + [c for c in rows[0] if c not in
                ("rep", "ms", "passed", "failed", "cancelled")]
        with open(args.csv, "w") as f:
            f.write(",".join(cols) + "\n")
            for r in rows:
                f.write(",".join(str(r.get(c, "")) for c in cols) + "\n")
        print(f"wrote {args.csv}", file=sys.stderr)
    if args.json_out:
        Path(args.json_out).write_text(json.dumps({"summary": summary, "reps": rows}, indent=2))
        print(f"wrote {args.json_out}", file=sys.stderr)
    s = summary
    print(f"\nhost={s['host']}  mutant #{s['mutant']} ({s['coveringTests']} covering test(s), "
          f"baseline {s['baselineMs']}ms)")
    print(f"spawn->READY {s['spawnReadyS']}s · COVER {s['coverS']}s"
          + (f" · COVER after {s['reps']} reps {s['finalCoverS']}s" if s["finalCoverS"] else ""))
    picks = [("rep 1", s["rep1"]), ("rep 10", s["rep10"]), ("rep 20", s["rep20"]),
             ("rep 40", s["rep40"]), (f"rep {s['reps']}", s["repLast"])]
    print("  " + "  ·  ".join(f"{n} {v:.0f}ms" for n, v in picks if v is not None))
    ratio = "n/a" if s["ratio"] is None else f"{s['ratio']:.2f}"
    print(f"  ratio(last3/first3) {ratio}x  ·  slope {s['slopeMsPerRep']}ms/rep"
          f"  ·  median {s['medianMs']}ms  ·  cancelled {s['cancelled']}")


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    src = ap.add_argument_group("what to bench")
    src.add_argument("--tests", help="an already-instrumented test assembly (skips the mutato build)")
    src.add_argument("--project", help="target project to instrument (with --tests-project)")
    src.add_argument("--tests-project", help="its test project")
    src.add_argument("--tf", help="target framework for the instrumentation build")
    src.add_argument("--mutate-arg", action="append", default=[],
                     help="extra flag passed through to the mutato --baseline-only build (repeatable)")
    src.add_argument("--cli", default=str(Path(__file__).resolve().parents[2]
                                          / "src/Mutato.Cli/bin/Debug/net10.0/Mutato.Cli.dll"),
                     help="Mutato.Cli.dll (default: the repo's Debug build)")
    run = ap.add_argument_group("the run")
    run.add_argument("--host", help="xunit | mtp | tunit-direct | vstest (default: auto-detect)")
    run.add_argument("--test-class", help="scope the worker to one test class (a flaky or slow\n                     baseline elsewhere in the suite would otherwise decide whether COVER completes)")
    run.add_argument("--reps", type=int, default=40)
    run.add_argument("--mutant", type=int, help="replay this mutant id instead of auto-picking")
    run.add_argument("--covering", type=int, default=1,
                     help="auto-pick the cheapest mutant with this many covering tests (default 1)")
    run.add_argument("--budget-ms", type=int, default=600000,
                     help="per-RUN total/inactivity/per-test budget (default 10min: nothing may truncate)")
    run.add_argument("--stats", action="store_true",
                     help="also ask the worker for loaded-assembly / ALC / heap counts each rep")
    run.add_argument("--final-cover", action="store_true", help="re-run the whole suite after the reps")
    out = ap.add_argument_group("output")
    out.add_argument("--csv", help="per-rep timing series")
    out.add_argument("--json-out", help="summary + series as JSON")
    out.add_argument("-v", "--verbose", action="store_true", help="print each rep as it lands")
    out.add_argument("--fail-over", type=float, metavar="X",
                     help="exit 3 if median(last 3)/median(first 3) exceeds X (the CI shape)")
    tmo = ap.add_argument_group("timeouts (seconds)")
    tmo.add_argument("--spawn-timeout", type=int, default=180)
    tmo.add_argument("--cover-timeout", type=int, default=1800)
    tmo.add_argument("--rep-timeout", type=int, default=1800)
    args = ap.parse_args()

    if not args.tests and not (args.project and args.tests_project):
        ap.error("give --tests <instrumented dll>, or --project + --tests-project to instrument first")
    if not Path(args.cli).exists():
        ap.error(f"{args.cli} not found — build src/Mutato.Cli first, or pass --cli")
    if not shutil.which("dotnet"):
        ap.error("dotnet not on PATH")
    sys.exit(bench(args))


if __name__ == "__main__":
    main()
