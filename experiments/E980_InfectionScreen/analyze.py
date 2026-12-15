#!/usr/bin/env python3
"""usage: analyze.py <label> [--verdicts <label>] — join a screened run's .infect with run verdicts.

<label> is a runs/ label with a .dump (screen or skip mode). --verdicts takes the statuses from another run (the plain
one) instead of the label's own; with several, a mutant counts as killed if any of them killed it."""
import json, glob, sys, os, collections
R = os.path.expanduser('~/.cache/infection-screen-spike/runs')

def report(label):
    d = json.load(open(f'{R}/{label}.json'))
    out = {}
    for path, f in d['files'].items():
        for m in f['mutants']:
            out[int(m['id'])] = dict(m, file=path)
    return out

def infection(label):
    inf = {}
    for p in glob.glob(f'{R}/{label}.dump/*.infect'):
        for l in open(p):
            sp = l.rstrip('\n').split('\t')
            inf[int(sp[0])] = [t for t in sp[1:] if t]
    return inf

def covmap(label):
    cov = {}
    for p in glob.glob(f'{R}/{label}.dump/*.cov'):
        for l in open(p):
            sp = l.rstrip('\n').split('\t')
            cov[int(sp[0])] = [t for t in sp[1:] if t]
    return cov

def main():
    args = sys.argv[1:]
    label = args[0]
    others = [a for i, a in enumerate(args) if i > 0 and args[i - 1] == '--verdicts']
    own = report(label)
    inf = infection(label)
    cmap = covmap(label)
    verdicts = [report(o) for o in others] or [own]
    covered = lambda s: s in ('Killed', 'Survived', 'Timeout')
    cats = collections.defaultdict(collections.Counter)
    disagree, needs_input, needs_assert, narrow, outside = [], [], [], [], []
    for mid, m in own.items():
        statuses = [v[mid]['status'] for v in verdicts if mid in v]
        if not statuses:
            continue
        killed = any(s in ('Killed', 'Timeout') for s in statuses)
        st = 'Killed' if killed else statuses[0]
        if not covered(st):
            continue
        c = cats[m['mutatorName']]
        c['covered'] += 1
        if mid not in inf:
            continue
        tests = inf[mid]
        c['screened'] += 1
        assumed = '?' in tests
        real = [t for t in tests if t != '?']
        if not tests:
            c['never'] += 1
            if killed:
                c['never_killed'] += 1
                disagree.append((mid, m, statuses))
            else:
                needs_input.append((mid, m))
        else:
            c['infected'] += 1
            if assumed and not real:
                c['assumed_only'] += 1
            row = cmap.get(mid, [])
            special = '^' in row or '*' in row
            cov = [t for t in row if t not in ('^', '~', '*')]
            if special:
                c['typeinit_or_star'] += 1
            if cov and not assumed and not special:
                narrow.append(len(set(real)) / len(set(cov)))
            killers = [k for v in verdicts if mid in v for k in v[mid].get('killedBy', [])]
            if killers and not assumed and real and not special:
                c['killer_checked'] += 1
                if not any(k in real for k in killers):
                    c['killer_outside'] += 1
                    outside.append((mid, m, killers))
            if not killed:
                c['infected_survived'] += 1
                needs_assert.append((mid, m))
    tot = collections.Counter()
    print(f'{label}  (verdicts from {others or [label]})')
    print(f'{"category":<18}{"covered":>8}{"screened":>9}{"never":>7}{"never%cov":>10}{"nev+K":>7}{"inf":>6}{"inf+S":>7}{"assumed":>8}')
    for k in sorted(cats):
        c = cats[k]; tot.update(c)
        print(f'{k:<18}{c["covered"]:>8}{c["screened"]:>9}{c["never"]:>7}{100*c["never"]/max(c["covered"],1):>9.1f}%{c["never_killed"]:>7}{c["infected"]:>6}{c["infected_survived"]:>7}{c["assumed_only"]:>8}')
    c = tot
    print(f'{"TOTAL":<18}{c["covered"]:>8}{c["screened"]:>9}{c["never"]:>7}{100*c["never"]/max(c["covered"],1):>9.1f}%{c["never_killed"]:>7}{c["infected"]:>6}{c["infected_survived"]:>7}{c["assumed_only"]:>8}')
    print('\nnever infected but killed (soundness):')
    for mid, m, st in disagree:
        print(f'  #{mid} {m["mutatorName"]} `{m["description"]}` {os.path.basename(m["file"])}:{m["location"]["start"]["line"]} {st} :: {m.get("statusReason","")[:200]}')
    if narrow:
        narrow.sort()
        print(f'\ninfecting/covering tests, infected mutants: n={len(narrow)} mean={sum(narrow)/len(narrow):.2f} '
              f'median={narrow[len(narrow)//2]:.2f} share<1: {sum(1 for x in narrow if x < 1)/len(narrow):.0%}')
    print(f'killed by a test outside its infecting tests: {tot["killer_outside"]} of {tot["killer_checked"]}')
    for mid, m, k in outside[:20]:
        print(f'  #{mid} {m["mutatorName"]} `{m["description"]}` {os.path.basename(m["file"])}:{m["location"]["start"]["line"]} killers={k[:3]}')
    print(f'\nsurvivors: never infected (needs input) {len(needs_input)}, infected (needs assertion) {len(needs_assert)}')
    for mid, m in needs_input[:40]:
        print(f'  input  #{mid} {m["mutatorName"]} `{m["description"]}` {os.path.basename(m["file"])}:{m["location"]["start"]["line"]}')

main()
