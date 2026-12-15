import json,sys,collections,re
# Survival of covered Comparison mutants in run B, split: pattern bound, binary boundary shift
# (< <-> <=, > <-> >=), binary negation; and numeric (no [kind]) vs wide ([kind]).
BOUND={('<','<='),('<=','<'),('>','>='),('>=','>')}
tot=collections.Counter()
for d in sys.argv[1:]:
    r=json.load(open(d+'/B.report.json'))
    c=collections.Counter()
    for f in r['files'].values():
        for m in f['mutants']:
            if m['mutatorName']!='Comparison' or m['status'] not in('Killed','Survived','Timeout'): continue
            sym=m['description']
            if sym.startswith('is '): k='pattern bound'
            else:
                mm=re.match(r'(\S+)\s+->\s+(\S+)(?:\s+\[(.*)\])?',sym)
                a,b,kind=mm.groups()
                k=('wide ' if kind else 'numeric ')+('boundary' if (a,b) in BOUND else 'negation')
            c[(k,m['status']=='Survived')]+=1; tot[(k,m['status']=='Survived')]+=1
    print('==',d.rstrip('/').split('/')[-1])
    for k in sorted({k for k,_ in c}):
        s=c[(k,True)];n=s+c[(k,False)]; print(f'   {k:20} {s:4}/{n:<4} {100*s/n:5.1f}%')
print('== pooled')
for k in sorted({k for k,_ in tot}):
    s=tot[(k,True)];n=s+tot[(k,False)]; print(f'   {k:20} {s:4}/{n:<4} {100*s/n:5.1f}%')
