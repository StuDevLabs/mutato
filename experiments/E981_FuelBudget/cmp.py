#!/usr/bin/env python3
"""Fuel stability between two runs. usage: cmp.py <labelA> <labelB>
Baseline per-test fuel (pass 1) A vs B, and each mutant's first answered read (per-test final fuel) A vs B."""
import sys, statistics
sys.argv, args = [sys.argv[0]], sys.argv[1:]
exec(open('fuel.py').read().replace("if __name__ == '__main__':\n    main()", ''))
a, b = args
ba, ra = load_fuel(a)
bb, rb = load_fuel(b)


def stab(pairs, what):
    pairs = [(x, y) for x, y in pairs]
    if not pairs:
        print(f'{what}: none'); return
    for lo, hi in ((0, 100), (100, 10_000), (10_000, 10**12)):
        sel = [(x, y) for x, y in pairs if lo <= max(x, y) < hi]
        if not sel:
            continue
        rel = sorted(abs(x - y) / max(x, y, 1) for x, y in sel)
        ident = sum(1 for x, y in sel if x == y)
        print(f'{what} fuel [{lo},{hi}): n={len(sel)} identical={ident} ({100*ident/len(sel):.0f}%) '
              f'rel diff p50 {rel[len(rel)//2]:.3f} p90 {rel[int(.9*len(rel))]:.3f} p99 {rel[int(.99*len(rel))]:.3f} max {rel[-1]:.3f}')
    ratio = [y / x for x, y in pairs if x >= 1000]
    if ratio:
        ratio.sort()
        print(f'{what} B/A ratio (fuel≥1000): min {ratio[0]:.2f} p1 {ratio[int(.01*len(ratio))]:.2f} p99 {ratio[int(.99*len(ratio))]:.2f} max {ratio[-1]:.2f}')


b1a, b1b = ba[1], bb[1]
common = [u for u in set(b1a) | set(b1b) if u != '*']
stab([(b1a.get(u, 0), b1b.get(u, 0)) for u in common], 'baseline')


def first_answered(runs):
    out = {}
    for r in runs:
        if r['res'] and r['res']['failed'] == 0 and not r['res']['cancelled'] and r['mutant'] not in out:
            out[r['mutant']] = r
    return out


fa, fb = first_answered(ra), first_answered(rb)
pairs = []
for m in set(fa) & set(fb):
    x, y = fa[m]['final'], fb[m]['final']
    for u in set(x) | set(y):
        if u != '*':
            pairs.append((x.get(u, 0), y.get(u, 0)))
stab(pairs, 'passing mutant runs')
