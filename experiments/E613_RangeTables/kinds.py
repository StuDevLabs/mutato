import json,sys,collections,os,glob
# Split each chain's mutants into edge flips (>= -> >, <= -> <, > -> >=, < -> <=: one value at a bound)
# and the rest (relational negations, && <-> ||, == -> !=: the predicate goes wrong for many values).
def kind(m):
    d=m['description'].replace(' ','')
    if m['mutatorName']=='Comparison':
        a,b=d.split('->')
        return 'edge' if a.rstrip('=')==b.rstrip('=') else 'flip'
    return m['mutatorName']
def chains(tsv):
    return [l.rstrip('\n').split('\t') for l in open(tsv)][1:]
def tally(tsv, report, label):
    d=json.load(open(report))['files']
    for r in chains(tsv):
        path,sl,sc,el,ec=r[0],*map(int,r[1:5])
        c=collections.Counter()
        for m in d.get(path,{}).get('mutants',[]):
            s,e=m['location']['start'],m['location']['end']
            if (s['line'],s['column'])>=(sl,sc) and (e['line'],e['column'])<=(el,ec):
                c[(kind(m),m['status'])]+=1
        ek=c[('edge','Killed')]; es=c[('edge','Survived')]
        ok=sum(v for (k,s),v in c.items() if k!='edge' and s=='Killed')
        os_=sum(v for (k,s),v in c.items() if k!='edge' and s=='Survived')
        nc=sum(v for (k,s),v in c.items() if s not in('Killed','Survived'))
        print(f"{label}\t{path.split('/')[-1]}:{sl}\t{r[5]}\t{r[6]}\t{r[7]}\tedge K/S {ek}/{es}\tother K/S {ok}/{os_}\tnocov {nc}")
for a in sys.argv[1:]:
    t,tsv,rep=a.split(':')
    tally(tsv,rep,t)
