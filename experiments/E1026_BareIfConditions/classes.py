#!/usr/bin/env python3
"""Survival of the new bare-bool `if` mutants by condition class and forced value.

    python3 -I experiments/E1026_BareIfConditions/classes.py <out-dir> <target>...

A class is read off the condition's source line: the four idioms the survivor reading
found repeated (cancellation polls, log/telemetry `Enabled` guards, `Dispose(bool)`'s
`disposing`, platform checks), and everything else. "other-only" is the rate a refusal of
all four would leave. Output: results/classes.txt.
"""
import collections, os, re, sys

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), '../../scripts/corpus-ab'))
from analyse import COVERED, load, split_new  # noqa: E402

CLASSES = [('cancellation poll', re.compile(r'IsCancellationRequested')),
           ('log/telemetry enabled guard', re.compile(r'\bIsEnabled\(|\bEnabled\)')),
           ('Dispose(bool) disposing', re.compile(r'if \(disposing\)')),
           ('platform check', re.compile(r'IsUnix|IsWindows|IsOSPlatform|isWindowsPlatform'))]


def line(m, cache={}):
    p = m['File']  # absolute, in batch.sh's private clone
    if p not in cache:
        cache[p] = open(p, encoding='utf-8-sig').read().split('\n')
    return cache[p][m['StartLine'] - 1]


def main(out, targets):
    tot, surv = collections.Counter(), collections.Counter()
    for t in targets:
        d = os.path.join(out, t)
        A = load(os.path.join(d, 'A.catalog.json'))
        B = load(os.path.join(d, 'B.catalog.json'), os.path.join(d, 'B.report.json'))
        new, _ = split_new(A, B)
        for m in new:
            if m['Status'] not in COVERED:
                continue
            src = line(m)
            val = 'true' if ' true ' in m['Symbol'] else 'false'
            cls = next((n for n, r in CLASSES if r.search(src)), 'other')
            tot[(cls, val)] += 1
            surv[(cls, val)] += m['Status'] == 'Survived'
    for k in sorted(tot):
        print(f'{k[0]:<30} {k[1]:<6} {surv[k]}/{tot[k]}')
    for val in ('true', 'false', 'both'):
        ks = [k for k in tot if val == 'both' or k[1] == val]
        o = [k for k in ks if k[0] == 'other']
        print(f'forced {val:<5}  all {sum(surv[k] for k in ks)}/{sum(tot[k] for k in ks)}'
              f'  other-only {sum(surv[k] for k in o)}/{sum(tot[k] for k in o)}')


if __name__ == '__main__':
    if len(sys.argv) < 3:
        sys.exit(__doc__)
    main(sys.argv[1], sys.argv[2:])
