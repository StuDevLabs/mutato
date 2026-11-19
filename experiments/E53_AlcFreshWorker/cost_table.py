import json,sys,statistics as st,glob,os
S=os.path.expanduser('~/.cache/t3/alc-fresh-worker-spike/cost')
def recs(f,kind):
    return [json.loads(l) for l in open(f) if f'"kind":"{kind}"' in l]
rows=[]
for label in sys.argv[1:]:
    p=f'{S}/{label}-proc'; a=f'{S}/{label}-alc'
    if not os.path.exists(p+'.time') or not os.path.exists(a+'.jsonl'): continue
    times=[list(map(float,l.split())) for l in open(p+'.time') if l[0].isdigit()]
    pu=recs(p+'.jsonl','unload'); pc=recs(p+'.jsonl','cost')
    pwall=[t[0]*1000-u['ms'] for t,u in zip(times,pu)]
    pcpu=[(t[1]+t[2])*1000-u['cpuMs'] for t,u in zip(times,pu)]
    pin=[c['createMs']+c['firstMs'] for c in pc]
    ps=recs(p+'.jsonl','start')
    pwall=[s['sinceProcessStartMs']+c['createMs']+c['firstMs'] for s,c in zip(ps,pc)]
    pcpu=[s['cpuMs']+c['createCpu']+c['firstCpu'] for s,c in zip(ps,pc)]
    pexit=[t[0]*1000-w for t,w in zip(times,pwall)]
    ac=recs(a+'.jsonl','cost')[1:]; au=recs(a+'.jsonl','unload')[1:]
    awall=[c['createMs']+c['firstMs'] for c,u in zip(ac,au)]
    acpu=[c['createCpu']+c['firstCpu'] for c,u in zip(ac,au)]
    aunl=[u['ms'] for u in au]
    steady=[c['steadyMs'] for c in ac]; steadyc=[c['steadyCpu'] for c in ac]
    unl=sum(u['unloaded'] for u in au); fails=[c['failed'] for c in recs(a+'.jsonl','cost')]
    rss=[u['rssMb'] for u in recs(a+'.jsonl','unload')]
    m=st.median
    rows.append(dict(label=label,n=(len(pwall),len(awall)),proc_wall=m(pwall),proc_cpu=m(pcpu),proc_inharness=m(pin),proc_exit=m(pexit),unload_ms=m(aunl),
        alc_wall=m(awall),alc_cpu=m(acpu),steady_wall=m(steady),steady_cpu=m(steadyc),
        wall_saving=1-m(awall)/m(pwall),cpu_saving=1-m(acpu)/m(pcpu),unloaded=f'{unl}/{len(au)}',
        alc_fails=fails,rss=f'{rss[0]:.0f}->{rss[-1]:.0f}',
        jit_methods=[c['jit']['create']['methods']+c['jit']['first']['methods'] for c in ac][:3]))
for r in rows:
    print(f"{r['label']:10} n={r['n']} proc {r['proc_wall']:6.0f}ms/{r['proc_cpu']:6.0f}cpu (exit+{r['proc_exit']:5.0f})  alc {r['alc_wall']:6.0f}ms/{r['alc_cpu']:6.0f}cpu  steady {r['steady_wall']:5.0f}/{r['steady_cpu']:5.0f}  saving wall {r['wall_saving']:+.0%} cpu {r['cpu_saving']:+.0%}  unload {r['unload_ms']:.0f}ms {r['unloaded']} rss {r['rss']} fails {r['alc_fails']} jit {r['jit_methods']}")
json.dump(rows,open(f'{S}/table.json','w'),indent=1)
