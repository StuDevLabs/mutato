# semver_diff.py BEFORE.json AFTER.json -- status counts and score, and the verdicts of the mutants that left the set.
# Mutants are matched by file, span, operator and replacement (ids are per-run). Where only part of a match group
# with mixed verdicts left, which verdict left can't be told: it is counted as "ambiguous".
import json,sys,collections
def load(p):
    d=json.load(open(p)); out={}
    for f,fd in d['files'].items():
        rel=f.split('/semver/')[-1]
        for m in fd['mutants']:
            l=m['location']['start']; e=m['location']['end']
            k=(rel,l['line'],l['column'],e['line'],e['column'],m['mutatorName'],m.get('replacement'))
            out.setdefault(k,[]).append(m['status'])
    return out
def summary(name,d):
    c=collections.Counter(s for v in d.values() for s in v)
    k=c['Killed']+c['Timeout']; s=c['Survived']
    print(f"{name}: total {sum(c.values())} {dict(c)} score(K+T)/(K+T+S) {100*k/(k+s):.1f}%")
a=load(sys.argv[1]); b=load(sys.argv[2])
summary('before',a); summary('after',b)
gone=collections.Counter(); gonefiles=collections.Counter()
for k,v in a.items():
    n=len(v)-len(b.get(k,[]))
    if n<=0: continue
    # The whole group left: each mutant's own verdict is known. Part of it left: only a shared one is.
    for s in v if n==len(v) else [v[0] if len(set(v))==1 else 'ambiguous']*n:
        gone[s]+=1; gonefiles[(k[0],s)]+=1
print("gone:",dict(gone))
for (f,s),n in sorted(gonefiles.items()): print(f"  {f} {s} {n}")
new=sum(max(0,len(v)-len(a.get(k,[]))) for k,v in b.items()); print("new:",new)
