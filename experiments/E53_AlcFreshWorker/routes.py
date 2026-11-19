import json,sys,collections
d=json.load(open(sys.argv[1]))
c=collections.Counter(); st=collections.Counter()
rows=[]
for f,v in d['files'].items():
  for m in v['mutants']:
    r=m.get('statusReason') or ''
    route=r.split(':')[0]
    c[route[:70]]+=1
    rows.append((int(m['id']),m['status'],route,r))
for k,v in c.most_common(25): print(v,k)
if len(sys.argv)>2:
  sel=sys.argv[2]
  with open(sys.argv[3],'w') as o:
    for i,s,route,r in sorted(rows):
      if sel in route: o.write(f"{i}\t{s}\t{r[:200]}\n")
