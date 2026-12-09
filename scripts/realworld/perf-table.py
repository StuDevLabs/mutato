#!/usr/bin/env python3
"""Read perf-run.sh's output. See docs/PERFORMANCE-PLAN.md.

usage: perf-table.py [--dir RUNS] [--only LABEL]        one row per run, oldest first
       perf-table.py [--dir RUNS] --flips A B           verdict flips between two runs
       perf-table.py [--dir RUNS] --cost LABEL          warm lane time by verdict kind
       perf-table.py --trace FILE                       phases, lanes and cold runs from a run trace
       perf-table.py --sample-cpu FILE                  write seconds,busy-cores each second

A run with a trace (<label>.trace.jsonl, docs/TRACING.md) is read from it. The log and verdict-log
scraping below is only for runs from before there was one.
"""
import argparse
import collections
import glob
import json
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


def read_trace(path):
    """Spans (name, start ms, duration ms or None if it never stopped, parent, tags), and moments."""
    spans, points = {}, []
    with open(path, errors='replace') as f:
        for line in f:
            try:
                d = json.loads(line)
            except ValueError:
                continue  # a run killed mid-write leaves at most one partial last line
            if d['ev'] == 'start':
                spans[d['span']] = dict(name=d['name'], ms=d['ms'], dur=None, parent=d.get('parent'),
                                        tags=d.get('tags', {}))
            elif d['ev'] == 'stop' and d['span'] in spans:
                spans[d['span']].update(dur=d['dur_ms'], tags=d.get('tags', {}))
            elif d['ev'] == 'point':
                points.append(d)
    return list(spans.values()), points


def named(spans, name):
    return [s for s in spans if s['name'] == name]


def percentile(values, p):
    values = sorted(values)
    return values[min(len(values) - 1, int(len(values) * p))] if values else None


def merged_ms(spans):
    """Wall covered by these spans, counting overlap once."""
    total, end = 0.0, None
    for s in sorted((s for s in spans if s['dur'] is not None), key=lambda s: s['ms']):
        stop = s['ms'] + s['dur']
        if end is None or s['ms'] > end:
            total += s['dur']
            end = stop
        elif stop > end:
            total += stop - end
            end = stop
    return total


def parse_trace(path):
    """The numbers one row of the table needs. Same keys as parse_run, plus what only a trace knows."""
    spans, points = read_trace(path)
    phases = collections.defaultdict(list)
    for s in named(spans, 'mutato.phase'):
        phases[s['tags'].get('phase')].append(s)

    def seconds(*names):
        found = [s for n in names for s in phases.get(n, []) if s['dur'] is not None]
        return sum(s['dur'] for s in found) / 1000 if found else None

    run = next(iter(named(spans, 'mutato.run')), dict(tags={}, dur=None))
    tags = run['tags']
    config = next((p['tags'] for p in points if p['name'] == 'run.config'), {})
    warm_end = max((s['ms'] + s['dur'] for s in phases.get('warm', []) if s['dur'] is not None), default=None)
    cold_end = max((s['ms'] + s['dur'] for s in phases.get('cold', []) if s['dur'] is not None), default=None)
    # As the summary's cold row has it: the wall after warm ended, not counting the audit, up to the report.
    tail_end = min((s['ms'] for s in phases.get('report', [])), default=cold_end)
    tail = 0.0
    if tags.get('cold_runs') and warm_end is not None and tail_end is not None:
        tail = max(0.0, (tail_end - warm_end) / 1000 - (seconds('audit') or 0))
    fallbacks = [p['tags'] for p in points if p['name'] == 'host.fallback']
    unterminated = [s['name'] for s in spans if s['dur'] is None]
    return dict(
        build=seconds('build'), coverage=seconds('coverage.first', 'coverage.second'), warm=seconds('warm'),
        audit=seconds('audit'), snapshot=seconds('snapshot'), report=seconds('report'),
        cold=seconds('cold'),
        tail=tail,
        wall=run['dur'] / 1000 if run['dur'] is not None else None,
        lanes=tags.get('lanes'),
        respawns=tags.get('respawns'),
        mutants=config.get('warm_mutants'),
        cold_runs=tags.get('cold_runs'),
        hard_kills=tags.get('hard_kills'),
        score=tags.get('score'),
        rc=tags.get('exit_code'),
        host=config.get('effective_host'),
        fallbacks=fallbacks,
        hung=[s['tags'] for s in named(spans, 'mutato.phase') if s['tags'].get('hung')],
        unterminated=unterminated)


def show_trace(path):
    spans, points = read_trace(path)
    t = parse_trace(path)
    run = next(iter(named(spans, 'mutato.run')), dict(tags={}))['tags']
    print(f"{os.path.basename(path)}: mutato {run.get('version', '?')}, host {t['host'] or '?'} "
          f"(asked {run.get('requested_host', '?')}), {fmt(t['lanes'], 'd')} lanes, "
          f"exit {fmt(t['rc'], 'd')}, score {fmt(t['score'])}")
    for f in t['fallbacks']:
        print(f"  host fallback at {f.get('stage')}: {f.get('from')} -> {f.get('to')}: {f.get('reason')}")
    print(f"  {'phase':18}{'start s':>9}{'took s':>9}  notes")
    for s in sorted(named(spans, 'mutato.phase'), key=lambda s: s['ms']):
        tags = s['tags']
        notes = [f"{k}={tags[k]}" for k in ('host', 'attempt', 'passed', 'failed', 'mutants', 'reused') if k in tags]
        if tags.get('hung'):
            notes.append(f"HUNG, {tags.get('still_running_total', '?')} running")
        took = fmt(s['dur'] / 1000) if s['dur'] is not None else 'unfinished'
        print(f"  {tags.get('phase', '?'):18}{s['ms'] / 1000:9.1f}{took:>9}  {' '.join(notes)}")
    print(f"  {'total':18}{'':9}{fmt(t['wall']):>9}  cold tail past warm {fmt(t['tail'])} s")

    builds = named(spans, 'mutato.build.wrapper')
    for s in sorted(builds, key=lambda s: -(s['dur'] or 0)):
        tags = s['tags']
        if tags.get('instrumented') and s['dur'] is not None:
            parts = ' '.join(f"{k[:-3]}={tags[k]:.0f}" for k in tags if k.endswith('_ms'))
            print(f"  instrumented {tags.get('assembly', '?')}: {fmt(s['dur'] / 1000)} s; {parts}; "
                  f"{fmt(tags.get('mutants'), '.0f')} mutants, {fmt(tags.get('files_touched'), '.0f')} files touched")

    runs = [s for s in named(spans, 'mutato.warm.run') if s['dur'] is not None]
    if runs:
        timed = [s for s in runs if 'run_ms' in s['tags']]
        unanswered = [s for s in runs if s['tags'].get('no_reply')]
        run_ms = sum(s['tags']['run_ms'] for s in timed)
        test_ms = sum(s['tags']['test_ms'] for s in timed)
        replay_ms = sum(s['tags'].get('replay_ms', 0.0) for s in timed)
        inline_replays = sum(1 for s in timed if 'replay_ms' in s['tags'])
        wall_ms = sum(s['dur'] for s in timed)
        replay_note = f", inline replay {replay_ms / 1000:.1f} s ({inline_replays})" if inline_replays else ""
        # Reported test time sums each test, so tests that overlap can add up to more than the worker's wall.
        print(f"  warm: {len(runs)} runs, {sum(s['dur'] for s in runs) / 1000:.0f} lane-s: "
              f"in the worker {run_ms / 1000:.0f} s (tests report {test_ms / 1000:.0f} s){replay_note}, "
              f"dispatch {(wall_ms - run_ms - replay_ms) / 1000:.0f} s, "
              f"no reply {sum(s['dur'] for s in unanswered) / 1000:.0f} s ({len(unanswered)} runs)")
    workers = named(spans, 'mutato.worker')
    if workers:
        ended = collections.Counter(s['tags'].get('ended', 'never') for s in workers)
        ready = [s['tags']['ready_ms'] for s in workers if 'ready_ms' in s['tags']]
        print(f"  workers: {len(workers)}, ready median {fmt(percentile(ready, 0.5), '.0f')} ms; ended: "
              + ', '.join(f'{k} {v}' for k, v in ended.most_common()))
    attempts = named(spans, 'mutato.cold.attempt')
    if attempts:
        reasons = collections.Counter(s['tags'].get('exit_reason', 'unfinished') for s in attempts)
        took = [s['dur'] for s in attempts if s['dur'] is not None]
        print(f"  cold: {len(attempts)} attempts, {sum(took) / 1000:.0f} process-s, median "
              f"{fmt(percentile(took, 0.5), '.0f')} ms; " + ', '.join(f'{k} {v}' for k, v in reasons.most_common()))
        waits = collections.Counter(s['tags'].get('limited_by') for s in named(spans, 'mutato.cold.admission'))
        waited = sum(s['dur'] or 0 for s in named(spans, 'mutato.cold.admission'))
        print(f"  cold admission: {waited / 1000:.0f} s waiting; limited by "
              + ', '.join(f'{k} {v}' for k, v in waits.most_common()))
    failures = [p['tags'] for p in points if p['name'] == 'baseline.failure']
    for f in failures[:10]:
        print(f"  baseline failure ({f.get('pass')}, {f.get('host')}, attempt {f.get('attempt')}): {f.get('test')}")
    for h in t['hung']:
        print(f"  HUNG {h.get('phase')}: {h.get('since_last_progress_ms', 0) / 1000:.0f} s since a test finished, "
              f"{h.get('still_running_total', '?')} running: {h.get('still_running', '?')}")
    if t['unterminated']:
        counts = collections.Counter(t['unterminated'])
        print('  in flight when the trace ends: ' + ', '.join(f'{k} {v}' for k, v in counts.most_common()))


def trace_verdicts(path):
    """id -> (status, decision, elapsed ms) for warm mutants' last reading in the scoring sweep."""
    rows = {}
    spans, _ = read_trace(path)
    for s in sorted(named(spans, 'mutato.warm.mutant'), key=lambda s: s['ms']):
        tags = s['tags']
        if 'decision' in tags and tags.get('sweep') == 'scoring':
            rows[tags['id']] = (tags['status'], tags['decision'], tags['elapsed_ms'])
    return rows


def report_verdicts(path):
    """id -> (status, '', 0) for every mutant in a Stryker JSON report, warm and cold."""
    with open(path, errors='replace') as f:
        report = json.load(f)
    rows = {}
    for name, entry in sorted(report['files'].items()):
        for m in entry['mutants']:
            start, end = m['location']['start'], m['location']['end']
            rows[(name, start['line'], start['column'], end['line'], end['column'], m.get('mutatorName'),
                  m.get('replacement'))] = (m['status'], '', 0)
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
        trace = os.path.join(runs_dir, name + '.trace.jsonl')
        if os.path.exists(trace):
            # /usr/bin/time's wall, CPU and exit code still describe the whole process; the rest is known.
            found = parse_trace(trace)
            r.update({k: found[k] for k in ('build', 'coverage', 'warm', 'lanes', 'respawns', 'mutants',
                                            'cold_runs', 'hard_kills', 'score') if found[k] is not None})
            r['cold'] = found['tail']
        print(f"{name:28}{r['rc']:>3}{fmt(r['wall']):>8}{fmt(r['cpu'], '.0f'):>7}{fmt(r['build']):>7}"
              f"{fmt(r['coverage']):>7}{fmt(r['warm']):>8}{fmt(r['cold']):>7}{fmt(r['mutants'], 'd'):>8}"
              f"{fmt(r['lanes'], 'd'):>6}{fmt(r['cold_runs'], 'd'):>5}{r['hard_kills']:>5}{fmt(r['score']):>7}")


def verdicts(runs_dir, label):
    trace = os.path.join(runs_dir, label + '.trace.jsonl')
    if os.path.exists(trace):
        return trace_verdicts(trace)
    legacy = os.path.join(runs_dir, label + '.verdicts')
    if not os.path.exists(legacy):
        sys.exit(f'{label} has no trace or verdict log: a run with PERF_TRACE=off records no warm lane time')
    with open(legacy, errors='replace') as f:
        return parse_verdicts(f)


def final_verdicts(runs_dir, label):
    """Every mutant's reported verdict. The JSON report has it for any run, traced or not."""
    return report_verdicts(os.path.join(runs_dir, label + '.json'))


def show_flips(runs_dir, a, b):
    va, vb = final_verdicts(runs_dir, a), final_verdicts(runs_dir, b)
    moved = flips(va, vb)
    print(f"{sum(moved.values())} of {len(va.keys() & vb.keys())} verdicts differ between {a} and {b}")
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
    ap.add_argument('--trace')
    ap.add_argument('--sample-cpu')
    a = ap.parse_args()
    if a.sample_cpu:
        sample_cpu(a.sample_cpu)
    elif a.trace:
        show_trace(a.trace)
    elif a.flips:
        show_flips(a.dir, *a.flips)
    elif a.cost:
        show_cost(a.dir, a.cost)
    else:
        table(a.dir, a.only)


if __name__ == '__main__':
    sys.exit(main())
