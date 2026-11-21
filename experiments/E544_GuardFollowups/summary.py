#!/usr/bin/env python3
"""E544 summary: per-arm means and verdict flips against the control.

usage: summary.py <scratch> <label-prefix> <arm>... [--drop <label>]... [--json out]
  Reads <scratch>/<arm>/runs/<prefix>*.{json,trace.jsonl,time,log[,park]}. The first arm is the control.
"""
import collections, glob, itertools, json, os, re, statistics, sys

args = sys.argv[1:]
drop = set(); out = None
while '--drop' in args:
    i = args.index('--drop'); drop.add(args[i + 1]); del args[i:i + 2]
if '--json' in args:
    i = args.index('--json'); out = args[i + 1]; del args[i:i + 2]
S, prefix, arms = args[0], args[1], args[2:]
# A prefix ending in '=' lists exact labels instead: 'k-12,k-13,k-14='.
labels = set(prefix[:-1].split(',')) if prefix.endswith('=') else None


def spans_of(path):
    spans = {}
    for line in open(path):
        try:
            j = json.loads(line)
        except json.JSONDecodeError:
            continue
        if j['ev'] == 'start':
            spans[j['span']] = dict(name=j['name'], tags=dict(j.get('tags', {})))
        elif j['ev'] == 'stop':
            s = spans.setdefault(j['span'], dict(name='?', tags={}))
            s['dur'] = j['dur_ms']; s['tags'].update(j.get('tags', {}))
    return spans


def timefile(path):
    t = {}
    for line in open(path):
        k, _, v = line.strip().partition(': ')
        t[k] = v
    parts = [float(x) for x in t.get('Elapsed (wall clock) time (h:mm:ss or m:ss)', '0:0').split(':')]
    return sum(p * 60 ** i for i, p in enumerate(reversed(parts))), \
        float(t.get('User time (seconds)', 0)) + float(t.get('System time (seconds)', 0))


def one(arm, label):
    d = f'{S}/{arm}/runs/{label}'
    spans = spans_of(d + '.trace.jsonl')
    phases = {v['tags'].get('phase'): v.get('dur', 0) / 1000 for v in spans.values() if v['name'] == 'mutato.phase'}
    rep = json.load(open(d + '.json'))
    status, reasons = {}, {}
    for f in rep['files'].values():
        for m in f['mutants']:
            status[int(m['id'])] = m['status']; reasons[int(m['id'])] = m.get('statusReason') or ''
    lane = collections.Counter(); n = collections.Counter(); surv = {}
    for m in spans.values():
        if m['name'] != 'mutato.warm.mutant' or 'dur' not in m:
            continue
        t = m['tags']; i = int(t.get('id', -1)); dec = t.get('decision')
        if dec == 'res':
            c = 'survivor' if t.get('status') == 'Survived' else (
                'guard-kill' if 'MutationTimeoutException' in reasons.get(i, '') else 'kill')
        else:
            c = dec or '?'
        lane[c] += m['dur'] / 1000; n[c] += 1
        if c == 'survivor' and t.get('sweep') == 'scoring':
            surv[i] = m['dur']
    workers = [v['tags'] for v in spans.values() if v['name'] == 'mutato.worker']
    ended = collections.Counter(w.get('ended') for w in workers)
    ready = sum((w.get('ready_ms') or 0) for w in workers
                if w.get('reason') not in ('coverage', 'coverage-second', 'known-killer-control')) / 1000
    log = open(d + '.log').read()
    hk = re.search(r'hangs\s+(\d+) hard-killed', log)
    resp = re.findall(r'(\d+) respawns', log)
    lanes = re.search(r'ran up to (\d+) warm lanes', log)
    wall, cpu = timefile(d + '.time')
    park = []
    if os.path.exists(d + '.park'):
        park = [l.split('\t') for l in open(d + '.park').read().splitlines() if l]
    second_hang = bool(re.search(r'second.*(hung|skipped)|recheck.*(hung|skipped)', log, re.I))
    return dict(arm=arm, label=label, wall=wall, cpu=cpu, warm=phases.get('warm', 0), cold=phases.get('cold', 0),
                hard_kills=int(hk.group(1)) if hk else 0, respawns=int(resp[-1]) if resp else 0,
                lanes=int(lanes.group(1)) if lanes else 0,
                drift=ended.get('recycle-drift', 0), offflow=ended.get('off-flow-recheck', 0), ready=ready,
                lane_s=dict(lane), lane_n=dict(n), lane_total=sum(lane.values()),
                early=len(park), early_ids=sorted({int(p[0]) for p in park}),
                second_hang=second_hang, eff_lanes=sum(lane.values()) / phases['warm'] if phases.get('warm') else 0, status=status, reasons=reasons, surv=surv,
                killed=sum(1 for s in status.values() if s == 'Killed'),
                survived=sum(1 for s in status.values() if s == 'Survived'))


runs = {}
for a in arms:
    for p in sorted(glob.glob(f'{S}/{a}/runs/*.json' if labels else f'{S}/{a}/runs/{prefix}*.json')):
        label = os.path.basename(p)[:-5]
        if labels is not None and label not in labels:
            continue
        if label in drop or not os.path.exists(f'{S}/{a}/runs/{label}.time'):
            continue
        runs[(a, label)] = one(a, label)

mean = lambda xs: sum(xs) / len(xs) if xs else float('nan')
print(f'== {prefix}: ' + ', '.join(f'{a} x{sum(1 for k in runs if k[0] == a)}' for a in arms))
print(f'{"run":12s} {"wall":>5s} {"cpu":>5s} {"warm":>5s} {"lanes":>5s} {"lane-s":>6s} {"surv":>5s} {"kill":>5s} {"gkill":>5s}'
      f' {"hk":>4s} {"hk-s":>5s} {"resp":>4s} {"drift":>5s} {"ready":>5s} {"early":>5s} {"effL":>5s} 2nd-hang')
for (a, l), r in runs.items():
    ls = r['lane_s']; ln = r['lane_n']
    print(f'{a + "/" + l:12s} {r["wall"]:5.0f} {r["cpu"]:5.0f} {r["warm"]:5.0f} {r["lanes"]:5d} {r["lane_total"]:6.0f}'
          f' {ls.get("survivor", 0):5.0f} {ls.get("kill", 0):5.0f} {ls.get("guard-kill", 0):5.0f}({ln.get("guard-kill", 0):3d})'
          f' {r["hard_kills"]:4d} {ls.get("hard-kill", 0):5.0f} {r["respawns"]:4d} {r["drift"]:5d} {r["ready"]:5.0f}'
          f' {r["early"]:5d} {r["eff_lanes"]:5.1f} {"HUNG" if r["second_hang"] else ""}')

keys = ['wall', 'cpu', 'warm', 'eff_lanes', 'lane_total', 'hard_kills', 'respawns', 'drift', 'ready', 'early', 'killed', 'survived']
cls = ['survivor', 'kill', 'guard-kill', 'hard-kill']
summary = {}
print(f'\nmeans: {"":12s}' + ''.join(f'{a:>10s}' for a in arms))
for k in keys + cls + ['n:guard-kill']:
    row = []
    for a in arms:
        rs = [r for (x, _), r in runs.items() if x == a]
        if k in cls:
            v = mean([r['lane_s'].get(k, 0) for r in rs])
        elif k.startswith('n:'):
            v = mean([r['lane_n'].get(k[2:], 0) for r in rs])
        else:
            v = mean([r[k] for r in rs])
        row.append(v); summary.setdefault(a, {})[k] = v
    print(f'  {k + (" lane-s" if k in cls else ""):18s}' + ''.join(f'{v:10.1f}' for v in row))


def flips(x, y):
    return [i for i, s in x['status'].items()
            if (t := y['status'].get(i)) is not None and s != t and 'Pending' not in (s, t)]


print('\nflips (pair means):')
ctl = arms[0]
for a in arms:
    same = [len(flips(runs[p], runs[q])) for p, q in itertools.combinations([k for k in runs if k[0] == a], 2)]
    cross = [len(flips(runs[p], runs[q])) for p in runs if p[0] == a for q in runs if q[0] == ctl] if a != ctl else []
    print(f'  {a}: same {mean(same):.2f} over {len(same)} pairs' + (f'; vs {ctl} {mean(cross):.2f} over {len(cross)} pairs' if cross else ''))
    if a != ctl:
        xs = [r for k, r in runs.items() if k[0] == ctl]; ys = [r for k, r in runs.items() if k[0] == a]
        steady = []
        for i in xs[0]['status']:
            sx = {r['status'].get(i) for r in xs}; sy = {r['status'].get(i) for r in ys}
            if {None, 'Pending'} & (sx | sy):
                continue
            if len(sx) == 1 and len(sy) == 1 and sx != sy:
                steady.append((i, sx.pop(), sy.pop(), ys[0]['reasons'].get(i, '')[:110]))
        print(f'     steady flips {ctl}->{a}: {len(steady)}')
        for s in steady:
            print(f'       #{s[0]} {s[1]} -> {s[2]} | {s[3]}')
        # survived in every control run but killed in some run of this arm, and what killed it
        sk = [(i, r['label'], r['reasons'].get(i, '')[:100]) for r in ys for i, st in r['status'].items()
              if st == 'Killed' and all(c['status'].get(i) == 'Survived' for c in xs)]
        print(f'     kills of all-{ctl}-survivors: {len(sk)} ({mean([sum(1 for s in sk if s[1] == r["label"]) for r in ys]):.2f}/run)')
        for s in sk[:12]:
            print(f'       #{s[0]} {s[1]} | {s[2]}')
        if any(r['early'] for r in ys):
            early_false = [(i, r['label']) for r in ys for i in r['early_ids']
                           if all(c['status'].get(i) == 'Survived' for c in xs)]
            print(f'     early-overstay mutants surviving every {ctl} run: {len(early_false)} {early_false[:10]}')

common = None
for r in runs.values():
    common = set(r['surv']) if common is None else common & set(r['surv'])
if common:
    print(f'\npaired survivor runs ({len(common)} ids), lane-s:')
    for a in arms:
        xs = [sum(r['surv'][i] for i in common) / 1000 for k, r in runs.items() if k[0] == a]
        print(f'  {a}: ' + ', '.join(f'{x:.0f}' for x in xs) + f' (mean {mean(xs):.1f})')
        summary[a]['paired_surv'] = mean(xs)
if out:
    json.dump(dict(summary=summary, runs={f'{a}/{l}': {k: v for k, v in r.items() if k not in ('status', 'reasons', 'surv')}
                                          for (a, l), r in runs.items()}), open(out, 'w'), indent=1)
