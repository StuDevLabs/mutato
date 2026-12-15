#!/usr/bin/env python3
"""Verdict flips between two runs, keyed by mutant key. usage: flips.py A B"""
import sys
a, b = sys.argv[1], sys.argv[2]
sys.argv = [sys.argv[0]]
exec(open('fuel.py').read().replace("if __name__ == '__main__':\n    main()", ''))
ra, rb = load_report(a), load_report(b)
ka = {v['key']: v for v in ra.values()}; kb = {v['key']: v for v in rb.values()}
fl = [(k, ka[k]['status'], kb[k]['status'], ka[k]['reason'][:90], kb[k]['reason'][:90]) for k in ka if k in kb and ka[k]['status'] != kb[k]['status']]
fuel_b = sum(1 for v in rb.values() if 'MutationFuelException' in v['reason'])
print(f'{a} vs {b}: {len(ka)} / {len(kb)} mutants, {len(fl)} flips; fuel kills in B: {fuel_b}')
for f in fl[:40]:
    fuel = 'FUEL ' if 'MutationFuelException' in f[4] else ''
    print(f'  {fuel}{f[0]}: {f[1]} -> {f[2]}\n      A: {f[3]}\n      B: {f[4]}')
