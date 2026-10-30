# Pool the new set's per-symbol rows by call family across targets (E45 composition reading).
#   python3 experiments/E45_CallRemoval/families.py experiments/E45_CallRemoval/results h2m lunr shouldly otel-api cake
import re,sys,collections
fam = {
 'fluent (returns its receiver)': {'Append','AppendLine','AppendFormat','AppendJoin','AppendQuoted','PrependQuoted','SetStatus','SetTag','AddEvent','AddException','AddLink','SetEndTime','AppendTraceState','Singleton','IsDependeeOf','IsDependentOn','AddClause','AddField','AddTerm','RegisterFunction','Augment','Clear'},
 'bool / count result (Add, Remove, TryAdd, TrySet*)': {'Add','Remove','TryAdd','TrySetException','TrySetCanceled','TrySetResult','Increment'},
 'reader / cursor / stack positioning': {'Read','AdvanceTo','AdvanceToToken','Pop','Consume','Expect','Visit','Accept','Load'},
}
def family(s):
    for k,v in fam.items():
        if s in v: return k
    return 'other'
tot=collections.defaultdict(lambda:[0,0,0])
for t in sys.argv[2:]:
    txt=open(f'{sys.argv[1]}/{t}.txt').read()
    sec=txt.split('-- new, by symbol --')[1].split('-- new, top files')[0]
    for line in sec.strip().splitlines():
        m=re.match(r'\s*remove (\w+)\(\)\s+(\d+)\s+(\d+)\s+(\d+)',line)
        if m:
            f=family(m.group(1)); a=tot[f]
            for i in range(3): a[i]+=int(m.group(i+2))
for k,(n,c,s) in tot.items():
    print(f'{k:55} total {n:4} covered {c:4} survived {s:3} {100*s/max(c,1):5.1f}%')
