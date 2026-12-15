#!/usr/bin/env python3
"""Fuel spike analysis. usage: fuel.py <label> [k,c ...]

Reads runs/<label>.fuel/ (worker logs), runs/<label>.trace.jsonl and runs/<label>.json.
Prints baseline stability, today's runaway kills against would-be fuel kills, survivors that would cross.
"""
import json, os, sys, glob, collections, statistics

W = os.path.expanduser('~/.cache/deterministic-fuel-budgets-spike/runs')


def load_fuel(label):
    d = f'{W}/{label}.fuel'
    base = {1: {}, 2: {}}
    runs = []  # dict(pid, mutant, samples=[(ms, uid, fuel)], final={uid:fuel}, res=None|tuple)
    for path in sorted(glob.glob(f'{d}/fuel-*.tsv')):
        pid = path.rsplit('-', 1)[1].split('.')[0]
        cur = None
        for line in open(path, encoding='utf-8', errors='replace'):
            f = line.rstrip('\n').split('\t')
            t = f[0]
            if t == 'B':
                base[int(f[1])][f[2]] = int(f[3])
                continue
            m = int(f[1])
            if cur is None or cur['mutant'] != m or cur['done']:
                cur = dict(pid=pid, mutant=m, samples=[], final={}, res=None, done=False, end_ms=None)
                runs.append(cur)
            if t == 'S':
                cur['samples'].append((int(f[2]), f[3], int(f[4])))
            elif t == 'E':
                cur['final'][f[3]] = int(f[4])
                cur['end_ms'] = int(f[2])
            elif t == 'R':
                cur['res'] = dict(ms=int(f[2]), passed=int(f[3]), failed=int(f[4]), cancelled=f[5] == '1',
                                  guard=f[6] == '1', fuel=f[7] == '1', test=f[8] if len(f) > 8 else '')
                cur['done'] = True
    for r in runs:
        if not r['final']:
            last = {}
            for ms, uid, fu in r['samples']:
                last[uid] = fu
            r['final'] = last
            r['end_ms'] = r['samples'][-1][0] if r['samples'] else None
    return base, runs


def load_trace(label):
    reads = collections.defaultdict(list)
    p = f'{W}/{label}.trace.jsonl'
    if not os.path.exists(p):
        return reads
    for line in open(p):
        e = json.loads(line)
        t = e.get('tags', {})
        if e['ev'] == 'stop' and 'sweep' in t and 'id' in t:
            reads[int(t['id'])].append(t)
    return reads


def load_report(label):
    p = f'{W}/{label}.json'
    out = {}
    if not os.path.exists(p):
        return out
    d = json.load(open(p))
    for f, v in d['files'].items():
        for m in v['mutants']:
            loc = m['location']['start']
            out[int(m['id'])] = dict(status=m['status'], reason=m.get('statusReason') or '',
                                     key=f"{os.path.basename(f)}:{loc['line']}:{loc['column']}:{m['mutatorName']}:{m.get('replacement','')[:40]}")
    return out


RUNAWAY_DECISIONS = {'held-for-alone', 'hard-kill', 'coop-timeout'}


def runaway(reads, rep):
    """Today's runaway kill: a timeout, deadline-guard, hard or held kill on its first scoring read."""
    decs = [t.get('decision') for t in reads]
    reason = rep.get('reason', '') if rep else ''
    if any(d in RUNAWAY_DECISIONS for d in decs):
        return True
    return any(s in reason for s in ('timeout', 'MutationTimeoutException', 'hard-killed', 'deadline',
                                     'MutationLoopException', 're-scored alone'))


def crossing(run, base, k, c, skip_star=True):
    """(ms, uid, fuel, limit) of the first sample that passed its limit, or None."""
    for ms, uid, fu in run['samples']:
        if skip_star and uid == '*':
            continue
        lim = k * base.get(uid, 0) + c
        if fu > lim:
            return ms, uid, fu, lim
    for uid, fu in run['final'].items():
        if skip_star and uid == '*':
            continue
        lim = k * base.get(uid, 0) + c
        if fu > lim:
            return run['end_ms'], uid, fu, lim
    return None


def need_k(run, base, c):
    """Smallest k that keeps every test of the run under its limit at this c (inf when a 0-fuel test passes c)."""
    worst = 0.0
    for uid, fu in run['final'].items():
        if uid == '*':
            continue
        b = base.get(uid, 0)
        if fu <= c:
            continue
        worst = max(worst, (fu - c) / b if b else float('inf'))
    return worst


def main():
    label = sys.argv[1]
    grid = [tuple(float(x) for x in a.split(',')) for a in sys.argv[2:]] or [(4, 1e4), (8, 1e5), (16, 1e5), (8, 1e6)]
    base, runs = load_fuel(label)
    reads = load_trace(label)
    rep = load_report(label)
    b1, b2 = base[1], base[2]
    print(f'## {label}')
    print(f'baseline: {len(b1)} tests charged fuel, total {sum(b1.values()):,}, "*" {b1.get("*", 0):,}; '
          f'max {max(b1.values(), default=0):,}')
    common = [u for u in b1 if u in b2 and u != '*']
    if common:
        rel = [abs(b2[u] - b1[u]) / max(b1[u], 1) for u in common]
        exact = sum(1 for u in common if b1[u] == b2[u])
        print(f'pass1 vs pass2 (same worker): {len(common)} tests, {exact} identical, '
              f'rel diff p50 {statistics.median(rel):.3f} p90 {sorted(rel)[int(.9 * len(rel))]:.3f} max {max(rel):.3f}')
    print(f'run instances: {len(runs)} ({sum(1 for r in runs if r["res"] is None)} without RES)')
    by_m = collections.defaultdict(list)
    for r in runs:
        by_m[r['mutant']].append(r)
    star = [r['final'].get('*', 0) for r in runs]
    print(f'"*" fuel in runs: {sum(1 for s in star if s)} runs charge "*", max {max(star, default=0):,}')

    runaway_ids = [m for m in by_m if runaway(reads.get(m, []), rep.get(m))]
    survivors = [m for m in by_m if rep.get(m, {}).get('status') == 'Survived']
    print(f'mutants run: {len(by_m)}; today runaway kills: {len(runaway_ids)}; survivors: {len(survivors)}')
    for k, c in grid:
        caught, sooner, fk = 0, [], []
        for m in runaway_ids:
            first = by_m[m][0]
            x = crossing(first, b1, k, c)
            if x:
                caught += 1
                el = reads[m][0].get('elapsed_ms') if reads.get(m) else None
                if el is not None:
                    sooner.append(el - x[0])
        false = []
        for m in survivors:
            for r in by_m[m]:
                x = crossing(r, b1, k, c)
                if x:
                    false.append((m, x))
                    break
        # assertion kills that fuel would also stop (no verdict change, maybe a different killer)
        other = sum(1 for m in by_m if m not in runaway_ids and m not in survivors and crossing(by_m[m][0], b1, k, c))
        s = f'k={k:g} c={c:g}: fuel catches {caught}/{len(runaway_ids)} runaway kills'
        if sooner:
            s += f', sooner by median {statistics.median(sooner) / 1000:.1f}s (sum {sum(sooner) / 1000:.0f}s)'
        s += f'; survivors crossing: {len(false)}; other kills crossing: {other}'
        print(s)
        for m, x in false[:8]:
            print(f'   FALSE {m} {rep[m]["key"]} test={x[1][:80]} fuel={x[2]:,} limit={x[3]:,.0f} at {x[0]}ms')
    # survivors' need-k at a few c
    for c in (1e3, 1e4, 1e5, 1e6):
        ks = sorted((max(need_k(r, b1, c) for r in by_m[m]), m) for m in survivors)
        top = ks[-3:]
        print(f'c={c:g}: survivors need k ≥ {top[-1][0]:.2f}' if top else '', '| worst:',
              ', '.join(f'{m}({kk:.1f})' for kk, m in top))
    # runaway table
    print('runaway kills (first read):')
    for m in sorted(runaway_ids):
        r0 = reads.get(m, [{}])[0]
        first = by_m[m][0]
        mx = max(((fu / max(b1.get(u, 0), 1), u, fu) for u, fu in first['final'].items() if u != '*'), default=(0, '', 0))
        tot = sum(first['final'].values())
        print(f'  {m:5d} {rep.get(m, {}).get("status", "?"):8s} {",".join(t.get("decision", "") for t in reads.get(m, [])):40s} '
              f'el={r0.get("elapsed_ms", "?")}ms budget={r0.get("budget_ms", "?")} res={"y" if first["res"] else "n"} '
              f'fuel={tot:,} maxratio={mx[0]:.0f} ({mx[2]:,} vs {b1.get(mx[1], 0):,}) star={first["final"].get("*", 0):,} '
              f'{rep.get(m, {}).get("key", "")}')


if __name__ == '__main__':
    main()


def held_summary(label, k, c):
    base, runs = load_fuel(label)
    reads = load_trace(label)
    b1 = base[1]
    first = {}
    for r in runs:
        first.setdefault(r['mutant'], r)
    held = [m for m, rs in reads.items() if any(t.get('decision') == 'held-for-alone' for t in rs)]
    caught = [m for m in held if m in first and crossing(first[m], b1, k, c)]
    alone = [t for rs in reads.values() for t in rs if t.get('sweep') == 'alone']
    alone_caught = [t for t in alone if int(t['id']) in caught]
    requeued = [m for m, rs in reads.items() if any(t.get('decision') == 'coop-timeout' for t in rs)]
    rq_caught = [m for m in requeued if m in first and crossing(first[m], b1, k, c)]
    print(f'{label} k={k:g} c={c:g}: held {len(held)}, fuel would catch {len(caught)}; alone reads {len(alone)} '
          f'({sum(t.get("elapsed_ms", 0) for t in alone) / 1000:.1f}s), of them caught {len(alone_caught)} '
          f'({sum(t.get("elapsed_ms", 0) for t in alone_caught) / 1000:.1f}s); coop-timeout requeues {len(requeued)}, caught {len(rq_caught)}')
