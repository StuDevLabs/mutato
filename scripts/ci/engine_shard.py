#!/usr/bin/env python3
"""Splits tests/Engine.Tests across CI runners by how long each test class takes.

  engine_shard.py filter SHARD SHARDS     print the --treenode-filter for one shard (1-based)
  engine_shard.py times SIDECAR...        rewrite engine-times.txt from TUnit report sidecars

Times come from engine-times.txt, seconds per class. It only steers the balance: a class it doesn't list gets the
median, and a class it lists that no longer exists is ignored. The last shard takes every class NOT dealt to another
one rather than a list of its own, so a class this script misses still runs there.

To refresh the times, download the tunit-sidecars-engine* artifacts of a few green runs (kept for a day) with
`gh run download`, and pass all their .tunit-report.json files to `times`.
"""
import collections, json, pathlib, re, statistics, sys

HERE = pathlib.Path(__file__).resolve().parent
SUITE = HERE.parent.parent / 'tests' / 'Engine.Tests'
TIMES = HERE / 'engine-times.txt'

CLASS = re.compile(r'^(?:(?:public|internal|sealed|static|abstract|partial) )*class (\w*Tests)\b', re.M)
# A bare [NotInParallel] class has the runner to itself, so each of its seconds costs all three of the lanes a
# 4-vCPU runner has (EnginePipelineLimit).
ALONE = re.compile(r'^\[NotInParallel\]', re.M)
LANES = 3


def classes(suite):
    """Every test class in the suite, and those that run alone."""
    every, alone = set(), set()
    for path in suite.glob('*.cs'):
        text = path.read_text(encoding='utf-8')
        found = CLASS.findall(text)
        every.update(found)
        if ALONE.search(text):
            alone.update(found)
    return every, alone


def read_times(path):
    rows = (line.split() for line in path.read_text().splitlines() if line and not line.startswith('#'))
    return {name: float(seconds) for name, seconds in rows}


def deal(every, alone, times, shards):
    """Longest class first, each to the shard with the least work so far."""
    known = [times[c] for c in every if c in times]
    default = statistics.median(known) if known else 1.0
    cost = {c: times.get(c, default) * (LANES if c in alone else 1) for c in every}
    dealt, load = [[] for _ in range(shards)], [0.0] * shards
    for c in sorted(every, key=lambda c: (-cost[c], c)):
        i = load.index(min(load))
        dealt[i].append(c)
        load[i] += cost[c]
    return dealt, load


def tree_filter(dealt, shard):
    if len(dealt) == 1:
        return '/*/*/*/*'
    if shard < len(dealt):
        return '/*/*/' + '|'.join(f'({c})' for c in sorted(dealt[shard - 1])) + '/*'
    others = sorted(c for d in dealt[:-1] for c in d)
    return '/*/*/' + '&'.join(f'(!{c})' for c in others) + '/*'


def class_times(sidecars):
    """Seconds per class: the mean over the runs that have it."""
    per_run = collections.defaultdict(collections.Counter)
    for path in sidecars:
        report = json.loads(pathlib.Path(path).read_text(encoding='utf-8'))
        for group in report['groups']:
            for test in group['tests']:
                per_run[test['className'].split('.')[-1]][path] += test['durationMs'] / 1000
    return {c: statistics.mean(runs.values()) for c, runs in per_run.items()}


def main(args):
    if len(args) == 3 and args[0] == 'filter':
        shard, shards = int(args[1]), int(args[2])
        if not 1 <= shard <= shards:
            sys.exit(f'no shard {shard} of {shards}')
        every, alone = classes(SUITE)
        dealt, load = deal(every, alone, read_times(TIMES), shards)
        print(f'shard {shard}/{shards}: {len(dealt[shard - 1])} classes, loads {[round(x) for x in load]}',
              file=sys.stderr)
        print(tree_filter(dealt, shard))
    elif len(args) > 1 and args[0] == 'times':
        rows = sorted(class_times(args[1:]).items(), key=lambda r: (-r[1], r[0]))
        TIMES.write_text('# Seconds per Engine.Tests class on CI, written by engine_shard.py times.\n'
                         + ''.join(f'{c} {s:.1f}\n' for c, s in rows))
    else:
        sys.exit(__doc__)


if __name__ == '__main__':
    main(sys.argv[1:])
