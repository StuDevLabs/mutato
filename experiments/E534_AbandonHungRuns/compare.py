#!/usr/bin/env python3
"""Abandon-on vs abandon-off runs (#534).

usage: compare.py <runs-dir> --on a,b,c --off d,e,f [--json out.json]

Per run: wall, CPU-s (user+sys of the whole mutato process tree, from /usr/bin/time), warm phase
wall, lane-s (scoring warm mutant spans + the lanes' waits for a respawned worker, the E534
definition), hard kills / abandons / respawns and the abandon counters. Then verdict flips: every
pair of off runs (control vs control) against every on/off pair, by status pair, and mutants
whose verdict differs between the sides in every pairing (repeating flips).
"""
import collections, itertools, json, re, statistics, sys

d = sys.argv[1]
args = dict(zip(sys.argv[2::2], sys.argv[3::2]))
on = args['--on'].split(',')
off = args['--off'].split(',')


def trace(label):
    spans = {}
    for line in open(f'{d}/{label}.trace.jsonl', errors='replace'):
        try:
            j = json.loads(line)
        except json.JSONDecodeError:
            continue
        if j.get('ev') == 'start':
            spans[j['span']] = dict(name=j['name'], ms=j['ms'], tags=dict(j.get('tags', {})), dur=None)
        elif j.get('ev') == 'stop' and j['span'] in spans:
            spans[j['span']]['tags'].update(j.get('tags', {}))
            spans[j['span']]['dur'] = j['dur_ms']
    return list(spans.values())


def cpu(label):
    t = open(f'{d}/{label}.time').read()
    user = float(re.search(r'User time \(seconds\): ([\d.]+)', t).group(1))
    sys_ = float(re.search(r'System time \(seconds\): ([\d.]+)', t).group(1))
    wall = re.search(r'Elapsed \(wall clock\) time \(h:mm:ss or m:ss\): ([\d:.]+)', t).group(1).split(':')
    w = sum(float(x) * 60 ** i for i, x in enumerate(reversed(wall)))
    return user + sys_, w


def metrics(label):
    spans = trace(label)
    c, w = cpu(label)
    run = next((s for s in spans if s['name'] == 'mutato.run'), None)
    rt = run['tags'] if run else {}
    warm = next((s['dur'] for s in spans if s['name'] == 'mutato.phase' and s['tags'].get('phase') == 'warm'), None)
    muts = [s for s in spans if s['name'] == 'mutato.warm.mutant' and s['dur'] is not None
            and s['tags'].get('sweep') == 'scoring']
    lane = sum(s['dur'] for s in muts)
    spawns = [s for s in spans if s['name'] == 'mutato.worker'
              and s['tags'].get('reason') not in ('coverage', 'coverage-second', 'known-killer-control')]
    ready = sum(s['tags'].get('ready_ms') or 0 for s in spawns)
    reasons = collections.Counter(s['tags'].get('reason') for s in spawns)
    decisions = collections.Counter(s['tags'].get('decision') for s in muts)
    runs = [s for s in spans if s['name'] == 'mutato.warm.run']
    return dict(label=label, wall=w, cpu=c, warm=(warm or 0) / 1000, lane=(lane + ready) / 1000,
                lane_mut=lane / 1000, lane_ready=ready / 1000,
                hard=decisions.get('hard-kill', 0), abandon=decisions.get('abandon', 0),
                respawns=rt.get('respawns'), abandons=rt.get('abandons'), recycles=rt.get('abandon_recycles'),
                woke=rt.get('abandon_woke'), carried_after=rt.get('carried_after_abandon'),
                carried=sum(1 for r in runs if r['tags'].get('carried_from')),
                spawn_reasons=dict(reasons), score=rt.get('score'), mutants=len(muts))


def verdicts(label):
    report = json.load(open(f'{d}/{label}.json', errors='replace'))
    rows = {}
    for name, entry in report['files'].items():
        for m in entry['mutants']:
            s, e = m['location']['start'], m['location']['end']
            key = (name, s['line'], s['column'], e['line'], e['column'], m.get('mutatorName'), m.get('replacement'))
            rows[key] = (m['status'], m.get('statusReason') or '')
    return rows


def kind(status, reason):
    if status != 'Killed':
        return status
    if 'hard-killed' in reason or 'hung —' in reason:
        return 'HardKill'
    if 'cooperative timeout' in reason:
        return 'CoopKill'
    return 'Killed'


ms = {l: metrics(l) for l in on + off}
print(f"{'run':12}{'side':>5}{'wall':>8}{'cpu-s':>8}{'warm':>7}{'lane-s':>8}{'(ready)':>8}{'hard':>6}{'aband':>6}"
      f"{'resp':>6}{'recyc':>6}{'woke':>5}{'carr':>5}{'c/ab':>5}{'score':>7}")
for l in on + off:
    m = ms[l]
    print(f"{l:12}{'on' if l in on else 'off':>5}{m['wall']:8.1f}{m['cpu']:8.0f}{m['warm']:7.1f}{m['lane']:8.0f}"
          f"{m['lane_ready']:8.1f}{m['hard']:6d}{m['abandon']:6d}{m['respawns'] or 0:6d}{m['recycles'] or 0:6d}"
          f"{m['woke'] or 0:5d}{m['carried']:5d}{m['carried_after'] or 0:5d}{m['score'] or 0:7.1f}")


def side(ls, k):
    xs = [ms[l][k] for l in ls]
    return statistics.mean(xs), (statistics.stdev(xs) if len(xs) > 1 else 0)


print()
for k in ('wall', 'cpu', 'warm', 'lane', 'lane_ready'):
    a, sa = side(on, k)
    b, sb = side(off, k)
    print(f'{k:10} on {a:8.1f} ±{sa:5.1f}   off {b:8.1f} ±{sb:5.1f}   on-off {a - b:+8.1f} ({100 * (a - b) / b:+.1f}%)')

vs = {l: verdicts(l) for l in on + off}


def pair_flips(a, b):
    va, vb = vs[a], vs[b]
    keys = va.keys() & vb.keys()
    moved = collections.Counter()
    ids = set()
    for k in keys:
        x, y = va[k][0], vb[k][0]
        if x != y:
            moved[(kind(*va[k]), kind(*vb[k]))] += 1
            ids.add(k)
    return moved, ids


def hard_disagree(a, b):
    """Mutants hard-killed (or abandoned) in exactly one of the two runs: E534's 'disagree on hard kills'."""
    va, vb = vs[a], vs[b]
    return sum(1 for k in va.keys() & vb.keys() if (kind(*va[k]) == 'HardKill') != (kind(*vb[k]) == 'HardKill'))


def summarize(pairs, title):
    print(f'\n{title}')
    totals, hk_surv, k_surv, hd = [], [], [], []
    for a, b in pairs:
        hd.append(hard_disagree(a, b))
        moved, _ = pair_flips(a, b)
        n = sum(moved.values())
        hs = sum(v for (x, y), v in moved.items() if {x, y} == {'HardKill', 'Survived'})
        ks = sum(v for (x, y), v in moved.items() if 'Survived' in (x, y))
        totals.append(n)
        hk_surv.append(hs)
        k_surv.append(ks)
        print(f'  {a:>8} vs {b:<8} {n:4d} differ; hard-kill disagree {hd[-1]:3d}; kill<->survived {ks:3d} (hard kill<->survived {hs:3d})  '
              + ', '.join(f'{x}->{y} {v}' for (x, y), v in moved.most_common()))
    if totals:
        print(f'  mean {statistics.mean(totals):.1f} differ, {statistics.mean(hd):.1f} hard-kill disagree, {statistics.mean(k_surv):.1f} kill<->survived, '
              f'{statistics.mean(hk_surv):.1f} hard kill<->survived')


summarize(list(itertools.combinations(off, 2)), 'control vs control (off vs off)')
summarize(list(itertools.combinations(on, 2)), 'on vs on')
summarize([(a, b) for a in on for b in off], 'on vs off')

# Repeating flips: a mutant whose verdict is the same in every off run, the same in every on run, and differs.
print('\nrepeating flips (one verdict in every off run, another in every on run):')
keys = set.intersection(*(set(vs[l]) for l in on + off))
rep = []
for k in sorted(keys, key=str):
    so = {vs[l][k][0] for l in off}
    sn = {vs[l][k][0] for l in on}
    if len(so) == 1 and len(sn) == 1 and so != sn:
        rep.append((k, so.pop(), sn.pop(), [kind(*vs[l][k]) for l in off], [kind(*vs[l][k]) for l in on]))
for k, a, b, ko, kn in rep:
    print(f'  {k[0].split("/")[-1]}:{k[1]}:{k[2]} {k[5]} {k[6]!r}: off {a} {ko} -> on {b} {kn}')
print(f'  {len(rep)} repeating; killed->survived among them: {sum(1 for _, a, b, *_ in rep if a == "Killed" and b == "Survived")}')
# And the control's own repeating count, comparing one off run against the other off runs: it needs >= 2 per side.
if '--json' in args:
    json.dump(dict(metrics=ms, repeating=[(list(map(str, k)), a, b) for k, a, b, *_ in rep]), open(args['--json'], 'w'))
