import json,itertools,sys
# usage: kvs.py <labels csv> arm...  — per run: mutants Killed here but Survived in 2 control runs (mean over control pairs, excluding itself)
def load(p):
    rep=json.load(open(p)); return {int(m['id']):m['status'] for f in rep['files'].values() for m in f['mutants']}
labels=sys.argv[1].split(','); arms=sys.argv[2:]
REF=__import__('os').environ.get('REF','ctl'); ctl={l:load(f'{REF}/runs/{l}.json') for l in labels}
for a in arms:
    vals=[]
    for l in labels:
        try: d=load(f'{a}/runs/{l}.json')
        except Exception as e:
            print(f'{a:4s} {l}: cannot load the run report: {e}')
            continue
        pool=[k for k in ctl if not (a==REF and k==l)]
        xs=[]
        for c1,c2 in itertools.combinations(pool,2):
            xs.append(sum(1 for i,s in d.items() if s=='Killed' and ctl[c1].get(i)=='Survived' and ctl[c2].get(i)=='Survived'))
        if not xs:
            continue  # fewer than two reference runs to pair
        vals.append(sum(xs)/len(xs))
    if not vals:
        print(f'{a:4s} no run with two other reference runs to compare against')
        continue
    print(f'{a:4s} per-run kills of 2-control survivors: '+', '.join(f'{v:.1f}' for v in vals)+f'  mean {sum(vals)/len(vals):.2f}')
