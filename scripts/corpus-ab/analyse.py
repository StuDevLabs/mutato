#!/usr/bin/env python3
"""Corpus A/B analysis for a gated flag, or for a run against a saved control (#408).

  analyse.py flag A.catalog.json B.catalog.json B.report.json [--sample N] [--seed S] [--survivors-tsv PATH]
  analyse.py diff CONTROL.catalog.json RUN.catalog.json [--control-report R] [--run-report R] [--list N]

`flag`: A is the control run with the flag(s) OFF (unscored is fine — only its catalog is
read), B is the run with the flag(s) ON, catalog + Stryker JSON. A mutant of B is NEW when
its identity (file, span, category, symbol, replacement) has no partner in A — so a flag
that adds a whole category and a flag that extends an existing one (Linq, Bitwise) are
measured the same way, and nothing needs to name the category. Every rate is survivors as
a share of COVERED mutants, compared within run B only. Exit 1 when the revert check fails.

`diff`: per-file, per-category counts of one run against a saved control catalog, for
changes that remove (or move) mutants instead of adding a gated category, and the mutants
on each side with no partner on the other, statuses from whichever report was given.

See README.md next to this file for how to read each section.
"""
import argparse, collections, csv, json, os, random, sys
from typing import NamedTuple

KILLED = ('Killed', 'Timeout')


def load(catalog, report=None):
    """The catalog's mutants, each with a Status from the report (by id), else Pending."""
    with open(catalog) as f:
        ms = json.load(f)
    status = {}
    if report:
        with open(report) as f:
            files = json.load(f)['files']
        for node in files.values():
            for m in node['mutants']:
                status[int(m['id'])] = m['status']
    for m in ms:
        m['Status'] = status.get(m['Id'], 'Pending')
    return ms


def key(m):
    return (m['File'], m['StartLine'], m['StartColumn'], m['EndLine'], m['EndColumn'],
            m['Category'], m['Symbol'], m.get('Replacement'))


def unmatched(xs, ys):
    """The mutants of xs with no identity partner in ys, matched as a multiset."""
    left = collections.Counter(key(y) for y in ys)
    out = []
    for x in xs:
        k = key(x)
        if left[k]:
            left[k] -= 1
        else:
            out.append(x)
    return out


def split_new(A, B):
    """(new, shipped) partition of B: new = no identity partner in A."""
    new = unmatched(B, A)
    ids = {id(m) for m in new}
    return new, [m for m in B if id(m) not in ids]


class Change(NamedTuple):
    file: str
    category: str
    a: int
    b: int
    lost: int
    gained: int


def _changes(A, B, categories=None):
    ca = collections.Counter((m['File'], m['Category']) for m in A)
    cb = collections.Counter((m['File'], m['Category']) for m in B)
    lost = collections.Counter((m['File'], m['Category']) for m in unmatched(A, B))
    gained = collections.Counter((m['File'], m['Category']) for m in unmatched(B, A))
    cells = set(ca) | set(cb)
    if categories is not None:
        cells = {c for c in cells if c[1] in categories}
    return [Change(f, c, ca[(f, c)], cb[(f, c)], lost[(f, c)], gained[(f, c)])
            for f, c in sorted(cells) if ca[(f, c)] != cb[(f, c)] or lost[(f, c)]]


def pre_existing_changes(A, B):
    """Per-file, per-category rows where a category A already had changed between A and B.
    A row with lost > 0 is the #357 hazard: mutants the flag made disappear (a backstop
    whole-file revert loses every category in the file)."""
    return _changes(A, B, {m['Category'] for m in A})


class Rate(NamedTuple):
    total: int
    covered: int
    survived: int
    timeouts: int
    pct: float


def rate(ms):
    c = [m for m in ms if m['Status'] != 'NoCoverage']
    s = sum(1 for m in c if m['Status'] == 'Survived')
    return Rate(len(ms), len(c), s, sum(1 for m in ms if m['Status'] == 'Timeout'),
                100.0 * s / len(c) if c else float('nan'))


class Diff(NamedTuple):
    changes: list
    removed: list
    added: list


def diff(control, run):
    return Diff(_changes(control, run), unmatched(control, run), unmatched(run, control))


# ---- rendering ----

def base(p):
    return os.path.basename(p)


def where(m):
    return '%s.%s' % (m['DeclaringType'].split('.')[-1], m['MethodName'])


def replacement(m):
    r = m.get('Replacement')
    return '/* removed */' if r == '' else (r if r is not None else m['Symbol'])


def rate_row(name, ms):
    r = rate(ms)
    return '   %-38s %6d %6d %6d %6.1f%% %5d' % (name, r.total, r.covered, r.survived, r.pct, r.timeouts)


RATE_HEAD = '   %-38s %6s %6s %6s %7s %5s' % ('set', 'total', 'cover', 'surv', 'surv%', 'tmo')


def by(ms, f):
    g = collections.defaultdict(list)
    for m in ms:
        g[f(m)].append(m)
    return sorted(g.items(), key=lambda kv: (-len(kv[1]), kv[0]))


def mutant_line(m):
    return '   #%-5d %-10s %-28s %-30s %s:%d  %s  =>  %s' % (
        m['Id'], m['Status'], m['Symbol'][:28], where(m)[:30], base(m['File']), m['StartLine'],
        m['LineText'].strip(), replacement(m))


def write_tsv(path, ms):
    with open(path, 'w', newline='') as f:
        w = csv.writer(f, delimiter='\t', lineterminator='\n')
        w.writerow(['id', 'status', 'category', 'symbol', 'file', 'line', 'method', 'source', 'replacement'])
        for m in sorted(ms, key=lambda m: (m['File'], m['StartLine'], m['StartColumn'])):
            w.writerow([m['Id'], m['Status'], m['Category'], m['Symbol'], m['File'], m['StartLine'],
                        where(m), m['LineText'].strip(), replacement(m)])


def flag_main(a):
    A = load(a.control_catalog)
    B = load(a.catalog, a.report)
    new, shipped = split_new(A, B)

    print('== 1. revert check: per-file counts of pre-existing categories, A (off) vs B (on)')
    print('   A=%d mutants, B=%d, of which %d new in B' % (len(A), len(B), len(new)))
    rows = pre_existing_changes(A, B)
    failed = any(r.lost for r in rows)
    if not rows:
        print('   PASS: per-file counts identical for every pre-existing category — no file reverted')
    else:
        print('   %s: %d file/category cells changed%s' % (
            'FAIL' if failed else 'PASS', len(rows),
            '' if failed else ' — all gains, none lost: the flag extends these categories (read them in section 2)'))
        print('   %-40s %-24s %6s %6s %6s %6s' % ('file', 'category', 'A', 'B', 'lost', 'gained'))
        for r in rows:
            print('   %-40s %-24s %6d %6d %6d %6d' % (base(r.file), r.category, r.a, r.b, r.lost, r.gained))

    print('\n== 2. survival of covered, run B (new vs the same run\'s shipped set)')
    print(RATE_HEAD)
    print(rate_row('shipped (B minus new)', shipped))
    print(rate_row('NEW', new))
    print('   -- new, by category --')
    for c, ms in by(new, lambda m: m['Category']):
        print(rate_row(c, ms))
    print('   -- new, by symbol --')
    for s, ms in by(new, lambda m: m['Symbol']):
        print(rate_row(s[:38], ms))
    print('   -- new, top files (total / covered / survived) --')
    for f, ms in by(new, lambda m: m['File'])[:8]:
        r = rate(ms)
        print('   %-40s %5d / %5d / %5d' % (base(f), r.total, r.covered, r.survived))

    surv = [m for m in new if m['Status'] == 'Survived']
    random.seed(a.seed)
    sample = surv if a.sample <= 0 else random.sample(surv, min(a.sample, len(surv)))
    print('\n== 3. survivors of the new set: %s of %d (seed %d)' % (
        'all' if len(sample) == len(surv) else len(sample), len(surv), a.seed))
    for m in sorted(sample, key=lambda m: (m['File'], m['StartLine'], m['StartColumn'])):
        print(mutant_line(m))
    if a.survivors_tsv:
        write_tsv(a.survivors_tsv, surv)
        print('   full listing: %s' % a.survivors_tsv)
    return 1 if failed else 0


def diff_main(a):
    C = load(a.control_catalog, a.control_report)
    R = load(a.catalog, a.run_report)
    d = diff(C, R)
    print('== 1. per-file, per-category counts: control vs run')
    print('   control=%d mutants, run=%d; %d with no partner in the run, %d new in the run' % (
        len(C), len(R), len(d.removed), len(d.added)))
    if not d.changes:
        print('   identical: every file has the same mutants in every category')
    else:
        print('   %-40s %-24s %6s %6s %6s %6s' % ('file', 'category', 'ctrl', 'run', 'lost', 'gained'))
        for r in d.changes:
            print('   %-40s %-24s %6d %6d %6d %6d' % (base(r.file), r.category, r.a, r.b, r.lost, r.gained))
        print('   -- totals by category (ctrl -> run) --')
        cc = collections.Counter(m['Category'] for m in C); rc = collections.Counter(m['Category'] for m in R)
        for c in sorted({r.category for r in d.changes}):
            print('   %-40s %6d -> %d' % (c, cc[c], rc[c]))

    if a.control_report or a.run_report:
        print('\n== 2. survival of covered')
        print(RATE_HEAD)
        if a.control_report:
            print(rate_row('control', C))
            print(rate_row('removed (statuses from control)', d.removed))
        if a.run_report:
            print(rate_row('run', R))
            print(rate_row('added (statuses from run)', d.added))

    for title, ms in (('removed: in the control, not in the run', d.removed),
                      ('added: in the run, not in the control', d.added)):
        if not ms:
            continue
        print('\n== %s (%d), by category' % (title, len(ms)))
        for c, group in by(ms, lambda m: m['Category']):
            st = collections.Counter(m['Status'] for m in group)
            print('   -- %s: %d (%s)' % (c, len(group), ', '.join('%s %d' % kv for kv in sorted(st.items()))))
            # Survivors first: they are what a removal change is for.
            shown = sorted(group, key=lambda m: (m['Status'] != 'Survived', m['File'], m['StartLine']))
            for m in shown if a.list <= 0 else shown[:a.list]:
                print(mutant_line(m))
            if 0 < a.list < len(group):
                print('   … %d more (--list 0 for all)' % (len(group) - a.list))
    return 0


def main(argv=None):
    p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    sub = p.add_subparsers(dest='mode', required=True)
    f = sub.add_parser('flag', help='A (flag off) vs B (flag on), scored on B')
    f.add_argument('control_catalog'); f.add_argument('catalog'); f.add_argument('report')
    f.add_argument('--sample', type=int, default=20, help='survivors to list (0 = all)')
    f.add_argument('--seed', type=int, default=408)
    f.add_argument('--survivors-tsv', help='write every new survivor here')
    d = sub.add_parser('diff', help='one run against a saved control catalog')
    d.add_argument('control_catalog'); d.add_argument('catalog')
    d.add_argument('--control-report'); d.add_argument('--run-report')
    d.add_argument('--list', type=int, default=25, help='mutants to list per category (0 = all)')
    a = p.parse_args(argv)
    return flag_main(a) if a.mode == 'flag' else diff_main(a)


if __name__ == '__main__':
    sys.exit(main())
