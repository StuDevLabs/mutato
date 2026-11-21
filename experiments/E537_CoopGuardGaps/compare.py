#!/usr/bin/env python3
"""Compare E537 runs: hard kills, guard kills, lane time, CPU, wall and verdict flips.

usage: compare.py <scratch dir> <target letter> <variant>... [--json out.json] [--drop <label>]...
  Reads <scratch>/<variant>/runs/<letter>-<n>.{trace.jsonl,json,time} for every n present, bar each
  --drop label (a fresh clone's warm-up run, say).
"""
import collections, glob, itertools, json, os, re, sys

args = [a for a in sys.argv[1:]]
out_json = None
if '--json' in args:
    i = args.index('--json'); out_json = args[i + 1]; del args[i:i + 2]
drop = set()
while '--drop' in args:
    i = args.index('--drop'); drop.add(args[i + 1]); del args[i:i + 2]
S, letter, variants = args[0], args[1], args[2:]


def trace(path):
    spans = {}
    for line in open(path):
        try:
            j = json.loads(line)
        except json.JSONDecodeError:
            continue
        if j['ev'] == 'start':
            spans[j['span']] = dict(name=j['name'], start=j['ms'], parent=j.get('parent'), tags=dict(j.get('tags', {})))
        elif j['ev'] == 'stop':
            s = spans.setdefault(j['span'], dict(name='?', start=None, parent=None, tags={}))
            s['dur'] = j['dur_ms']
            s['tags'].update(j.get('tags', {}))
    return spans


def timefile(path):
    t = {}
    for line in open(path):
        k, _, v = line.strip().partition(': ')
        t[k] = v
    w = t.get('Elapsed (wall clock) time (h:mm:ss or m:ss)', '0:0')
    parts = [float(x) for x in w.split(':')]
    wall = sum(p * 60 ** i for i, p in enumerate(reversed(parts)))
    return dict(wall=wall, cpu=float(t.get('User time (seconds)', 0)) + float(t.get('System time (seconds)', 0)),
                rss_kb=int(t.get('Maximum resident set size (kbytes)', 0)))


def cls(t):
    dec, st = t.get('decision'), t.get('status')
    if dec == 'res':
        return 'survivor' if st == 'Survived' else 'kill'
    return dec or '?'


def one(variant, label):
    d = f'{S}/{variant}/runs/{label}'
    if not os.path.exists(d + '.json'):
        return None
    spans = trace(d + '.trace.jsonl')
    run = next((v for v in spans.values() if v['name'] == 'mutato.run'), {'tags': {}})
    phases = {v['tags'].get('phase'): v.get('dur', 0) for v in spans.values() if v['name'] == 'mutato.phase'}
    muts = [v for v in spans.values() if v['name'] == 'mutato.warm.mutant' and 'dur' in v]
    lane = collections.defaultdict(float); n = collections.Counter()
    surv_ms = {}
    for m in muts:
        c = cls(m['tags']); lane[c] += m['dur']; n[c] += 1
        if c == 'survivor' and m['tags'].get('sweep') == 'scoring':
            surv_ms[m['tags']['id']] = m['dur']
    workers = [v for v in spans.values() if v['name'] == 'mutato.worker']
    ready = sum((w['tags'].get('ready_ms') or 0) for w in workers
                if w['tags'].get('reason') not in ('coverage', 'coverage-second', 'known-killer-control'))
    rep = json.load(open(d + '.json'))
    status = {}; guard = 0; coop = 0; reasons = {}
    for f in rep['files'].values():
        for m in f['mutants']:
            status[int(m['id'])] = m['status']
            r = m.get('statusReason') or ''
            reasons[int(m['id'])] = r
            if 'MutationTimeoutException' in r:
                guard += 1
            if 'cooperative timeout' in r:
                coop += 1
    log = open(d + '.log').read()
    m = re.findall(r'(\d+) coop-timeout, (\d+) hard-kill, (\d+) respawn', log)
    hk = re.search(r'hangs\s+(\d+) hard-killed', log)
    t = timefile(d + '.time')
    return dict(label=label, variant=variant, wall=t['wall'], cpu=t['cpu'], rss_kb=t['rss_kb'],
                warm_s=phases.get('warm', 0) / 1000, cold_s=phases.get('cold', 0) / 1000,
                hard_kills=int(hk.group(1)) if hk else None,
                respawns=run['tags'].get('respawns'), coop_tag=run['tags'].get('coop_timeouts'),
                ui_last=m[-1] if m else None, lane_s={k: v / 1000 for k, v in lane.items()}, lane_n=dict(n),
                spawn_ready_s=ready / 1000, guard_kills=guard, coop_reason=coop,
                killed=sum(1 for s in status.values() if s == 'Killed'),
                survived=sum(1 for s in status.values() if s == 'Survived'),
                status=status, reasons=reasons, surv_ms=surv_ms)


runs = {}
for v in variants:
    for p in sorted(glob.glob(f'{S}/{v}/runs/{letter}-*.json')):
        label = os.path.basename(p)[:-5]
        if label in drop:
            continue
        r = one(v, label)
        if r:
            runs[(v, label)] = r

print(f'== {letter}: {len(runs)} runs')
print(f'{"run":14s} {"wall":>6s} {"cpu":>7s} {"warm":>6s} {"cold":>6s} {"hardK":>5s} {"resp":>5s} {"grdK":>5s} {"coop":>5s} '
      f'{"hk lane-s":>9s} {"spawn-s":>7s} {"killed":>6s} {"surv":>5s}')
for (v, l), r in runs.items():
    print(f'{v + "/" + l:14s} {r["wall"]:6.0f} {r["cpu"]:7.0f} {r["warm_s"]:6.0f} {r["cold_s"]:6.0f} {r["hard_kills"] or 0:5d} '
          f'{r["respawns"] or 0:5d} {r["guard_kills"]:5d} {r["coop_reason"]:5d} {r["lane_s"].get("hard-kill", 0):9.1f} '
          f'{r["spawn_ready_s"]:7.1f} {r["killed"]:6d} {r["survived"]:5d}')


def flips(a, b):
    out = []
    for i, s in a['status'].items():
        t = b['status'].get(i)
        if t is not None and s != t and 'Pending' not in (s, t):
            out.append((i, s, t))
    return out


def hk(r, i):
    return 'hard-killed' in r['reasons'].get(i, '')


print('\nverdict flips (pairs):')
pairs = []
keys = list(runs)
for a, b in itertools.combinations(keys, 2):
    fl = flips(runs[a], runs[b])
    kind = 'same' if a[0] == b[0] else 'cross'
    ks = sum(1 for i, s, t in fl if {s, t} == {'Killed', 'Survived'})
    hks = sum(1 for i, s, t in fl if {s, t} == {'Killed', 'Survived'} and (hk(runs[a], i) or hk(runs[b], i)))
    pairs.append(dict(a=a, b=b, kind=kind, flips=len(fl), ks=ks, hks=hks, ids=[i for i, _, _ in fl]))
    print(f'  {kind:5s} {a[0]}/{a[1]} vs {b[0]}/{b[1]}: {len(fl):3d} flips, {ks:3d} killed<->survived, {hks:3d} of those hard-kill<->survived')

# Repeated flips: a mutant that every run of variant X scores one way and every run of Y the other.
if len(variants) == 2:
    x, y = variants
    xs = [r for (v, _), r in runs.items() if v == x]
    ys = [r for (v, _), r in runs.items() if v == y]
    if xs and ys:
        ids = set(xs[0]['status'])
        steady = []
        for i in ids:
            sx = {r['status'].get(i) for r in xs}; sy = {r['status'].get(i) for r in ys}
            # As in flips(): a mutant missing from a run, or still Pending in one, has no verdict to flip.
            if {None, 'Pending'} & (sx | sy):
                continue
            if len(sx) == 1 and len(sy) == 1 and sx != sy:
                steady.append((i, sx.pop(), sy.pop()))
        print(f'\nsteady flips ({x} all one way, {y} all the other): {len(steady)}')
        for i, a, b in sorted(steady):
            print(f'  #{i}: {x}={a} {y}={b} | {ys[0]["reasons"].get(i, "")[:150]}')

# The guard's own tax: warm survivor runs of mutants every run scores Survived on the warm path,
# paired by id (no hang, no kill: what is left is the cost of running the suite under the mutant).
common = None
for r in runs.values():
    common = set(r['surv_ms']) if common is None else common & set(r['surv_ms'])
if common:
    print(f'\nwarm survivor runs common to all runs: {len(common)}')
    by_v = collections.defaultdict(list)
    for (v, _), r in runs.items():
        by_v[v].append(sum(r['surv_ms'][i] for i in common) / 1000)
    for v, xs in by_v.items():
        print(f'  {v}: sum of those runs {", ".join(f"{x:.1f}" for x in xs)} lane-s (mean {sum(xs) / len(xs):.1f})')

if out_json:
    json.dump(dict(runs={f'{v}/{l}': {k: val for k, val in r.items() if k not in ('status', 'reasons', 'surv_ms')}
                         for (v, l), r in runs.items()},
                   pairs=[{**p, 'a': '/'.join(p['a']), 'b': '/'.join(p['b'])} for p in pairs]),
              open(out_json, 'w'), indent=1)
