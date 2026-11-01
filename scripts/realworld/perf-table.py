#!/usr/bin/env python3
"""Read perf-run.sh's output. See docs/PERFORMANCE-PLAN.md.

usage: perf-table.py [--dir RUNS] [--only LABEL]        one row per run, oldest first
       perf-table.py [--dir RUNS] --flips A B           verdict flips between two runs
       perf-table.py [--dir RUNS] --cost LABEL          warm lane time by verdict kind
       perf-table.py --sample-cpu FILE                  write seconds,busy-cores each second
"""
import argparse
import collections
import glob
import os
import re
import sys
import time


def parse_wall(text):
    m = re.search(r'Elapsed.*: (\S+)', text)
    if not m:
        return None
    return sum(float(x) * 60 ** i for i, x in enumerate(reversed(m.group(1).split(':'))))


def parse_run(log, timing):
    """The numbers in one run's log and /usr/bin/time output. None for a field the run never reached."""
    def phase(name):
        m = re.search(name + r'\s+([\d.]+)s', log)
        return float(m.group(1)) if m else None

    lanes = re.search(r'(\d+) warm lanes(?: · (\d+) respawns)? · (\d+) mutants @ ~(\d+) ms(?: · (\d+) cold)?', log)
    hard = re.search(r'hangs\s+(\d+) hard', log)
    score = re.search(r'score\s+([\d.]+)%', log)
    status = re.search(r'Exit status: (\d+)', timing)
    return dict(
        rc=int(status.group(1)) if status else 0,
        wall=parse_wall(timing),
        cpu=sum(float(x) for x in re.findall(r'(?:User|System) time \(seconds\): (\S+)', timing)),
        build=phase('build'), coverage=phase('coverage'), warm=phase('warm'), cold=phase(r' cold'),
        lanes=int(lanes.group(1)) if lanes else None,
        respawns=int(lanes.group(2) or 0) if lanes else None,
        mutants=int(lanes.group(3)) if lanes else None,
        cold_runs=int(lanes.group(5) or 0) if lanes else None,
        hard_kills=int(hard.group(1)) if hard else 0,
        score=float(score.group(1)) if score else None)


def parse_verdicts(lines):
    """id -> (status, kind, elapsed ms). The symbol field can hold a newline or a '|', so a row is
    read from both ends and anything that doesn't fit is skipped."""
    rows = {}
    for line in lines:
        f = line.rstrip('\n').split('|')
        if len(f) >= 11 and f[0].isdigit() and f[-1].isdigit() and f[-2].isdigit():
            rows[int(f[0])] = (f[1], f[2], int(f[-1]))
    return rows


def flips(a, b):
    """(a's status, b's status) -> count, for mutants scored in both runs with different statuses."""
    return collections.Counter((a[i][0], b[i][0]) for i in a.keys() & b.keys() if a[i][0] != b[i][0])


def fmt(value, spec='.1f'):
    return '-' if value is None else format(value, spec)


def read(path):
    with open(path, errors='replace') as f:
        return f.read()


def table(runs_dir, only):
    print(f"{'run':28}{'rc':>3}{'wall':>8}{'cpu':>7}{'build':>7}{'cov':>7}{'warm':>8}{'tail':>7}"
          f"{'mutants':>8}{'lanes':>6}{'cold':>5}{'hard':>5}{'score':>7}")
    for path in sorted(glob.glob(os.path.join(runs_dir, '*.time')), key=os.path.getmtime):
        name = os.path.basename(path)[:-5]
        if only and name != only:
            continue
        r = parse_run(read(os.path.join(runs_dir, name + '.log')), read(path))
        print(f"{name:28}{r['rc']:>3}{fmt(r['wall']):>8}{fmt(r['cpu'], '.0f'):>7}{fmt(r['build']):>7}"
              f"{fmt(r['coverage']):>7}{fmt(r['warm']):>8}{fmt(r['cold']):>7}{fmt(r['mutants'], 'd'):>8}"
              f"{fmt(r['lanes'], 'd'):>6}{fmt(r['cold_runs'], 'd'):>5}{r['hard_kills']:>5}{fmt(r['score']):>7}")


def verdicts(runs_dir, label):
    with open(os.path.join(runs_dir, label + '.verdicts'), errors='replace') as f:
        return parse_verdicts(f)


def show_flips(runs_dir, a, b):
    va, vb = verdicts(runs_dir, a), verdicts(runs_dir, b)
    moved = flips(va, vb)
    print(f"{sum(moved.values())} of {len(va.keys() & vb.keys())} warm verdicts differ between {a} and {b}")
    for (x, y), n in moved.most_common():
        print(f"  {n:5} {x} -> {y}")


def show_cost(runs_dir, label):
    groups = collections.defaultdict(list)
    for status, kind, ms in verdicts(runs_dir, label).values():
        groups[f'{kind}/{status}'].append(ms)
    total = sum(map(sum, groups.values())) or 1
    print(f"{label}: {total / 1000:.0f} warm lane-seconds")
    for key, ms in sorted(groups.items(), key=lambda kv: -sum(kv[1])):
        ms.sort()
        print(f"  {key:24} n={len(ms):5} {100 * sum(ms) / total:4.0f}%  median {ms[len(ms) // 2]} ms")


def sample_cpu(path):
    def read_stat():
        with open('/proc/stat') as f:
            v = list(map(int, f.readline().split()[1:8]))
        return sum(v), v[3] + v[4]

    start = time.time()
    before = read_stat()
    with open(path, 'w', buffering=1) as out:
        while True:
            time.sleep(1)
            now = read_stat()
            busy = 1 - (now[1] - before[1]) / max(now[0] - before[0], 1)
            out.write(f'{time.time() - start:.0f},{busy * os.cpu_count():.1f}\n')
            before = now


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--dir', default=os.path.expanduser(os.path.join(
        os.environ.get('PERF_DIR', '~/.cache/perf-trials'), 'runs')))
    ap.add_argument('--only')
    ap.add_argument('--flips', nargs=2, metavar=('A', 'B'))
    ap.add_argument('--cost')
    ap.add_argument('--sample-cpu')
    a = ap.parse_args()
    if a.sample_cpu:
        sample_cpu(a.sample_cpu)
    elif a.flips:
        show_flips(a.dir, *a.flips)
    elif a.cost:
        show_cost(a.dir, a.cost)
    else:
        table(a.dir, a.only)


if __name__ == '__main__':
    sys.exit(main())
