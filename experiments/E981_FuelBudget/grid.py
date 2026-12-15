#!/usr/bin/env python3
"""k,c grid: usage grid.py label... ; prints per label: runaway caught, held caught, survivors crossing"""
import sys
labels = sys.argv[1:]
sys.argv = [sys.argv[0]]
exec(open('fuel.py').read().replace("if __name__ == '__main__':\n    main()", ''))
KS = [2, 4, 8, 16, 32, 64, 128]
CS = [256, 1024, 4096, 16384, 65536]
for label in labels:
    base, runs = load_fuel(label)
    reads = load_trace(label)
    rep = load_report(label)
    b1 = base[1]
    by_m = collections.defaultdict(list)
    for r in runs:
        by_m[r['mutant']].append(r)
    run_ids = [m for m in by_m if runaway(reads.get(m, []), rep.get(m))]
    held = [m for m, rs in reads.items() if any(t.get('decision') == 'held-for-alone' for t in rs) and m in by_m]
    surv = [m for m in by_m if rep.get(m, {}).get('status') == 'Survived']
    print(f'## {label}: runaway {len(run_ids)}, held {len(held)}, survivors {len(surv)}  (cells: runaway/held/FALSE)')
    print('   k\\c ' + ''.join(f'{c:>14}' for c in CS))
    for k in KS:
        row = []
        for c in CS:
            ru = sum(1 for m in run_ids if crossing(by_m[m][0], b1, k, c))
            he = sum(1 for m in held if crossing(by_m[m][0], b1, k, c))
            fa = sum(1 for m in surv if any(crossing(r, b1, k, c) for r in by_m[m]))
            row.append(f'{ru}/{he}/{fa}')
        print(f'{k:>6} ' + ''.join(f'{x:>14}' for x in row))
