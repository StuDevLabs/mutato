#!/usr/bin/env python3
"""usage: cost.py <label>... — per run: wall/CPU, build wrapper ms, coverage pass wall/CPU, lane-ms per mutant.
       cost.py --saved <screen label> <plain label>... — lane-ms the plain runs spent on mutants the screen calls never infected."""
import json, os, re, sys, glob, collections
R = os.path.expanduser('~/.cache/infection-screen-spike/runs')

def timefile(label):
    t = open(f'{R}/{label}.time').read()
    wall = re.search(r'Elapsed \(wall clock\) time \(h:mm:ss or m:ss\): (\S+)', t).group(1).split(':')
    wall = sum(float(x) * 60 ** i for i, x in enumerate(reversed(wall)))
    cpu = float(re.search(r'User time \(seconds\): (\S+)', t).group(1)) + float(re.search(r'System time \(seconds\): (\S+)', t).group(1))
    return wall, cpu

def trace(label):
    starts, out, per = {}, collections.Counter(), collections.Counter()
    for l in open(f'{R}/{label}.trace.jsonl'):
        d = json.loads(l)
        if d['ev'] == 'start':
            starts[d['span']] = d
            if d['name'] == 'mutato.phase':
                pass
        elif d['ev'] == 'stop':
            s = starts.get(d['span'])
            if not s:
                continue
            if s['name'] == 'mutato.phase':
                out['phase.' + s['tags']['phase']] += d['dur_ms']
            elif s['name'] == 'mutato.build.wrapper' and d['tags'].get('instrumented'):
                for k in ('rewrite_ms', 'backstop_ms', 'real_compile_ms'):
                    out['wrapper.' + k] += d['tags'].get(k, 0)
                out['wrapper.total_ms'] += d['dur_ms']
            elif s['name'] in ('mutato.warm.mutant', 'mutato.cold.mutant'):
                per[s['tags']['id']] += d['dur_ms']
        elif d['ev'] == 'point' and d['name'] == 'run.config':
            out['coverage_cpu_ms'] += d['tags'].get('coverage_cpu_ms', 0)
            out['suite_wall_ms'] += d['tags'].get('suite_wall_ms', 0)
    return out, per

def infection(label):
    inf = {}
    for p in glob.glob(f'{R}/{label}.dump/*.infect'):
        for l in open(p):
            sp = l.rstrip('\n').split('\t')
            inf[int(sp[0])] = [t for t in sp[1:] if t]
    return inf

args = sys.argv[1:]
if args and args[0] == '--saved':
    inf = infection(args[1])
    never = {i for i, t in inf.items() if not t}
    def sites(label):
        d = json.load(open(f'{R}/{label}.json'))
        return {int(m['id']): ('/'.join(path.split('/')[-3:]), m['location']['start']['line'], m['location']['start']['column'], m['replacement'])
                for path, f in d['files'].items() for m in f['mutants']}
    mine = sites(args[1])
    neverSites = {mine[i] for i in never if i in mine}
    for plain in args[2:]:
        _, per = trace(plain)
        theirs = sites(plain)
        per = collections.Counter({(i if theirs.get(int(i)) not in neverSites else ('never', i)): v for i, v in per.items()})
        never_keys = {k for k in per if isinstance(k, tuple)}
        tot = sum(per.values())
        saved = sum(v for i, v in per.items() if i in never_keys)
        wall, cpu = timefile(plain)
        print(f'{plain:<22} lane-s {tot/1000:8.1f}  never-infected {len(never):4d} mutants  their lane-s {saved/1000:7.1f} ({100*saved/max(tot,1):.1f}%)  run wall {wall:6.1f}s cpu {cpu:7.1f}s')
else:
    for label in args:
        wall, cpu = timefile(label)
        out, per = trace(label)
        print(f'{label:<22} wall {wall:6.1f}s cpu {cpu:7.1f}s  cov.first {out["phase.coverage.first"]/1000:6.1f}s  cov-cpu {out["coverage_cpu_ms"]/1000:6.1f}s  '
              f'suite-wall {out["suite_wall_ms"]/1000:6.1f}s  build {out["phase.build"]/1000:5.1f}s (rewrite {out["wrapper.rewrite_ms"]/1000:.1f} backstop {out["wrapper.backstop_ms"]/1000:.1f} csc {out["wrapper.real_compile_ms"]/1000:.1f})  lane-s {sum(per.values())/1000:7.1f}')
