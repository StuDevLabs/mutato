#!/usr/bin/env python3
"""Line up a Stryker.NET report and a mutato report mutant by mutant.

usage: python3 -I compare.py STRYKER.json MUTATO.json [--md OUT.md] [--json disagreements.json]

Both inputs are mutation-testing-elements JSON (Stryker's `reports/mutation-report.json`, mutato's
`--json`). The two runs may come from different clones: files are paired by their longest common
path suffix, so `~/a/src/X/A.cs` and `~/b/src/X/A.cs` both become `src/X/A.cs`.

Mutants are paired within the same file and start line, in two passes:
  identical  same span and the same replacement (whitespace ignored; every spelling of "remove
             this statement or block" — `;`, `{}`, `/* removed */` — counts as the same)
  family     otherwise, the same operator family (see FAMILY), nearest column first
Each mutant pairs at most once. Unpaired mutants are one tool's scope, not a verdict difference.

Outputs a markdown summary (stdout, or --md) and a JSON list of the paired mutants where one tool
killed and the other didn't (--json, default ./disagreements.json), the input groundtruth.py takes.
"""
import argparse
import collections
import json
import os
import re
import sys

KILLED, SURVIVED, NOCOV = 'Killed', 'Survived', 'NoCoverage'
# Status -> outcome class. Timeout and RuntimeError are kills in both tools' scores.
OUTCOME = {'Killed': KILLED, 'Timeout': KILLED, 'RuntimeError': KILLED,
           'Survived': SURVIVED, 'NoCoverage': NOCOV}

# Operator family, so a Stryker mutator and the mutato operator doing the same kind of edit pair up.
# Stryker names are matched by prefix (they carry detail: "Linq method mutation (First() to Last())").
STRYKER_FAMILY = [
    ('Arithmetic', 'arithmetic'),
    ('Equality', 'relational'),          # Stryker's "Equality" covers == != < <= > >=
    ('Boolean', 'boolean'),
    ('Logical mutation', 'logical'),
    ('Negate expression', 'unary'),
    ('LogicalNotExpression', 'unary'),
    ('Unary', 'unary'),
    ('Bitwise', 'bitwise'),
    ('PreIncrement', 'update'), ('PreDecrement', 'update'),
    ('PostIncrement', 'update'), ('PostDecrement', 'update'),
    ('Block removal', 'block'),
    ('Statement', 'statement'),
    ('String method', 'stringmethod'),
    ('String', 'string'),
    ('Linq', 'linq'),
    ('Conditional', 'conditional'),
    ('Null coalescing', 'nullcoalescing'),
    ('Object initializer', 'initializer'), ('Array initializer', 'initializer'),
    ('Collection initializer', 'initializer'),
    ('Relational pattern', 'pattern'), ('Logical pattern', 'pattern'), ('Is pattern', 'pattern'),
    ('Math', 'math'),
    ('Regex', 'regex'),
    ('Checked', 'checked'),
]
MUTATO_FAMILY = {
    'Arithmetic': 'arithmetic',
    'Equality': 'relational', 'Comparison': 'relational',
    'Boolean': 'boolean',
    'Logical': 'logical',
    'Unary': 'unary',
    'Bitwise': 'bitwise',
    'Update': 'update',
    # mutato's BlockRemoval removes a call/expression *statement* (`Foo();` -> nothing), which is
    # Stryker's "Statement mutation" on the same span; Stryker's "Block removal" empties a `{...}`.
    'BlockRemoval': 'statement', 'CallRemoval': 'statement', 'AssignmentRemoval': 'statement',
    'String': 'string',
    'StringMethod': 'stringmethod',
    'Linq': 'linq',
    'ForcedConditional': 'conditional',
    'NullCoalescing': 'nullcoalescing',
    'Pattern': 'pattern',
    'Math': 'math',
}


def family(mutator):
    """Operator family for either tool's mutator name; unknown names keep their own name."""
    if mutator in MUTATO_FAMILY:
        return MUTATO_FAMILY[mutator]
    if mutator.endswith('AssignmentExpression mutation') or 'AssignmentExpression to' in mutator:
        return 'assignment'
    if mutator == 'Assignment':
        return 'assignment'
    for prefix, fam in STRYKER_FAMILY:
        if mutator.startswith(prefix):
            return fam
    return mutator.lower()


REMOVED = '<removed>'
_REMOVAL_SPELLINGS = {'', ';', '{}', '/*removed*/'}


def norm_replacement(r):
    """Whitespace-free replacement, with every spelling of a removal folded to one token."""
    s = re.sub(r'\s+', '', r or '')
    return REMOVED if s in _REMOVAL_SPELLINGS else s


def span_text(source_lines, start, end):
    """Original text of a 1-based (line, column) span, end column exclusive."""
    if not source_lines or start[0] > len(source_lines) or end[0] > len(source_lines):
        return None
    if start[0] == end[0]:
        return source_lines[start[0] - 1][start[1] - 1:end[1] - 1]
    parts = [source_lines[start[0] - 1][start[1] - 1:]]
    parts += source_lines[start[0]:end[0] - 1]
    parts.append(source_lines[end[0] - 1][:end[1] - 1])
    return '\n'.join(parts)


def load(path, tool):
    """Read a report into a flat list of mutant dicts plus its test id -> name map."""
    with open(path) as f:
        d = json.load(f)
    root = d.get('projectRoot') or os.path.dirname(os.path.abspath(path))
    tests = {}
    for tf in (d.get('testFiles') or {}).values():
        for t in tf.get('tests') or []:
            tests[norm_test_id(t['id'])] = t.get('name') or t['id']
    out = []
    for fname, fd in d['files'].items():
        full = os.path.normpath(fname if os.path.isabs(fname) else os.path.join(root, fname))
        src = fd.get('source')
        if src is None and os.path.exists(full):
            with open(full, newline='') as fh:
                src = fh.read()
        lines = src.splitlines() if src else []
        for m in fd['mutants']:
            s, e = m['location']['start'], m['location']['end']
            start, end = (s['line'], s['column']), (e['line'], e['column'])
            out.append(dict(
                tool=tool, id=str(m['id']), path=full, start=start, end=end,
                mutator=m['mutatorName'], family=family(m['mutatorName']),
                replacement=m.get('replacement') or '', norm=norm_replacement(m.get('replacement')),
                status=m['status'], outcome=OUTCOME.get(m['status']),
                killedBy=list(m.get('killedBy') or []), statusReason=m.get('statusReason'),
                description=m.get('description'), original=span_text(lines, start, end),
                line_text=lines[start[0] - 1].strip() if lines and start[0] <= len(lines) else ''))
    return out, tests


def norm_test_id(t):
    """Stryker writes GUID test ids with hyphens, mutato without; compare them bare."""
    return t.replace('-', '').lower()


def common_suffix(a, b):
    pa, pb = a.split(os.sep), b.split(os.sep)
    n = 0
    while n < min(len(pa), len(pb)) and pa[-1 - n] == pb[-1 - n]:
        n += 1
    return os.sep.join(pa[len(pa) - n:]) if n else ''


def git_relative(path):
    """Path relative to the enclosing git checkout, or None if it isn't in one (or is gone)."""
    d = os.path.dirname(path)
    while True:
        if os.path.exists(os.path.join(d, '.git')):
            return os.path.relpath(path, d)
        parent = os.path.dirname(d)
        if parent == d:
            return None
        d = parent


def pair_files(spaths, mpaths, rel=git_relative):
    """Map every absolute path in either report to a shared, repo-relative display name.

    Files pair first by their path inside their git checkout (so two clones of one repo line up),
    then by the longest common path suffix (at least the file name), which becomes the name.
    Unpaired files are named relative to their own report's common directory."""
    names = {}
    srel = {p: rel(p) for p in spaths}
    mrel = {p: rel(p) for p in mpaths}
    by_rel = {r: p for p, r in mrel.items() if r}
    taken = set()
    for sp in sorted(spaths):
        mp = by_rel.get(srel[sp]) if srel[sp] else None
        if mp is not None and mp not in taken:
            taken.add(mp)
            names[sp] = names[mp] = srel[sp]
    for sp in sorted(p for p in spaths if p not in names):
        best, best_len = None, 0
        for mp in mpaths:
            if mp in taken:
                continue
            suf = common_suffix(sp, mp)
            n = len(suf.split(os.sep)) if suf else 0
            if n > best_len:
                best, best_len = mp, n
        if best is not None:
            taken.add(best)
            names[sp] = names[best] = srel[sp] or mrel[best] or common_suffix(sp, best)
    for group, rels in ((spaths, srel), (mpaths, mrel)):
        rest = [p for p in group if p not in names]
        if rest:
            base = os.path.commonpath(rest) if len(rest) > 1 else os.path.dirname(rest[0])
            for p in rest:
                names[p] = rels[p] or os.path.relpath(p, base)
    return names


def match(S, M):
    """Pair Stryker and mutato mutants. Returns (pairs, stryker_only, mutato_only); each pair is
    (kind, s, m) with kind 'identical' or 'family'."""
    by_line = collections.defaultdict(lambda: ([], []))
    for m in S:
        by_line[(m['file'], m['start'][0])][0].append(m)
    for m in M:
        by_line[(m['file'], m['start'][0])][1].append(m)
    pairs, s_only, m_only = [], [], []
    for key in sorted(by_line):
        ss, ms = by_line[key]
        ss, ms = list(ss), list(ms)
        for s in list(ss):
            for m in ms:
                if s['start'] == m['start'] and s['end'] == m['end'] and s['norm'] == m['norm']:
                    pairs.append(('identical', s, m))
                    ss.remove(s)
                    ms.remove(m)
                    break
        for s in sorted(ss, key=lambda x: x['start'][1]):
            cands = [m for m in ms if m['family'] == s['family']]
            if cands:
                m = min(cands, key=lambda m: (abs(m['start'][1] - s['start'][1]), m['start'][1]))
                pairs.append(('family', s, m))
                ss.remove(s)
                ms.remove(m)
        s_only += ss
        m_only += ms
    return pairs, s_only, m_only


def tally(ms):
    c = collections.Counter(m['status'] for m in ms)
    o = collections.Counter(m['outcome'] for m in ms)
    tested = o[KILLED] + o[SURVIVED] + o[NOCOV]
    covered = o[KILLED] + o[SURVIVED]
    return dict(
        created=len(ms), tested=tested, killed=o[KILLED], timeout=c['Timeout'],
        survived=o[SURVIVED], nocov=o[NOCOV], compile_error=c['CompileError'],
        ignored=c['Ignored'],
        score=round(100 * o[KILLED] / tested, 2) if tested else None,
        covered_score=round(100 * o[KILLED] / covered, 2) if covered else None)


def tests_named(ids, *maps):
    out = []
    for t in ids:
        k = norm_test_id(t)
        out.append(next((mp[k] for mp in maps if k in mp), t))
    return out


def disagreement(kind, s, m, test_names):
    """One record for groundtruth.py: both sides' mutants, and which to apply."""
    def side(x):
        return dict(id=x['id'], status=x['status'], mutator=x['mutator'],
                    start=list(x['start']), end=list(x['end']), replacement=x['replacement'],
                    original=x['original'],
                    killedBy=tests_named(x['killedBy'], *test_names),
                    statusReason=x['statusReason'])
    return dict(
        key=f"{s['file']}:{s['start'][0]}:{s['start'][1]}:{m['start'][1]}:{s['family']}",
        file=s['file'], line=s['start'][0], family=s['family'], match=kind,
        line_text=s['line_text'] or m['line_text'],
        stryker=side(s), mutato=side(m))


def survivor_lines(ms):
    tested = {(m['file'], m['start'][0]) for m in ms if m['outcome']}
    surv = {(m['file'], m['start'][0]) for m in ms if m['outcome'] == SURVIVED}
    return tested, surv


def md_table(header, rows, numeric=True):
    """Markdown table; with numeric, every column after the first is right-aligned."""
    align = ['---'] + ['---:' if numeric else '---'] * (len(header) - 1)
    out = ['| ' + ' | '.join(header) + ' |', '| ' + ' | '.join(align) + ' |']
    out += ['| ' + ' | '.join(str(c) for c in r) + ' |' for r in rows]
    return '\n'.join(out)


def esc(s, n=70):
    s = ' '.join((s or '').split())
    s = s if len(s) <= n else s[:n - 1] + '…'
    return '`' + s.replace('`', "'").replace('|', '\\|') + '`' if s else ''


def render(sp, mp, S, M, pairs, s_only, m_only, dis):
    lines = [f'# Stryker vs mutato', '',
             f'- Stryker: `{sp}`', f'- mutato: `{mp}`', '']
    ts, tm = tally(S), tally(M)
    rows = []
    for label, k in [('mutants created', 'created'), ('not run: compile error', 'compile_error'),
                     ('not run: ignored', 'ignored'), ('tested', 'tested'),
                     ('killed (incl. timeout)', 'killed'), ('of which timeout', 'timeout'),
                     ('survived', 'survived'), ('no coverage', 'nocov'),
                     ('**score** (killed / tested)', 'score'),
                     ('covered score (killed / killed+survived)', 'covered_score')]:
        f = (lambda v: f'{v}%' if v is not None else '—') if 'score' in k else (lambda v: f'{v:,}')
        rows.append((label, f(ts[k]), f(tm[k])))
    lines += ['## Totals', '', md_table(['', 'Stryker', 'mutato'], rows), '']

    st, ss = survivor_lines(S)
    mt, ms = survivor_lines(M)
    lines += ['## Lines', '', md_table(['', 'lines with a tested mutant', 'survivor lines'], [
        ('Stryker', len(st), len(ss)), ('mutato', len(mt), len(ms)),
        ('both', len(st & mt), len(ss & ms)),
        ('Stryker-only survivor line, mutato tested the line', '', len((ss - ms) & mt)),
        ('Stryker-only survivor line, mutato has no tested mutant there', '', len(ss - mt)),
        ('mutato-only survivor line, Stryker tested the line', '', len((ms - ss) & st)),
        ('mutato-only survivor line, Stryker has no tested mutant there', '', len(ms - st)),
    ]), '']

    kinds = collections.Counter(k for k, _, _ in pairs)
    lines += ['## Pairing', '',
              f"{len(pairs)} pairs: **{kinds['identical']} identical** (same span and replacement), "
              f"{kinds['family']} same-family on the same line. Unpaired: {len(s_only)} Stryker, "
              f"{len(m_only)} mutato (scope, not verdicts).", '']

    order = [KILLED, SURVIVED, NOCOV, 'CompileError', 'Ignored']
    for title, sel in (('identical pairs', 'identical'), ('all pairs', None)):
        grid = collections.Counter((s['status'] if s['outcome'] is None else s['outcome'],
                                    m['status'] if m['outcome'] is None else m['outcome'])
                                   for k, s, m in pairs if sel is None or k == sel)
        cols = [c for c in order if any(g[1] == c for g in grid)] + \
               sorted({g[1] for g in grid} - set(order))
        rws = [r for r in order if any(g[0] == r for g in grid)] + \
              sorted({g[0] for g in grid} - set(order))
        agree = sum(n for (a, b), n in grid.items() if a == b)
        total = sum(grid.values())
        lines += [f'### Agreement, {title}: {agree} of {total} agree', '',
                  md_table(['Stryker ↓ / mutato →'] + cols,
                           [[r] + [grid.get((r, c), '') for c in cols] for r in rws]), '']

    fam = collections.defaultdict(lambda: [0, 0, 0, 0])
    for m in S:
        if m['outcome']:
            fam[m['family']][0] += 1
            fam[m['family']][1] += m['outcome'] == SURVIVED
    for m in M:
        if m['outcome']:
            fam[m['family']][2] += 1
            fam[m['family']][3] += m['outcome'] == SURVIVED
    lines += ['## By operator family (tested mutants)', '',
              md_table(['family', 'Stryker tested', 'Stryker survived', 'mutato tested',
                        'mutato survived'],
                       [(f, *v) for f, v in sorted(fam.items(), key=lambda kv: -kv[1][0] - kv[1][2])]),
              '']

    lines += [f'## Verdict disagreements ({len(dis)})', '',
              'Paired mutants where one tool killed and the other did not. '
              '`groundtruth.py` applies each to a clean tree and runs the real suite.', '']
    for title, want in (('mutato killed, Stryker did not', KILLED), ('Stryker killed, mutato did not', None)):
        sub = [d for d in dis if (OUTCOME[d['mutato']['status']] == KILLED) == (want == KILLED)]
        if not sub:
            continue
        rows = []
        for d in sorted(sub, key=lambda d: (d['file'], d['line'])):
            s, m = d['stryker'], d['mutato']
            killer = m if want == KILLED else s
            why = ', '.join(killer['killedBy'][:2]) or ''
            if killer is m and m.get('statusReason'):
                why = (why + ' — ' if why else '') + m['statusReason']
            rows.append((f"{d['file']}:{d['line']}", d['match'], d['family'], esc(d['line_text'], 50),
                         f"{s['status']} {esc(s['replacement'], 30)}",
                         f"{m['status']} {esc(m['replacement'], 30)}", esc(why, 90)))
        lines += [f'### {title} ({len(sub)})', '',
                  md_table(['site', 'match', 'family', 'source', 'Stryker', 'mutato', 'killed by'], rows,
                           numeric=False),
                  '']
    return '\n'.join(lines)


def compare(sp, mp):
    S, s_tests = load(sp, 'stryker')
    M, m_tests = load(mp, 'mutato')
    names = pair_files({m['path'] for m in S}, {m['path'] for m in M})
    for m in S + M:
        m['file'] = names[m['path']]
    pairs, s_only, m_only = match(S, M)
    dis = [disagreement(k, s, m, (m_tests, s_tests)) for k, s, m in pairs
           if s['outcome'] and m['outcome'] and (s['outcome'] == KILLED) != (m['outcome'] == KILLED)]
    return S, M, pairs, s_only, m_only, dis


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.split('\n\n')[0])
    ap.add_argument('stryker')
    ap.add_argument('mutato')
    ap.add_argument('--md', help='write the markdown here instead of stdout')
    ap.add_argument('--json', default='disagreements.json',
                    help='disagreements for groundtruth.py (default: %(default)s)')
    a = ap.parse_args(argv)
    S, M, pairs, s_only, m_only, dis = compare(a.stryker, a.mutato)
    md = render(a.stryker, a.mutato, S, M, pairs, s_only, m_only, dis)
    if a.md:
        with open(a.md, 'w') as f:
            f.write(md + '\n')
    else:
        print(md)
    with open(a.json, 'w') as f:
        json.dump(dis, f, indent=1)
    print(f'{len(dis)} disagreements -> {a.json}', file=sys.stderr)


if __name__ == '__main__':
    main()
