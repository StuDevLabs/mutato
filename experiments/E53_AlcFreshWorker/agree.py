import json,sys,collections
# agree.py <baseline.tsv...> -- <arm.jsonl...>
args=sys.argv[1:]; k=args.index('--'); base={}; 
for f in args[:k]:
  for l in open(f):
    i,s,r=l.rstrip('\n').split('\t',2); base[int(i)]=(s,r)
recs={}
for f in args[k+1:]:
  for l in open(f):
    d=json.loads(l)
    if d['kind']=='cold': recs[d['id']]=d
m={'Killed':'killed','Survived':'survived','Timeout':'timeout'}
c=collections.Counter(); dis=[]
for i,(s,r) in base.items():
  if i not in recs: c['missing']+=1; continue
  v=recs[i]['verdict']; b=m.get(s,s.lower())
  bk='killed' if b in('killed','timeout') else b; vk='killed' if v in('killed','timeout') else v
  c[(b,v)]+=1
  if bk!=vk: dis.append((i,s,v,r[:110],(recs[i].get('detail') or recs[i].get('error') or '')[:160]))
print(dict(c)); print('compared',len(base)-c['missing'],'disagree',len(dis))
for x in dis[:40]: print(*x,sep=' | ')
