"""Markdig before/after: totals, the two tables' mutants, and every other file's counts compared.
Usage: python3 markdig_diff.py <before.json> <after.json>"""
import json, sys, collections

TABLES = ((703, 16), (1070, 29))  # CharHelper.cs: IsRightToLeft's chain start .. IsLeftToRight's chain end


def load(path):
    return {k.split('/markdig/', 1)[1]: v['mutants'] for k, v in json.load(open(path))['files'].items()}


def in_tables(rel, m):
    s, e = m['location']['start'], m['location']['end']
    return rel.endswith('Helpers/CharHelper.cs') and TABLES[0] <= (s['line'], s['column']) \
        and (e['line'], e['column']) <= TABLES[1]


def tally(files):
    out, tables = collections.Counter(), collections.Counter()
    for rel, ms in files.items():
        for m in ms:
            if in_tables(rel, m):
                tables[(m['mutatorName'], m['status'], m['description'] if m['mutatorName'] == 'DataTable' else '')] += 1
            else:
                out[(rel, m['status'])] += 1
    return out, tables


for label, path in (('before', sys.argv[1]), ('after', sys.argv[2])):
    f = load(path)
    tot = collections.Counter(m['status'] for ms in f.values() for m in ms)
    print(f"{label}: {sum(tot.values())} mutants, {dict(sorted(tot.items()))}")
(a, at), (b, bt) = tally(load(sys.argv[1])), tally(load(sys.argv[2]))
for label, t in (('before', at), ('after', bt)):
    print(f"\n{label}, inside the two tables: {sum(t.values())} mutants")
    for k, v in sorted(t.items()):
        print(f"  {v:5}  {k[0]:11} {k[1]:10} {k[2]}")
print()
for st in ('Killed', 'Survived', 'NoCoverage', 'Timeout'):
    print(f"outside the tables, {st}: before {sum(v for (_, s), v in a.items() if s == st)}, "
          f"after {sum(v for (_, s), v in b.items() if s == st)}")
diff = sorted((f, s, a[(f, s)], b[(f, s)]) for (f, s) in set(a) | set(b) if a[(f, s)] != b[(f, s)])
print(f"files whose counts differ outside the tables: {len(diff)}")
for d in diff:
    print("  ", *d)
