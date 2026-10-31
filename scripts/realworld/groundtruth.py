#!/usr/bin/env python3
"""Ground-truth each Stryker/mutato disagreement: apply the mutant to a clean clone, build, run the
real suite, restore.

usage: python3 -I groundtruth.py DISAGREEMENTS.json --repo CLONE --test-cmd 'dotnet test ...'
                                 [--build-cmd 'dotnet build ...'] [--log gt.jsonl] [--timeout 600]
                                 [--side auto|mutato|stryker|both] [--limit N] [--summary]

DISAGREEMENTS.json is compare.py's --json output. Each record carries both tools' mutants; with
--side auto (the default) an identical pair is run once and a same-family pair runs each tool's
mutant separately, since they are different edits.

Verdicts: Killed (suite failed), Survived (suite passed), Timeout (killed after --timeout; a hang
is a kill), CompileError, Regenerated (the build rewrote the patched file, so the mutant never ran:
the file is generated, patch its source instead), SourceMismatch (the span no longer holds the text
the report saw: wrong commit or wrong clone), FileNotFound.

Safety, because a crash mid-patch used to leave the tree dirty:
- refuses to start on a clone with uncommitted changes to tracked files;
- before patching, writes the pristine file to <log>.inflight; on start, restores any file an
  interrupted run left behind; on SIGTERM/SIGINT, restores before exiting;
- appends one JSON line per finished case to --log and skips those on restart, so it resumes.
Run it under `job run` (see docs/agents/stryker-trial.md): a hung testhost or a 20 GB suite then
dies inside its own unit, and `job stop` is safe.

Removal mutants are applied as `{ }`, whatever the report spells them as: Stryker's `;` after an
`if (...)` is CS0642 (an error under TreatWarningsAsErrors), and mutato's `/* removed */` as an
`if`'s only statement swallows the next one. An empty block is a valid statement everywhere.
"""
import argparse
import collections
import json
import os
import re
import signal
import subprocess
import sys
import time

REMOVAL_SPELLINGS = {'', ';', '{}', '/*removed*/'}


def effective_replacement(replacement):
    """The text to write for a mutant's replacement: every removal spelling becomes `{ }`."""
    if re.sub(r'\s+', '', replacement or '') in REMOVAL_SPELLINGS:
        return '{ }'
    return replacement


def offset(text, line, col):
    """0-based character offset of a 1-based (line, column) position. Columns count characters,
    and a line ends at '\\n' (a preceding '\\r' belongs to the line), as both tools report them."""
    pos = 0
    for _ in range(line - 1):
        nl = text.find('\n', pos)
        if nl < 0:
            raise ValueError(f'line {line} is past the end of the file')
        pos = nl + 1
    return pos + col - 1


def apply_mutant(text, start, end, replacement, original=None):
    """Return text with the (start, end) span replaced. If original is given and the span doesn't
    hold it (whitespace ignored), raise SourceMismatch."""
    a, b = offset(text, *start), offset(text, *end)
    if original is not None and re.sub(r'\s+', '', text[a:b]) != re.sub(r'\s+', '', original):
        raise SourceMismatch(f'span holds {text[a:b][:60]!r}, report saw {original[:60]!r}')
    return text[:a] + effective_replacement(replacement) + text[b:]


def squash(text):
    return re.sub(r'\s+', '', text or '')


class SourceMismatch(Exception):
    pass


def cases(disagreements, side):
    """Expand compare.py records into one case per mutant to run."""
    out = []
    for d in disagreements:
        s, m = d['stryker'], d['mutato']
        same = (s['start'] == m['start'] and s['end'] == m['end']
                and squash(effective_replacement(s['replacement']))
                == squash(effective_replacement(m['replacement'])))
        if side == 'auto':
            sides = ['mutato'] if same else ['mutato', 'stryker']
        elif side == 'both':
            sides = ['mutato', 'stryker']
        else:
            sides = [side]
        for sd in sides:
            x = d[sd]
            out.append(dict(
                case=f"{d['file']}:{x['start'][0]}:{x['start'][1]}-{x['end'][0]}:{x['end'][1]}:"
                     f"{effective_replacement(x['replacement'])}",
                key=d['key'], file=d['file'], side=sd, same_mutant=same, start=x['start'],
                end=x['end'], replacement=x['replacement'], original=x.get('original'),
                stryker=s['status'], mutato=m['status'], family=d.get('family')))
    return out


def resolve(repo, rel):
    """Find a report's file in the clone: the path itself, else the one tracked file ending in it."""
    p = os.path.join(repo, rel)
    if os.path.exists(p):
        return p
    tracked = subprocess.run(['git', 'ls-files'], cwd=repo, capture_output=True, text=True,
                             check=True).stdout.splitlines()
    parts = rel.split(os.sep)
    for n in range(len(parts) - 1, 0, -1):
        suffix = os.sep.join(parts[-n:])
        hits = [t for t in tracked if t == suffix or t.endswith(os.sep + suffix)]
        if len(hits) == 1:
            return os.path.join(repo, hits[0])
        if len(hits) > 1:
            return None
    return None


class Tree:
    """The one file currently patched, and how to put it back."""

    def __init__(self, inflight):
        self.inflight = inflight

    def recover(self):
        """On start: put back a file an interrupted run left patched."""
        if self._put_back():
            print('restored a file left patched by an interrupted run', file=sys.stderr)

    def patch(self, path, pristine, mutated):
        tmp = self.inflight + '.tmp'
        with open(tmp, 'w') as f:
            json.dump(dict(path=path, pristine=pristine), f)
        os.replace(tmp, self.inflight)
        write(path, mutated)

    def restore(self):
        self._put_back()

    def _put_back(self):
        if not os.path.exists(self.inflight):
            return False
        with open(self.inflight) as f:
            st = json.load(f)
        write(st['path'], st['pristine'])
        os.remove(self.inflight)
        return True


def read(path):
    with open(path, newline='') as f:
        return f.read()


def write(path, text):
    with open(path, 'w', newline='') as f:
        f.write(text)


def run(cmd, cwd, timeout):
    """Run a shell command in its own process group; on timeout kill the whole group (test hosts
    outlive their parent otherwise). Returns (returncode or None on timeout, output)."""
    p = subprocess.Popen(cmd, shell=True, cwd=cwd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                         text=True, errors='replace', start_new_session=True)
    try:
        out, _ = p.communicate(timeout=timeout)
        return p.returncode, out
    except subprocess.TimeoutExpired:
        os.killpg(p.pid, signal.SIGKILL)
        out, _ = p.communicate()
        return None, out


COMPILE_ERROR = re.compile(r'error (CS|FS|BC)\d+')


def compile_error(out):
    m = COMPILE_ERROR.search(out)
    if not m:
        return None
    line = out[out.rfind('\n', 0, m.start()) + 1:out.find('\n', m.end())]
    return line.strip()[-200:]


def summary_lines(out):
    keep = [l.strip() for l in out.splitlines()
            if re.search(r'Failed!|Passed!|failed:|Total tests|^\s*Failed |\[FAIL\]|error ', l)]
    return keep[:6]


def dirty(repo):
    r = subprocess.run(['git', 'status', '--porcelain', '--untracked-files=no'], cwd=repo,
                       capture_output=True, text=True, check=True)
    return r.stdout.strip()


def ground_truth(case, repo, tree, build_cmd, test_cmd, timeout):
    path = resolve(repo, case['file'])
    if path is None:
        return dict(truth='FileNotFound', detail=case['file'])
    pristine = read(path)
    try:
        mutated = apply_mutant(pristine, tuple(case['start']), tuple(case['end']),
                               case['replacement'], case.get('original'))
    except (SourceMismatch, ValueError) as e:
        return dict(truth='SourceMismatch', detail=str(e))
    tree.patch(path, pristine, mutated)
    try:
        if build_cmd:
            rc, out = run(build_cmd, repo, timeout)
            if rc is None:
                return dict(truth='Timeout', detail='build timed out')
            if rc != 0:
                return dict(truth='CompileError', detail=compile_error(out) or out[-400:])
            if read(path) != mutated:
                return dict(truth='Regenerated', detail=path)
        rc, out = run(test_cmd, repo, timeout)
        if read(path) != mutated:
            return dict(truth='Regenerated', detail=path)
        if rc is None:
            return dict(truth='Timeout', detail=f'suite ran past {timeout}s', tail=summary_lines(out))
        if rc != 0 and compile_error(out):
            return dict(truth='CompileError', detail=compile_error(out))
        return dict(truth='Survived' if rc == 0 else 'Killed', tail=summary_lines(out))
    finally:
        tree.restore()


def summarise(records):
    """Who the suite agreed with, per direction of disagreement."""
    kill = {'Killed', 'Timeout'}
    rows = collections.Counter()
    for r in records:
        if r['truth'] not in kill | {'Survived'}:
            rows[(r['side'], f"{r['stryker']}/{r['mutato']}", r['truth'])] += 1
            continue
        tool_status = r[r['side']]
        tool_killed = tool_status in kill or tool_status == 'RuntimeError'
        right = tool_killed == (r['truth'] in kill)
        rows[(r['side'], f"{r['stryker']}/{r['mutato']}",
              f"{r['side']} right" if right else f"{r['side']} wrong")] += 1
    print('| mutant applied | Stryker/mutato said | ground truth | n |')
    print('| --- | --- | --- | ---: |')
    for (side, said, verdict), n in sorted(rows.items()):
        print(f'| {side} | {said} | {verdict} | {n} |')


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.split('\n\n')[0])
    ap.add_argument('disagreements')
    ap.add_argument('--repo', required=True, help='a clean clone at the commit both tools ran on')
    ap.add_argument('--test-cmd', help='shell command, run in --repo; exit 0 = suite passed')
    ap.add_argument('--build-cmd', help='shell command run first; nonzero exit = CompileError')
    ap.add_argument('--log', help='JSONL results (default: <disagreements>.gt.jsonl)')
    ap.add_argument('--timeout', type=int, default=600, help='seconds per build and per test run')
    ap.add_argument('--side', default='auto', choices=['auto', 'mutato', 'stryker', 'both'])
    ap.add_argument('--limit', type=int, help='stop after N new cases')
    ap.add_argument('--summary', action='store_true', help='print the table from --log and exit')
    a = ap.parse_args(argv)

    log = a.log or os.path.splitext(a.disagreements)[0] + '.gt.jsonl'
    done = {}
    if os.path.exists(log):
        with open(log) as f:
            for line in f:
                if line.strip():
                    r = json.loads(line)
                    done[r['case']] = r
    if a.summary:
        summarise(list(done.values()))
        return 0
    if not a.test_cmd:
        ap.error('--test-cmd is required')

    repo = os.path.abspath(a.repo)
    tree = Tree(log + '.inflight')
    tree.recover()
    if dirty(repo):
        print(f'refusing to run: {repo} has uncommitted changes to tracked files:\n{dirty(repo)}\n'
              'Ground truth needs a pristine clone; commit, stash or `git checkout -- .` first.',
              file=sys.stderr)
        return 2

    def on_signal(signum, _frame):
        tree.restore()
        sys.exit(128 + signum)
    signal.signal(signal.SIGTERM, on_signal)
    signal.signal(signal.SIGINT, on_signal)

    with open(a.disagreements) as f:
        todo = [c for c in cases(json.load(f), a.side) if c['case'] not in done]
    if a.limit is not None:
        todo = todo[:a.limit]
    print(f'{len(done)} done, {len(todo)} to run', file=sys.stderr, flush=True)
    for i, c in enumerate(todo, 1):
        t0 = time.time()
        res = ground_truth(c, repo, tree, a.build_cmd, a.test_cmd, a.timeout)
        rec = dict(c, **res, secs=round(time.time() - t0, 1))
        with open(log, 'a') as f:
            f.write(json.dumps(rec) + '\n')
        done[c['case']] = rec
        print(f"[{i}/{len(todo)}] {rec['truth']:14} {c['side']:7} S={c['stryker']:10} "
              f"M={c['mutato']:10} {c['case'][:110]}", flush=True)
    summarise(list(done.values()))
    return 0


if __name__ == '__main__':
    sys.exit(main())
