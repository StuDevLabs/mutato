# nodatime_diff.py SWEEP_REPORT SWEEP_ROOT AFTER_CATALOG AFTER_ROOT
#   SWEEP_REPORT  the sweep's report with verdicts (~/realworld/runs/sweep-1201/nodatime-r1.json)
#   SWEEP_ROOT    the clone that report's paths start with (~/realworld/clones/sweep-1201/NodaTime)
#   AFTER_CATALOG the after build's catalog (run-nodatime.sh's noda-after-mutants.json)
#   AFTER_ROOT    the clone run-nodatime.sh ran in; its source is read to show each line
# Prints the sweep verdict of every mutant that left the set. Mutants are matched by file, span, operator and
# replacement (BlockRemoval's replacement is spelled differently in the two files, so it is left out); where only
# part of a match group with mixed verdicts left, the verdict that left is reported as "ambiguous".
import json,collections,os,sys
A,B=(os.path.join(os.path.abspath(os.path.expanduser(p)),'') for p in (sys.argv[2],sys.argv[4]))
def key(f,sl,sc,el,ec,cat,rep): return (f,sl,sc,el,ec,cat,None if cat=='BlockRemoval' else rep)
a={}
for f,fd in json.load(open(os.path.expanduser(sys.argv[1])))['files'].items():
    for m in fd['mutants']:
        l=m['location']['start']; e=m['location']['end']
        a.setdefault(key(f.replace(A,''),l['line'],l['column'],e['line'],e['column'],m['mutatorName'],m.get('replacement')),[]).append(m)
b=collections.Counter()
for m in json.load(open(os.path.expanduser(sys.argv[3]))):
    b[key(m['File'].replace(B,''),m['StartLine'],m['StartColumn'],m['EndLine'],m['EndColumn'],m['Category'],m['Replacement'])]+=1
print('before',sum(len(v) for v in a.values()),'after',sum(b.values()))
gone=collections.Counter(); where=collections.Counter(); notdebug=[]
for k,v in a.items():
    n=len(v)-b.get(k,0)
    if n<=0: continue
    lines=open(B+k[0]).read().split('\n'); ctx=' '.join(lines[max(0,k[1]-3):k[1]])
    where['DebugCheck' in ctx]+=n
    # The whole group left: each mutant's own verdict and reason are known. Part of it left: only a
    # verdict the whole group shares is known, and no reason can be tied to the mutants that left.
    whole=n==len(v)
    shared=v[0]['status'] if len({m['status'] for m in v})==1 else None
    for m in (v if whole else v[:n]):
        s=m['status'] if whole else shared or 'ambiguous'
        gone[s]+=1
        if s!='Survived':
            print(f'  {s.upper()} gone:',k[0],k[1],k[5],'|',lines[k[1]-1].strip()[:90],'|',m.get('statusReason','')[:90] if whole else 'reason unverified: part of its match group remains')
    if 'DebugCheck' not in ctx: notdebug.append((k,lines[k[1]-1].strip()))
print('gone by sweep verdict:',dict(gone)); print('on a DebugCheck* line:',dict(where))
for k,l in notdebug[:30]: print('  other:',k[:6],l[:100])
new=sum(max(0,n-len(a.get(k,[]))) for k,n in b.items()); print('new:',new)
