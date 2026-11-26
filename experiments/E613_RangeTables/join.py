import json,sys,glob,collections,os
# For each chain in <t>.chains.tsv, count the sweep's mutants inside its span by status.
out=[]
for f in sorted(glob.glob('*.chains.tsv')):
    t=f[:-len('.chains.tsv')]
    rows=[l.rstrip('\n').split('\t') for l in open(f)][1:]
    if not rows: continue
    report=os.path.expanduser(f'~/realworld/runs/sweep-1124/{t}-r1.json')
    if not os.path.exists(report): continue  # e.g. shouldly-e553: not a sweep target (kinds.py reads it)
    d=json.load(open(report))['files']
    for r in rows:
        path,sl,sc,el,ec=r[0],*map(int,r[1:5])
        c=collections.Counter()
        for m in d.get(path,{}).get('mutants',[]):
            s,e=m['location']['start'],m['location']['end']
            if (s['line'],s['column'])>=(sl,sc) and (e['line'],e['column'])<=(el,ec):
                c[m['status']]+=1
        print('\t'.join([t,path.split('/')[-1]+':'+str(sl),r[5],r[6],r[7],str(sum(c.values())),str(c['Killed']),str(c['Survived']),str(c['NoCoverage']),str(c.get('Timeout',0))]))
