#!/usr/bin/env python3
"""Pool E45's flag-mode outputs into the per-sub-shape table the evidence doc quotes.

    python3 -I experiments/E45_ForceConditionals/pool.py <out-dir> <target>...

For each target directory (A.catalog.json, B.catalog.json, B.report.json from
scripts/corpus-ab/run.sh flag) it splits run B into the new ForcedConditional set and the
shipped set, then reports survival of covered:

- per sub-shape: where the condition sits (ternary / if / if-else / loop) x forced value;
- per condition kind: bare bool vs everything a shipped operator already mutates;
- the cross of the two, which is what each sub-shape is disposed on;
- for the new survivors, how many have NO shipped survivor inside the same condition span
  (the "new signal" share: a survivor no shipped mutant at the site already reports).
"""
import collections, os, re, sys

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), '../../scripts/corpus-ab'))
from analyse import COVERED, load, split_new  # noqa: E402

SYM = re.compile(r'force (\S+) (true|false) \((\w+)\)')


def shape(m):
    site, value, kind = SYM.match(m['Symbol']).groups()
    site = 'loop' if site in ('while', 'do', 'for') else site
    return site, value, kind


def group(m):
    site, value, kind = shape(m)
    return f'{site} -> {value}, {"bare" if kind == "bare" else "not bare"}'


def cell(ms):
    cov = [m for m in ms if m['Status'] in COVERED]
    surv = sum(m['Status'] == 'Survived' for m in cov)
    return f'{surv}/{len(cov)} {100 * surv / len(cov):3.0f}%' if cov else '-'


def within(inner, outer):
    return (inner['File'] == outer['File']
            and (inner['StartLine'], inner['StartColumn']) >= (outer['StartLine'], outer['StartColumn'])
            and (inner['EndLine'], inner['EndColumn']) <= (outer['EndLine'], outer['EndColumn']))


def row(label, ms):
    cov = [m for m in ms if m['Status'] in COVERED]
    surv = [m for m in cov if m['Status'] == 'Survived']
    pct = f'{100 * len(surv) / len(cov):5.1f}%' if cov else '    -'
    return f'   {label:<34} {len(ms):6} {len(cov):6} {len(surv):6} {pct:>7}'


def main(out, targets):
    pooled_new, pooled_shipped = [], []
    header = f'   {"set":<34} {"total":>6} {"cover":>6} {"surv":>6} {"surv%":>7}'
    for t in targets:
        d = os.path.join(out, t)
        A = load(os.path.join(d, 'A.catalog.json'))
        B = load(os.path.join(d, 'B.catalog.json'), os.path.join(d, 'B.report.json'))
        new, shipped = split_new(A, B)
        new = [m for m in new if m['Category'] == 'ForcedConditional']
        for m in new + shipped:
            m['Target'] = t
        pooled_new += new
        pooled_shipped += shipped
        print(f'== {t}')
        print(header)
        print(row('shipped (same run)', shipped))
        print(row('ForcedConditional', new))
        print()

    print('== pooled, every target')
    print(header)
    print(row('shipped (same runs)', pooled_shipped))
    print(row('ForcedConditional', pooled_new))
    print('   -- by sub-shape (site x forced value) --')
    by = collections.defaultdict(list)
    for m in pooled_new:
        site, value, _ = shape(m)
        by[f'{site} -> {value}'].append(m)
    for k in sorted(by):
        print(row(k, by[k]))
    print('   -- by condition kind --')
    by = collections.defaultdict(list)
    for m in pooled_new:
        by[shape(m)[2]].append(m)
    for k in sorted(by):
        print(row(k, by[k]))
    print('   -- sub-shape x bare / not bare --')
    by = collections.defaultdict(list)
    for m in pooled_new:
        site, value, kind = shape(m)
        by[f'{site} -> {value}, {"bare" if kind == "bare" else "not bare"}'].append(m)
    for k in sorted(by):
        print(row(k, by[k]))

    print('   -- per target: covered / survived per sub-shape (rates compare within a run) --')
    groups = sorted({group(m) for m in pooled_new})
    print(f'   {"":<34}' + ''.join(f'{t:>16}' for t in targets))
    shipped_by_t = {t: [m for m in pooled_shipped if m['Target'] == t] for t in targets}
    print(f'   {"shipped":<34}' + ''.join(f'{cell(shipped_by_t[t]):>16}' for t in targets))
    for g in groups:
        print(f'   {g:<34}' + ''.join(
            f'{cell([m for m in pooled_new if m["Target"] == t and group(m) == g]):>16}' for t in targets))

    print('   -- new survivors with no shipped survivor inside the condition --')
    shipped_surv = collections.defaultdict(list)
    for m in pooled_shipped:
        if m['Status'] == 'Survived':
            shipped_surv[(m['Target'], m['File'])].append(m)
    by = collections.defaultdict(lambda: [0, 0])
    for m in pooled_new:
        if m['Status'] != 'Survived':
            continue
        site, value, kind = shape(m)
        k = f'{site} -> {value}, {"bare" if kind == "bare" else "not bare"}'
        alone = not any(within(s, m) for s in shipped_surv[(m['Target'], m['File'])])
        by[k][0] += alone
        by[k][1] += 1
    for k in sorted(by):
        print(f'   {k:<34} {by[k][0]:3} of {by[k][1]:3} alone')


if __name__ == '__main__':
    if len(sys.argv) < 3:
        sys.exit(__doc__)
    main(sys.argv[1], sys.argv[2:])
