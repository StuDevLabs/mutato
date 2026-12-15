import glob,sys
for l in sys.argv[1:]:
    t=[];k=[];runs=0
    for f in glob.glob(f'{l}.wait/*.tsv'):
        for x in open(f):
            p=x.rstrip('\n').split('\t')
            if p[0]=='S' and len(p)>=19: (t if p[3]=='t' else k).append(int(p[18]))
            elif p[0]=='B': runs+=1
    q=lambda a,p: sorted(a)[int(p*(len(a)-1))] if a else None
    print(f"{l}: runs={runs} beat n={len(t)} p50={q(t,.5)}us p95={q(t,.95)}us sum={sum(t)/1e6:.1f}s | kill n={len(k)} p50={q(k,.5)}us p95={q(k,.95)}us sum={sum(k)/1e6:.1f}s")
