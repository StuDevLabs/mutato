#!/usr/bin/env python3
"""Which mutants cross k,c in run A vs run B (first answered or first read). usage: agree.py A B k c"""
import sys
a, b, k, c = sys.argv[1], sys.argv[2], float(sys.argv[3]), float(sys.argv[4])
sys.argv = [sys.argv[0]]
exec(open('fuel.py').read().replace("if __name__ == '__main__':\n    main()", ''))
def crossers(label):
    base, runs = load_fuel(label); rep = load_report(label); reads = load_trace(label)
    by = collections.defaultdict(list)
    for r in runs: by[r['mutant']].append(r)
    any_x = {m for m, rs in by.items() if any(crossing(r, base[1], k, c) for r in rs)}
    first_x = {m for m, rs in by.items() if crossing(rs[0], base[1], k, c)}
    return any_x, first_x, rep, by, base[1], reads
ax, af, ar, aby, ab, ard = crossers(a)
bx, bf, br, bby, bb, brd = crossers(b)
print(f'k={k:g} c={c:g}: first read crosses A {len(af)} B {len(bf)} both {len(af & bf)}; any read A {len(ax)} B {len(bx)} both {len(ax & bx)}')
for m in sorted(af ^ bf):
    side = 'A only' if m in af else 'B only'
    def desc(by, base, rep, reads):
        if m not in by: return 'not run'
        r = by[m][0]; x = crossing(r, base, k, c)
        mx = max(((fu, u) for u, fu in r['final'].items() if u != '*'), default=(0, ''))
        return (f"{rep.get(m,{}).get('status','?')} {','.join(t.get('decision','') for t in reads.get(m,[]))} "
                f"res={'y' if r['res'] else 'n'} maxfuel={mx[0]:,} base={base.get(mx[1],0):,} cross={'y' if x else 'n'}")
    print(f'  {m} {side} {ar.get(m, br.get(m, {})).get("key","")}\n     A: {desc(aby, ab, ar, ard)}\n     B: {desc(bby, bb, br, brd)}')
