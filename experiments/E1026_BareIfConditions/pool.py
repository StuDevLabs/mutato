#!/usr/bin/env python3
"""Pool E1026's flag-mode outputs into the per-sub-shape table the evidence doc quotes.

    python3 -I experiments/E1026_BareIfConditions/pool.py <out-dir> <target>...

For each target directory (A.catalog.json, B.catalog.json, B.report.json from
scripts/corpus-ab/run.sh flag) it splits run B into the new ForcedConditional set (every
one a bare-bool `if` or `if`/`else` forcing: the flag opens nothing else) and the shipped
set, then reports survival of covered per target and pooled, by sub-shape
(`if` / `if-else` x forced value). It also lists every new survivor with its source line,
for the composition reading.
"""
import collections, os, re, sys

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), '../../scripts/corpus-ab'))
from analyse import COVERED, load, split_new  # noqa: E402

SYM = re.compile(r'force (\S+) (true|false) \((\w+)\)')
SHAPES = ['if -> true', 'if -> false', 'if-else -> true', 'if-else -> false']


def shape(m):
    site, value, kind = SYM.match(m['Symbol']).groups()
    assert kind == 'bare' and site in ('if', 'if-else'), m['Symbol']
    return f'{site} -> {value}'


def counts(ms):
    cov = [m for m in ms if m['Status'] in COVERED]
    return sum(m['Status'] == 'Survived' for m in cov), len(cov)


def cell(ms):
    s, c = counts(ms)
    return f'{s}/{c} ({100 * s / c:.1f}%)' if c else '-'


def source_line(m, cache={}):
    path = m['File']  # absolute, in batch.sh's private clone
    if path not in cache:
        try:
            cache[path] = open(path, encoding='utf-8-sig').read().split('\n')
        except OSError:
            cache[path] = []
    lines = cache[path]
    i = m['StartLine'] - 1
    return lines[i].strip()[:150] if 0 <= i < len(lines) else '?'


def main(out, targets):
    rows, pooled_new, pooled_shipped, survivors = [], [], [], []
    for t in targets:
        d = os.path.join(out, t)
        A = load(os.path.join(d, 'A.catalog.json'))
        B = load(os.path.join(d, 'B.catalog.json'), os.path.join(d, 'B.report.json'))
        new, shipped = split_new(A, B)
        other = [m for m in new if m['Category'] != 'ForcedConditional']
        assert not other, f'{t}: the flag opened more than ForcedConditional: {other[:3]}'
        by = collections.defaultdict(list)
        for m in new:
            by[shape(m)].append(m)
            if m['Status'] == 'Survived':
                survivors.append((t, m, source_line(m)))
        rows.append((t, shipped, new, by))
        pooled_new += new
        pooled_shipped += shipped

    w = 18
    print(f'{"set":<20}' + ''.join(f'{t:>{w}}' for t, *_ in rows) + f'{"pooled":>{w}}')
    print(f'{"shipped (same run)":<20}' + ''.join(f'{cell(s):>{w}}' for _, s, _, _ in rows)
          + f'{cell(pooled_shipped):>{w}}')
    print(f'{"bare if, all":<20}' + ''.join(f'{cell(n):>{w}}' for _, _, n, _ in rows) + f'{cell(pooled_new):>{w}}')
    for sh in SHAPES:
        pooled = [m for m in pooled_new if shape(m) == sh]
        print(f'{sh:<20}' + ''.join(f'{cell(by[sh]):>{w}}' for _, _, _, by in rows) + f'{cell(pooled):>{w}}')
    print()
    nocov = sum(m['Status'] == 'NoCoverage' for m in pooled_new)
    print(f'new mutants: {len(pooled_new)} ({nocov} no coverage); shipped: {len(pooled_shipped)}; '
          f'+{100 * len(pooled_new) / len(pooled_shipped):.1f}% on the shipped count')
    print()
    print('== every new survivor')
    for t, m, src in sorted(survivors, key=lambda x: (x[0], x[1]['File'], x[1]['StartLine'])):
        rel = m['File'].split(f'/clones/{t}/', 1)[-1]
        print(f'{t}\t{rel}:{m["StartLine"]}\t{m["Symbol"]}\t{src}')


if __name__ == '__main__':
    if len(sys.argv) < 3:
        sys.exit(__doc__)
    main(sys.argv[1], sys.argv[2:])
