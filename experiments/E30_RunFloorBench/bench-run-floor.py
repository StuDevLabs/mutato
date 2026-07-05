#!/usr/bin/env python3
"""Micro-benchmark the warm worker's per-RUN floor.

Spawns one worker, runs COVER to get the mutant->tests map and per-test baselines,
picks mutants with exactly one fast covering test, then replays RUN for the same
mutant many times and reports the RES latency distribution (= per-RUN pipeline
floor + one fast test's execution).
"""
import subprocess, sys, time, statistics, tempfile, os

CLI = sys.argv[1]      # Mutato.Cli.dll
TESTS = sys.argv[2]    # test assembly
HOST = sys.argv[3] if len(sys.argv) > 3 else "xunit"
N = int(sys.argv[4]) if len(sys.argv) > 4 else 100

p = subprocess.Popen(["dotnet", "exec", CLI, "--worker", "--tests", TESTS, "--host", HOST],
                     stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True, bufsize=1)

def read_until(prefix, timeout=300):
    t0 = time.time()
    while time.time() - t0 < timeout:
        line = p.stdout.readline()
        if not line: raise RuntimeError("worker died")
        if line.startswith(prefix): return line.strip()
    raise TimeoutError(prefix)

t0 = time.time()
ready = read_until("READY")
print(f"spawn->READY: {time.time()-t0:.2f}s  ({ready})")

cov = tempfile.mktemp()
t0 = time.time()
p.stdin.write(f"COVER {cov}\n"); p.stdin.flush()
covered = read_until("COVERED ")
print(f"COVER: {time.time()-t0:.2f}s  ({covered})")

# mutant id -> covering uids
covmap = {}
for l in open(cov):
    sp = l.rstrip("\n").split("\t")
    covmap[int(sp[0])] = [u for u in sp[1:] if u]
case_ms = {}
for l in open(cov + ".time"):
    uid, ms = l.rstrip("\n").split("\t")
    case_ms[uid] = float(ms)

# pick single-covered mutants with the fastest baseline tests
singles = sorted(((case_ms.get(u[0], 1e9), mid, u[0]) for mid, u in covmap.items() if len(u) == 1))
if not singles:
    print("no single-covered mutants; falling back to smallest covering set")
    singles = sorted(((sum(case_ms.get(x, 1e9) for x in u), mid, u[0]) for mid, u in covmap.items() if u))
base_ms, mid, uid = singles[0]
print(f"benchmark mutant #{mid}, 1 covering test baseline {base_ms:.1f}ms")

lat = []
for i in range(N):
    t0 = time.perf_counter()
    p.stdin.write(f"RUN {mid} 10000 10000 0\t{uid}\x1f10000\n"); p.stdin.flush()
    read_until(f"RES {mid} ")
    lat.append((time.perf_counter() - t0) * 1000)

lat_sorted = sorted(lat)
def pct(q): return lat_sorted[min(len(lat_sorted)-1, int(q*len(lat_sorted)))]
print(f"RUN latency over {N} iters (host={HOST}): "
      f"min {lat_sorted[0]:.1f}  p50 {pct(.5):.1f}  p90 {pct(.9):.1f}  p99 {pct(.99):.1f}  max {lat_sorted[-1]:.1f} ms")
print(f"first-iteration (JIT) latency: {lat[0]:.1f} ms")
print(f"=> per-RUN floor ~= p50 - baseline = {pct(.5)-base_ms:.1f} ms")

# also try a mutant covered by ~10 fast tests to see marginal per-test cost
multi = sorted(((sum(case_ms.get(x, 1e9) for x in u), mid2, u) for mid2, u in covmap.items() if 8 <= len(u) <= 15))
if multi:
    s_ms, mid2, uids = multi[0]
    payload = "\t".join(f"{u}\x1f10000" for u in uids)
    lat2 = []
    for i in range(N // 2):
        t0 = time.perf_counter()
        p.stdin.write(f"RUN {mid2} 10000 10000 0\t{payload}\n"); p.stdin.flush()
        read_until(f"RES {mid2} ")
        lat2.append((time.perf_counter() - t0) * 1000)
    l2 = sorted(lat2)
    print(f"multi ({len(uids)} tests, baseline sum {s_ms:.1f}ms): p50 {l2[len(l2)//2]:.1f} ms")

p.stdin.write("BYE\n"); p.stdin.flush()
p.wait(5)
os.unlink(cov)
