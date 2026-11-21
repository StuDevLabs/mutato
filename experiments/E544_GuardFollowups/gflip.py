import json,sys,collections
# usage: gflip.py run.json... : for mutants guard-killed in any run, tally statuses across runs
runs={}
for p in sys.argv[1:]:
    rep=json.load(open(p)); d={}
    for f in rep['files'].values():
        for m in f['mutants']: d[int(m['id'])]=(m['status'],'MutationTimeoutException' in (m.get('statusReason') or ''), 'hard-killed' in (m.get('statusReason') or ''))
    runs[p]=d
g=collections.Counter(); ids=set()
for d in runs.values():
    for i,(s,gk,hk) in d.items():
        if gk: ids.add(i)
flip=[]
for i in ids:
    sts=[(d[i][0], 'G' if d[i][1] else ('H' if d[i][2] else '')) for d in runs.values() if i in d]
    if any(s=='Survived' for s,_ in sts): flip.append((i,sts))
    g[sum(1 for s,k in sts if k=='G')]+=1
print('mutants guard-killed in >=1 run:',len(ids),' runs:',len(runs),' histogram of #runs guard-killed:',sorted(g.items()))
print('of those, survived in some run:',len(flip))
for i,s in flip[:20]: print(' ',i,s)
