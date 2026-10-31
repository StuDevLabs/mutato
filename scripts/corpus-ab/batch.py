#!/usr/bin/env python3
"""Helpers for batch.sh: read targets.tsv, pick targets, and summarise a batch.

    batch.py select  <targets.tsv> [--force] <name|all-ok>...   one name per line
    batch.py show    <targets.tsv> <name> <clone dir>            shell assignments to eval
    batch.py summary <out dir> <name>=<exit code>...             the batch's result table

Tests: python3 -m unittest scripts/corpus-ab/test_batch.py
"""
import argparse, os, re, shlex, sys

COLUMNS = ['name', 'repo', 'local', 'sha', 'project', 'tests', 'args', 'env', 'workers', 'status',
           'used_in', 'notes']
STATUSES = {'ok', 'flaky', 'broken', 'unverified'}


class TargetError(Exception):
    pass


def load(path):
    """The rows of targets.tsv as dicts, '-' read as empty. Rejects a malformed row."""
    rows, header = {}, None
    with open(path) as f:
        for n, line in enumerate(f, 1):
            line = line.rstrip('\n')
            if not line or line.startswith('#'):
                continue
            cells = line.split('\t')
            if header is None:
                if cells != COLUMNS:
                    raise TargetError(f'{path}:{n}: header must be {COLUMNS}, got {cells}')
                header = cells
                continue
            if len(cells) != len(COLUMNS):
                raise TargetError(f'{path}:{n}: {len(cells)} columns, expected {len(COLUMNS)}')
            row = {k: ('' if v == '-' else v) for k, v in zip(COLUMNS, cells)}
            if row['status'] not in STATUSES:
                raise TargetError(f'{path}:{n}: status {row["status"]!r} not one of {sorted(STATUSES)}')
            if row['sha'] and not re.fullmatch(r'[0-9a-f]{7,40}', row['sha']):
                raise TargetError(f'{path}:{n}: sha {row["sha"]!r} is not a commit hash')
            if not row['workers'].isdigit():
                raise TargetError(f'{path}:{n}: workers {row["workers"]!r} is not a number')
            if row['name'] in rows:
                raise TargetError(f'{path}:{n}: duplicate target {row["name"]!r}')
            for k in ('args', 'env'):
                try:
                    shlex.split(row[k])  # an unbalanced quote fails here, not mid-batch
                except ValueError as e:
                    raise TargetError(f'{path}:{n}: {k}: {e}')
            rows[row['name']] = row
    if header is None:
        raise TargetError(f'{path}: no header row')
    return rows


def select(rows, names, force=False):
    """Expand all-ok, keep order, drop repeats. A named broken/unverified target needs force."""
    out = []
    for name in names:
        if name == 'all-ok':
            picked = [r['name'] for r in rows.values() if r['status'] == 'ok']
        elif name in rows:
            row = rows[name]
            if row['status'] in ('broken', 'unverified') and not force:
                raise TargetError(f'{name} is {row["status"]}: {row["notes"]} (pass --force to run it anyway)')
            if not row['sha']:
                raise TargetError(f'{name} has no pinned sha: pin one in targets.tsv first')
            picked = [name]
        else:
            raise TargetError(f'unknown target {name!r}; known: all-ok {" ".join(rows)}')
        out += [p for p in picked if p not in out]
    if not out:
        raise TargetError('no targets selected')
    return out


def show(row, clone):
    """Bash assignments for one target. {clone} in env becomes the clone path."""
    q = shlex.quote
    local = os.path.expanduser(row['local']) if row['local'] else ''
    env = [e.replace('{clone}', clone) for e in shlex.split(row['env'])]
    for e in env:
        if not re.fullmatch(r'[A-Za-z_][A-Za-z0-9_]*=.*', e, re.S):
            raise TargetError(f'{row["name"]}: env entry {e!r} is not VAR=value')
    margs = ['--project', row['project']] + (['--tests-project', row['tests']] if row['tests'] else [])
    margs += shlex.split(row['args'])
    arr = lambda xs: '(' + ' '.join(q(x) for x in xs) + ')'
    return '\n'.join([
        f'T_REPO={q(row["repo"])}', f'T_LOCAL={q(local)}', f'T_SHA={q(row["sha"])}',
        f'T_WORKERS={q(row["workers"])}', f'T_STATUS={q(row["status"])}',
        f'T_ENV={arr(env)}', f'T_ARGS={arr(margs)}',
    ]) + '\n'


def parse_analysis(text):
    """The headline numbers of an analyse.py flag report, or {} if it has none."""
    out = {}
    m = re.search(r'A=(\d+) mutants, B=(\d+), of which (\d+) new in B', text)
    if m:
        out['A'], out['B'], out['new'] = m.groups()
    m = re.search(r'^\s*(PASS|FAIL)\b', text, re.M)
    if m:
        out['revert'] = m.group(1)
    for key, label in (('shipped', r'shipped \(B minus new\)'), ('new_rate', r'NEW')):
        m = re.search(rf'^\s*{label}\s+\d+\s+(\d+)\s+(\d+)\s+([\d.]+%)', text, re.M)
        if m:
            out[key] = f'{m.group(2)}/{m.group(1)} {m.group(3)}'
    return out


def summary(out_dir, results):
    """results: [(name, exit code)]. One line per target, failures named first-class."""
    head = ('target', 'result', 'A', 'B', 'new', 'revert', 'new surv/cov', 'shipped surv/cov')
    lines = [head]
    for name, rc in results:
        path = os.path.join(out_dir, name, 'analysis.txt')
        a = {}
        if os.path.exists(path):
            with open(path) as f:
                a = parse_analysis(f.read())
        if rc == 0:
            result = 'ok'
        elif a.get('revert') == 'FAIL':
            result = 'REVERT FAIL'
        else:
            result = f'FAILED (exit {rc})'
        lines.append((name, result, a.get('A', '-'), a.get('B', '-'), a.get('new', '-'), a.get('revert', '-'),
                      a.get('new_rate', '-'), a.get('shipped', '-')))
    widths = [max(len(str(l[i])) for l in lines) for i in range(len(head))]
    return '\n'.join('  '.join(str(c).ljust(w) for c, w in zip(l, widths)).rstrip() for l in lines) + '\n'


def main(argv):
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = p.add_subparsers(dest='cmd', required=True)
    s = sub.add_parser('select'); s.add_argument('tsv'); s.add_argument('--force', action='store_true')
    s.add_argument('names', nargs='+')
    s = sub.add_parser('show'); s.add_argument('tsv'); s.add_argument('name'); s.add_argument('clone')
    s = sub.add_parser('summary'); s.add_argument('out'); s.add_argument('results', nargs='*')
    a = p.parse_args(argv)
    try:
        if a.cmd == 'select':
            sys.stdout.write(''.join(n + '\n' for n in select(load(a.tsv), a.names, a.force)))
        elif a.cmd == 'show':
            rows = load(a.tsv)
            if a.name not in rows:
                raise TargetError(f'unknown target {a.name!r}')
            sys.stdout.write(show(rows[a.name], a.clone))
        else:
            results = [(r.rsplit('=', 1)[0], int(r.rsplit('=', 1)[1])) for r in a.results]
            sys.stdout.write(summary(a.out, results))
    except TargetError as e:
        print(f'batch.py: {e}', file=sys.stderr)
        return 2
    return 0


if __name__ == '__main__':
    sys.exit(main(sys.argv[1:]))
