#!/usr/bin/env python3
"""Lane-time split from a mutato run trace with SchedProbe tags + sampler csv.

usage: analyze.py <runs-dir> <label> [--json out.json]
"""
import bisect, collections, csv, json, statistics, sys

d, label = sys.argv[1], sys.argv[2]
out_json = sys.argv[sys.argv.index('--json') + 1] if '--json' in sys.argv else None

spans = {}
t0_unix = None
for line in open(f'{d}/{label}.trace.jsonl'):
    try:
        j = json.loads(line)
    except json.JSONDecodeError:
        continue
    if j['ev'] == 'trace':
        continue
    if j['ev'] == 'start':
        spans[j['span']] = dict(name=j['name'], start=j['ms'], parent=j.get('parent'), tags=dict(j.get('tags', {})))
    elif j['ev'] == 'stop':
        s = spans.setdefault(j['span'], dict(name='?', start=None, parent=None, tags={}))
        s['dur'] = j['dur_ms']
        s['end'] = j['ms']
        s['tags'].update(j.get('tags', {}))
    elif j['ev'] == 'point':
        pass

mutants = {k: v for k, v in spans.items() if v['name'] == 'mutato.warm.mutant' and 'dur' in v}
runs = [v for v in spans.values() if v['name'] == 'mutato.warm.run' and 'dur' in v]
workers = [v for v in spans.values() if v['name'] == 'mutato.worker']
phases = {v['tags'].get('phase'): v for v in spans.values() if v['name'] == 'mutato.phase'}
run_span = next((v for v in spans.values() if v['name'] == 'mutato.run'), None)


def cls(t):
    dec, st = t.get('decision'), t.get('status')
    if dec == 'res':
        return 'survivor' if st == 'Survived' else 'kill'
    return {'hard-kill': 'hard-kill', 'coop-timeout': 'coop-timeout'}.get(dec, dec or '?')


# sampler csv, by pid
samples = collections.defaultdict(list)
try:
    with open(f'{d}/{label}.sched.csv') as f:
        for r in csv.DictReader(f):
            samples[int(r['pid'])].append((int(r['unix_ms']), int(r['runnable']), int(r['top_state'] == 'R')))
except FileNotFoundError:
    pass
for v in samples.values():
    v.sort()

pid_of_worker = {w['tags'].get('worker'): w['tags'].get('pid') for w in workers}


def idle_frac(pid, a, b):
    """Fraction of sampler readings in [a,b] with no runnable thread in the worker."""
    s = samples.get(pid)
    if not s:
        return None, 0
    i = bisect.bisect_left(s, (a,))
    j = bisect.bisect_right(s, (b, 1 << 30))
    win = s[i:j]
    if not win:
        return None, 0
    return sum(1 for x in win if x[1] == 0) / len(win), len(win)


rows = []
for r in runs:
    t = r['tags']
    m = mutants.get(r['parent'])
    if m is None or 'sched_cpu_ms' not in t:
        continue
    W = r['dur']
    C, Q = t['sched_cpu_ms'], t['sched_wait_ms']
    pid = pid_of_worker.get(t.get('worker'))
    idle, n = idle_frac(pid, t['sched_t0'], t['sched_t1']) if pid else (None, 0)
    rows.append(dict(id=t['id'], lane=t['lane'], worker=t['worker'], seq=t['seq'], cls=cls(m['tags']),
                     sweep=m['tags'].get('sweep'), W=W, C=C, Q=Q, mainC=t['sched_main_cpu_ms'], mainQ=t['sched_main_wait_ms'],
                     live=t['sched_live'], run_ms=t.get('run_ms'), budget=m['tags'].get('budget_ms'),
                     tests=m['tags'].get('tests'), idle=idle, nsamp=n, no_reply=t.get('no_reply', False),
                     window=t['sched_t1'] - t['sched_t0'], loc=m['tags'].get('location'), op=m['tags'].get('op')))

by = collections.defaultdict(list)
for x in rows:
    by[x['cls']].append(x)

print(f'== {label}')
if run_span:
    rt = run_span['tags']
    print(f"lanes={rt.get('lanes')} lanes_max={rt.get('lanes_max')} respawns={rt.get('respawns')} hard_kills={rt.get('hard_kills')} "
          f"coop={rt.get('coop_timeouts')} scored={rt.get('scored')}")
for p in ('build', 'coverage.first', 'warm', 'cold'):
    if p in phases and 'dur' in phases[p]:
        print(f'  phase {p}: {phases[p]["dur"] / 1000:.1f}s')

mut_cls = collections.defaultdict(float)
mut_n = collections.Counter()
for m in mutants.values():
    if m['tags'].get('sweep') != 'scoring':
        continue
    mut_cls[cls(m['tags'])] += m['dur']
    mut_n[cls(m['tags'])] += 1
resp = [w for w in workers if w['tags'].get('reason') not in ('coverage', 'coverage-second', 'known-killer-control')]
resp_ready = collections.defaultdict(float)
resp_n = collections.Counter()
for w in resp:
    resp_ready[w['tags'].get('reason')] += w['tags'].get('ready_ms') or 0
    resp_n[w['tags'].get('reason')] += 1
tot = sum(mut_cls.values()) + sum(resp_ready.values())
print(f'lane time (mutant spans + worker readiness waits): {tot / 1000:.0f} lane-s')
for k, v in sorted(mut_cls.items(), key=lambda kv: -kv[1]):
    print(f'  {k:14s} n={mut_n[k]:5d} {v / 1000:7.1f} s  {100 * v / tot:5.1f}%  mean {v / mut_n[k]:6.0f} ms')
for k, v in sorted(resp_ready.items(), key=lambda kv: -kv[1]):
    print(f'  spawn:{k:20s} n={resp_n[k]:4d} {v / 1000:7.1f} s  {100 * v / tot:5.1f}%')

print('\nper-RUN split (sum over runs; C,Q summed over all threads; off = W-C-Q floored at 0; idle = sampler P(no runnable thread))')
print(f'{"class":14s} {"runs":>5s} {"W s":>8s} {"C%":>6s} {"Q%":>6s} {"off%":>6s} {"mainC%":>7s} {"mainQ%":>7s} {"idle%":>6s} {"W/run":>7s}')
summary = {}
for k, xs in sorted(by.items(), key=lambda kv: -sum(x['W'] for x in kv[1])):
    W = sum(x['W'] for x in xs)
    C = sum(x['C'] for x in xs)
    Q = sum(x['Q'] for x in xs)
    off = sum(max(0, x['W'] - x['C'] - x['Q']) for x in xs)
    mc = sum(x['mainC'] for x in xs)
    mq = sum(x['mainQ'] for x in xs)
    idl = [(x['idle'], x['W']) for x in xs if x['idle'] is not None]
    idle = sum(a * w for a, w in idl) / sum(w for _, w in idl) if idl else float('nan')
    summary[k] = dict(runs=len(xs), W=W, C=C, Q=Q, off=off, mainC=mc, mainQ=mq, idle=idle)
    print(f'{k:14s} {len(xs):5d} {W / 1000:8.1f} {100 * C / W:6.1f} {100 * Q / W:6.1f} {100 * off / W:6.1f} {100 * mc / W:7.1f} {100 * mq / W:7.1f} '
          f'{100 * idle:6.1f} {W / len(xs):7.0f}')

if out_json:
    json.dump(dict(label=label, rows=rows, summary=summary, mut_cls=mut_cls, mut_n=mut_n, resp_ready=resp_ready,
                   resp_n=resp_n, run=run_span['tags'] if run_span else None,
                   phases={k: v.get('dur') for k, v in phases.items()}), open(out_json, 'w'))
