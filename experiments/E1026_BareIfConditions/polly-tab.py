import json, sys, collections, re
# usage: polly-tab.py <report.json>... ; ForcedConditional by symbol, plus the rest
c = collections.defaultdict(collections.Counter)
for p in sys.argv[1:]:
    r = json.load(open(p))
    for fn, f in r['files'].items():
        for m in f['mutants']:
            d = m.get('description') or m.get('mutatorName')
            key = d if d.startswith('force ') else 'shipped'
            c[key][m['status']] += 1
for k in sorted(c):
    v = c[k]; cov = v['Killed'] + v['Survived'] + v['Timeout']
    print(f"{k:<34} killed {v['Killed']:4} survived {v['Survived']:3} timeout {v['Timeout']:2} nocov {v['NoCoverage']:2}  surv/cov {v['Survived']}/{cov}")
