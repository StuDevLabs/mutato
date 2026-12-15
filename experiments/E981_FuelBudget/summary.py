#!/usr/bin/env python3
"""One row per observe run at k,c: usage summary.py k c label..."""
import sys, re
k, c = float(sys.argv[1]), float(sys.argv[2]); labels = sys.argv[3:]
sys.argv = [sys.argv[0]]
exec(open('fuel.py').read().replace("if __name__ == '__main__':\n    main()", ''))
print('| run | load at end | wall | held | alone reads (s) | alone flips | held fuel catches | of the alone reads (s) | loop-budget kills | survivors crossing |')
print('|---|---|---|---|---|---|---|---|---|---|')
for label in labels:
    log = open(f'{W}/{label}.log').read()
    wall = re.search(r'Elapsed .*?: ([\d:.]+)', log).group(1)
    load = re.search(r'## exit .* load=([\d.]+)', log).group(1)
    m = re.search(r'alone\s+: (\d+) kill\(s\) held, (\d+) re-scored alone, (\d+) flipped to survived in ([\d.]+)s', log)
    held_n, read_n, flips, secs = (m.groups() if m else ('0', '0', '0', '0'))
    base, runs = load_fuel(label); reads = load_trace(label); rep = load_report(label); b1 = base[1]
    by = collections.defaultdict(list)
    for r in runs: by[r['mutant']].append(r)
    held = [mm for mm, rs in reads.items() if any(t.get('decision') == 'held-for-alone' for t in rs) and mm in by]
    caught = {mm for mm in held if crossing(by[mm][0], b1, k, c)}
    alone = [t for rs in reads.values() for t in rs if t.get('sweep') == 'alone']
    ac = [t for t in alone if int(t['id']) in caught]
    loopk = sum(1 for mm, v in rep.items() if 'MutationLoopException' in v['reason'])
    surv = [mm for mm in by if rep.get(mm, {}).get('status') == 'Survived']
    fa = sum(1 for mm in surv if any(crossing(r, b1, k, c) for r in by[mm]))
    print(f'| {label} | {load} | {wall} | {held_n} | {read_n} ({secs}) | {flips} | {len(caught)} of {len(held)} | {len(ac)} ({sum(t.get("elapsed_ms",0) for t in ac)/1000:.1f}) | {loopk} | {fa} |')
