#!/usr/bin/env python3
"""Does an InitializerValue site carry any other mutant? (#553)

For each new mutant (analyse.split_new, run B), count the shipped mutants whose span overlaps the
initializer's span: the call's arguments, receiver or operators. A site with none is code no
shipped operator touched; one with some is an extra mutant at a site already mutated. Printed
per target and pooled, split by survived / killed. Usage: overlap.py <target dir>...
"""
import collections, os, sys

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..', 'scripts', 'corpus-ab'))
import analyse  # noqa: E402


def span(m):
    return (m['StartLine'], m['StartColumn']), (m['EndLine'], m['EndColumn'])


def overlaps(a, b):
    (a0, a1), (b0, b1) = span(a), span(b)
    return a['File'] == b['File'] and a0 < b1 and b0 < a1


def target(d):
    A = analyse.load(os.path.join(d, 'A.catalog.json'))
    B = analyse.load(os.path.join(d, 'B.catalog.json'), os.path.join(d, 'B.report.json'))
    new, shipped = analyse.split_new(A, B)
    by_file = collections.defaultdict(list)
    for s in shipped:
        by_file[s['File']].append(s)
    t = collections.Counter()
    for m in new:
        alone = not any(overlaps(m, s) for s in by_file[m['File']])
        t['sites'] += 1
        t['alone'] += alone
        if m['Status'] in analyse.COVERED:
            t['covered'] += 1
            t['covered alone'] += alone
            if m['Status'] == 'Survived':
                t['survived'] += 1
                t['survived alone'] += alone
    return t


def show(name, t):
    pct = lambda n, d: f'{100.0 * n / d:5.1f}%' if d else '    -'
    print(f'   {name:12} sites {t["sites"]:4}, alone {t["alone"]:4} ({pct(t["alone"], t["sites"])});'
          f' covered {t["covered"]:4}, alone {t["covered alone"]:4};'
          f' survived {t["survived"]:3}, alone {t["survived alone"]:3}')


if __name__ == '__main__':
    pooled = collections.Counter()
    for d in sys.argv[1:]:
        t = target(d)
        show(os.path.basename(os.path.normpath(d)), t)
        pooled.update(t)
    show('pooled', pooled)
