#!/usr/bin/env python3
"""Print the benchmark's results and write the site's data file from bench.sh's runs.

    python3 -I mkdata.py [--out web/src/data/benchmarks.json] [--date YYYY-MM-DD]

Reads every pass under $BENCH_DIR/runs/rep*/ (default ~/realworld/stryker-bench). A step's published wall
and CPU time is the median over the passes where it finished; mutant counts and scores come from the
first pass that has a report. Projects Stryker.NET can't run carry the reason in FAILURES, in the words
the site prints.
"""
import argparse, collections, glob, json, os, re, statistics, subprocess

HERE = os.path.dirname(os.path.abspath(__file__))
B = os.environ.get('BENCH_DIR', os.path.expanduser('~/realworld/stryker-bench'))

# (name on the site, test framework)
META = {
    'guardclauses': ('GuardClauses', 'xUnit v2'), 'stateless': ('Stateless', 'xUnit v2'),
    'morelinq': ('MoreLINQ', 'NUnit'), 'fluentvalidation': ('FluentValidation', 'xUnit v2'),
    'polly': ('Polly', 'xUnit v3'), 'mapster': ('Mapster', 'MSTest'), 'scriban': ('Scriban', 'NUnit'),
    'handlebars': ('Handlebars.Net', 'xUnit v2'), 'yamldotnet': ('YamlDotNet', 'xUnit v2'),
    'markdig': ('Markdig', 'NUnit'), 'humanizer': ('Humanizer', 'xUnit v3'),
}
FAILURES = {
    'guardclauses': 'its initial test run stops: some theory names contain DateTime.Now, so the tests it '
                    'discovers never match the tests that run',
    'fluentvalidation': 'a source generator’s output no longer compiles once mutated, and it stops',
    'markdig': 'we stopped it after 1 h 49 m, about halfway through its 20,733 mutants; Mutato’s first run '
               'takes {mutato1}',
    'humanizer': 'its MTP runner spent 1 h 32 m capturing coverage one test at a time, for 61,580 tests, and our '
                 'longer try was about 40% through its 14,579 mutants after 5 h 20 m, so we stopped it. Mutato '
                 'doesn’t get a bar either: one test asserts a parse takes under 500 ms, and it fails in Mutato’s '
                 'baseline run (about 700 ms), which stops the run',
}
# Why a charted project has fewer timed runs than there were passes, in the words the site prints.
RUN_NOTES = {}
# Run, and kept in the printout and the write-up, but left off the site.
OFF_SITE = {'handlebars', 'stateless'}
# Where Mutato didn't run a project's suite as it stands, in the words the site prints.
MUTATO_NOTES = {
    'scriban': 'On Scriban, both tools skipped TestAot, one test that reaches no mutant: it runs dotnet publish '
               'on an AOT app, and parallel test runs race on its build folders.',
}
STEPS = (('stryker', 'stryker', 'stryker-out/reports/mutation-report.json'),
         ('mutato1', 'mutato-r1', 'mutato-r1.json'), ('mutato2', 'mutato-r2', 'mutato-r2.json'))


def timing(path):
    """Wall, CPU and exit code from a /usr/bin/time -v file that bench.sh appended exit=<rc> to. None for a
    step that never ran to a timing: one stopped by hand (no figures) or a skip marker (0:00.00)."""
    if not os.path.exists(path):
        return None
    t = open(path).read()
    g = lambda rx: (m := re.search(rx, t)) and m.group(1)
    elapsed = g(r'Elapsed .*?: (\S+)')
    if not elapsed:
        return None
    wall = sum(float(v) * 60 ** i for i, v in enumerate(reversed(elapsed.split(':'))))
    if wall == 0:
        return None
    cpu = float(g(r'User time \(seconds\): (\S+)')) + float(g(r'System time \(seconds\): (\S+)'))
    return dict(wall=wall, cpu=cpu, exit=g(r'^exit=(\d+)$') or g(r'exit=(\d+)'))


def counts(path):
    """Mutant status counts and score (killed / (killed + survived + no coverage)) from a Stryker-schema report."""
    if not os.path.exists(path):
        return None
    c = collections.Counter(m['status'] for f in json.load(open(path))['files'].values() for m in f['mutants'])
    killed, survived, nocov = c['Killed'] + c['Timeout'], c['Survived'], c['NoCoverage']
    total = killed + survived + nocov
    return dict(tested=killed + survived, score=round(100 * killed / total, 1) if total else None, statuses=dict(c))


def words(s):
    """A duration the way the site's prose writes it: 4 m 33 s."""
    m, sec = divmod(round(s), 60)
    return f'{m} m {sec:02d} s' if m else f'{sec} s'


def clock(s):
    return f'{s:.0f}s' if s < 90 else f'{s / 60:.1f}m' if s < 5400 else f'{s / 3600:.1f}h'


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--out')
    ap.add_argument('--date')
    a = ap.parse_args()
    reps = sorted(glob.glob(f'{B}/runs/rep*'))
    projects = []
    for line in open(f'{HERE}/projects.tsv'):
        if not line.strip() or line.startswith('#'):
            continue
        key, url, sha, lib, tests, *_ = line.rstrip('\n').split('\t')
        name, fw = META[key]
        p = dict(key=key, name=name, url=url, commit=sha, testFramework=fw)
        row = [f'{key:17}']
        for field, label, report in STEPS:
            runs = [r for r in (timing(f'{d}/{key}-{label}.time') for d in reps) if r]
            # mutato exits 2 when survivors exist: that's a finished run.
            done = [r for r in runs if r['exit'] in ('0', '2')]
            c = next((x for x in (counts(f'{d}/{key}-{report}') for d in reps) if x), None)
            if not runs:
                row.append(f'{field} —')
                continue
            ok = bool(done) and c is not None
            use = done or runs
            p[field] = dict(ok=ok, wallSeconds=round(statistics.median(r['wall'] for r in use), 1),
                            wallRuns=[round(r['wall'], 1) for r in use],
                            cpuSeconds=round(statistics.median(r['cpu'] for r in use), 1),
                            mutantsTested=c and c['tested'], score=c and c['score'])
            runs_txt = '/'.join(clock(r['wall']) for r in runs)
            row.append(f'{field} {runs_txt}{"" if ok else " (failed)"}'
                       + (f' [{c["tested"]} tested, {c["score"]}%]' if c else ''))
        s, m1, m2 = (p.get(f) for f, *_ in STEPS)
        if s and s['ok'] and m1 and m2:
            row.append(f'→ {s["wallSeconds"] / m1["wallSeconds"]:.1f}x / {s["wallSeconds"] / m2["wallSeconds"]:.1f}x')
        if key in RUN_NOTES:
            p['runNote'] = RUN_NOTES[key]
        if key in MUTATO_NOTES:
            p['mutatoNote'] = MUTATO_NOTES[key]
        if key in FAILURES and not (s or {}).get('ok'):
            why = FAILURES[key]
            if '{mutato1}' in why and not (m1 and m1['ok']):
                why = why[:why.index('; Mutato’s first run')]  # no finished Mutato run to quote
            p['strykerFailure'] = why.format(mutato1=m1 and words(m1['wallSeconds']))
        print('  '.join(row) + ('  (off the site)' if key in OFF_SITE else ''))
        if key not in OFF_SITE:
            projects.append(p)
    if a.out:
        json.dump(dict(date=a.date, passes=len(reps), projects=projects), open(a.out, 'w'), indent=2, ensure_ascii=False)
        open(a.out, 'a').write('\n')
        print(f'wrote {a.out}: {len(projects)} projects, {len(reps)} pass(es)')


if __name__ == '__main__':
    main()
