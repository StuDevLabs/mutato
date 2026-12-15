#!/usr/bin/env python3
"""Join each held kill's scoring read with its worker's wait samples and its alone verdict.
usage: analyze.py <label> [--win ms] [--json]   (runs in ~/.cache/wait-cause-spike/runs)"""
import json, sys, os, glob, collections, datetime as dt
R = os.path.expanduser('~/.cache/wait-cause-spike/runs')

def ts(s): return dt.datetime.fromisoformat(s.replace('Z', '+00:00')).timestamp()

def load_trace(label):
    t0 = None; starts = {}; reads = []
    for l in open(f'{R}/{label}.trace.jsonl'):
        e = json.loads(l)
        if e['ev'] == 'trace': t0 = ts(e['t']); continue
        if e.get('name') == 'mutato.warm.mutant' and e['ev'] == 'start': starts[e['span']] = e['ms']
        if e['ev'] == 'stop' and 'sweep' in e.get('tags', {}) and e['span'] in starts:
            tg = dict(e['tags']); tg['t_start'] = t0 + starts[e['span']] / 1000; tg['t_stop'] = t0 + (starts[e['span']] + e['dur_ms']) / 1000
            reads.append(tg)
    return reads

def load_wait(label):
    runs = []  # dicts: pid, mutant, seq, utc, samples, end
    for f in glob.glob(f'{R}/{label}.wait/wait-*.tsv'):
        pid = int(f.rsplit('-', 1)[1].split('.')[0]); cur = {}
        for l in open(f):
            p = l.rstrip('\n').split('\t')
            if p[0] == 'B':
                r = dict(pid=pid, mutant=int(p[1]), seq=int(p[2]), utc=ts(p[3]), samples=[], end=None)
                cur[r['seq']] = r; runs.append(r)
            elif p[0] == 'S' and int(p[2]) in cur:
                k = ['kind', 'ms', 'cpu', 'runq', 'threads', 'ran', 'ticks', 'calls', 'parks', 'ends', 'resumes', 'since', 'running', 'reached', 'fired', 'cost']
                v = [p[3]] + [int(x) for x in p[4:]]
                cur[int(p[2])]['samples'].append(dict(zip(k, v)))
            elif p[0] == 'T' and int(p[2]) in cur:
                cur[int(p[2])].setdefault('threads', []).append(dict(kind=p[3], tid=int(p[4]), comm=p[5], state=p[6], nr=int(p[7]), op=int(p[8]), tmo=int(p[9])))
            elif p[0] == 'M' and int(p[2]) in cur:
                if p[4] == 'error': cur[int(p[2])].setdefault('timer_err', p[5]); continue
                cur[int(p[2])].setdefault('timers', []).append(dict(kind=p[3], due=int(p[4]), period=int(p[5]), cb=p[6], state=p[7], by=p[8], ours=int(p[9])))
            elif p[0] == 'E' and int(p[2]) in cur:
                cur[int(p[2])]['end'] = [int(x) for x in p[3:]]
    return runs

def window(run, win):
    s = run['samples']
    if not s: return None
    # the kill moment: the first overstay sample, else the first cancel, else the last sample
    k = next((i for i, x in enumerate(s) if x['kind'] == 'o'), None)
    if k is None: k = next((i for i, x in enumerate(s) if x['kind'] == 'c'), None)
    if k is None: k = len(s) - 1
    end = s[k]; t1 = end['ms']
    base = None
    for x in s[:k]:
        if x['ms'] <= t1 - win: base = x
    if base is None: base = s[0] if k > 0 else None
    if base is None or end['ms'] - base['ms'] < 100: return dict(kill_ms=t1, kind=end['kind'], span=0, parked=end['parks'] - end['ends'], reached=end['reached'], since=end['since'], nsamp=k + 1)
    d = end['ms'] - base['ms']
    return dict(kill_ms=t1, kind=end['kind'], span=d, nsamp=k + 1,
                cpu=(end['cpu'] - base['cpu']) / d / 1e6, runq=(end['runq'] - base['runq']) / d / 1e6,
                ticks=end['ticks'] - base['ticks'], calls=end['calls'] - base['calls'],
                resumes=end['resumes'] - base['resumes'], parks=end['parks'] - base['parks'],
                parked=end['parks'] - end['ends'], since=end['since'], reached=end['reached'],
                ran=min(x['ran'] for x in s[max(0, k - 3):k + 1]), threads=end['threads'], running=end['running'])

INFRA = {'.NET_SynchManag', '.NET_EventPipe', '.NET_DebugPipe', '.NET_Debugger', '.NET_Finalizer', '.NET_Tiered_Com',
         '.NET_Timer', '.NET_TP_Gate', '.NET_SigHandler', '.NET_BGC', '.NET_Server_GC', '.NET_GC'}

def thread_features(run):
    ts = run.get('threads') or []
    if not ts: return None
    kinds = [t['kind'] for t in ts]
    k = 'o' if 'o' in kinds else ('c' if 'c' in kinds else kinds[0])
    ts = [t for t in ts if t['kind'] == k]
    # the first dump of that kind only
    seen = set(); first = []
    for t in ts:
        if t['tid'] in seen: break
        seen.add(t['tid']); first.append(t)
    # the sampler's own thread: running, in a read of /proc (pread64 17 or read 0); the first such one
    me = next((t['tid'] for t in first if t['state'] == 'R' and t['nr'] in (0, 17, -1) and t['comm'] == '.NET_TP_Worker'), None)
    work = [t for t in first if t['comm'] not in INFRA and t['tid'] != me
            and not (t['comm'] == '.NET_TP_Worker' and t['tmo'] > 15000)]
    f = dict(at=k, n=len(work))
    f['R'] = sum(t['state'] == 'R' for t in work)
    f['poll'] = sum(t['state'] == 'S' and 0 <= t['tmo'] <= 100 for t in work)
    f['midtimed'] = sum(t['state'] == 'S' and 100 < t['tmo'] <= 15000 for t in work)
    f['D'] = sum(t['state'] == 'D' for t in work)
    f['untimed'] = sum(t['state'] == 'S' and t['tmo'] == -1 for t in work)
    timed = [t['tmo'] for t in work if t['state'] == 'S' and t['tmo'] >= 0]
    f['timed'] = len(timed); f['soonest'] = min(timed) if timed else None
    f['other'] = sum(t['state'] == 'S' and t['tmo'] == -2 for t in work)
    f['main_tmo'] = first[0]['tmo'] if first else None
    f['timer'] = next((t['tmo'] for t in first if t['comm'] == '.NET_Timer'), None)
    f['comms'] = sorted({t['comm'] for t in work})
    return f

def timer_features(run):
    ts = run.get('timers')
    if ts is None: return dict(err=run.get('timer_err')) if run.get('timer_err') else None
    kinds = [t['kind'] for t in ts]
    k = 'o' if 'o' in kinds else ('c' if 'c' in kinds else kinds[0])
    ts = [t for t in ts if t['kind'] == k]
    # a kind can repeat (several 'c'): keep the first census, which ends where the first timer's line repeats
    first = []; seen = set()
    for t in ts:
        key = (t['cb'], t['state'], t['period'])
        first.append(t)
    foreign = [t for t in first if not t['ours']]
    return dict(at=k, n=len(first), foreign=[(t['due'], t['period'], t['cb'].split('.')[-2] if '.' in t['cb'] else t['cb'], t['state'].split('.')[-1], t['by'].split('.')[-1]) for t in sorted(foreign, key=lambda t: t['due'])])

def truth_of(a):
    if a is None: return 'unread'
    st, de = a.get('status'), a.get('decision')
    if st == 'Survived': return 'FALSE'
    if st == 'Killed':
        if de == 'hard-kill': return 'hang'
        if a.get('failed', 0) > 0: return 'test'
        return 'timeout'
    return st or '?'

def rows(label, win=1000):
    reads = load_trace(label); runs = load_wait(label)
    by = collections.defaultdict(list)
    for r in runs: by[r['mutant']].append(r)
    alone = {}
    for t in reads:
        if t['sweep'] == 'alone': alone[t['id']] = t
    out = []
    for t in reads:
        if t.get('decision') != 'held-for-alone': continue
        cands = [r for r in by[t['id']] if t['t_start'] - 2 <= r['utc'] <= t['t_stop'] + 1]
        r = min(cands, key=lambda r: abs(r['utc'] - t['t_start'])) if cands else None
        a = alone.get(t['id'])
        ra = None
        if a is not None:
            c2 = [x for x in by[t['id']] if a['t_start'] - 2 <= x['utc'] <= a['t_stop'] + 1]
            ra = c2[0] if c2 else None
        w = window(r, win) if r else None
        tf = thread_features(r) if r else None
        mf = timer_features(r) if r else None
        endk = 'hard' if (r and (r['end'] is None or r['end'][1] == -1)) else ('guard' if r and r['end'][4] else ('coop' if r and r['end'][3] else '?'))
        out.append(dict(label=label, id=t['id'], sweep=t['sweep'], elapsed=t.get('elapsed_ms'), budget=t.get('budget_ms'),
                        kill=endk, truth=truth_of(a), alone_ms=a.get('elapsed_ms') if a else None,
                        loc=t.get('location'), w=w, tf=tf, mf=mf, aw=window(ra, win) if ra else None))
    return out

if __name__ == '__main__':
    args = sys.argv[1:]; win = 1000
    if '--win' in args: i = args.index('--win'); win = int(args[i + 1]); del args[i:i + 2]
    asjson = '--json' in args; args = [a for a in args if a != '--json']
    for label in args:
        for r in rows(label, win):
            if asjson: print(json.dumps(r)); continue
            w = r['w'] or {}
            f = lambda k, fmt='{:.2f}': (fmt.format(w[k]) if w.get(k) is not None else '-')
            print(f"{label:16} {r['id']:5} {r['kill']:5} {r['truth']:7} el={r['elapsed']} k={w.get('kind','-')} span={w.get('span','-')} cpu={f('cpu')} rq={f('runq')} ticks={w.get('ticks','-')} calls={w.get('calls','-')} res={w.get('resumes','-')} parked={w.get('parked','-')} since={w.get('since','-')} ran={w.get('ran','-')}/{w.get('threads','-')} run={w.get('running','-')} reach={w.get('reached','-')} {r['loc']} TF={r['tf'] and {k: v for k, v in r['tf'].items() if k != 'comms'}}")
