import json,csv,collections,bisect,sys,statistics as st
l=sys.argv[1]
d=json.load(open(f'runs/{l}.an.json')); R=d['rows']
S=collections.defaultdict(list)
for r in csv.DictReader(open(f'runs/{l}.sched.csv')):
  S[int(r['pid'])].append((int(r['unix_ms']),int(r['runnable'])))
tr=[json.loads(x) for x in open(f'runs/{l}.trace.jsonl') if '"pid"' in x and '"worker"' in x]
pid={}
for j in tr:
  t=j.get('tags',{})
  if 'pid' in t and 'worker' in t: pid[t['worker']]=t['pid']
# need t0/t1: re-read run stops
runs=[]
for x in open(f'runs/{l}.trace.jsonl'):
  if 'sched_t0' in x:
    j=json.loads(x); runs.append(j['tags'])
cls={ (r['id'],r['worker'],r['seq']):r['cls'] for r in R}
out=collections.defaultdict(list)
for t in runs:
  c=cls.get((t['id'],t['worker'],t['seq']))
  p=pid.get(t['worker'])
  if not c or not p or p not in S: continue
  s=S[p]; i=bisect.bisect_left(s,(t['sched_t0'],)); j=bisect.bisect_right(s,(t['sched_t1'],99))
  best=cur=0; prev=None
  for ts,rn in s[i:j]:
    if rn==0:
      cur = cur + (ts-prev if prev is not None else 0)
      best=max(best,cur)
    else: cur=0
    prev=ts
  out[c].append(best)
for c,v in out.items():
  v.sort(); n=len(v)
  print(l,c,n,'longest all-asleep stretch ms: p50',v[n//2],'p90',v[9*n//10],'p99',v[min(n-1,99*n//100)],'max',v[-1], ' n>=1000:',sum(x>=1000 for x in v))
