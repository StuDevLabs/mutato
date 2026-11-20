#!/usr/bin/env python3
"""Classify hang autopsies: <dir>/<mutant>-<pid>.{meta,threads.tsv,sos.txt}.

usage: classify.py <autopsy-dir> [--json out.json]
"""
import glob, json, os, re, sys, collections

d = sys.argv[1]
out_json = sys.argv[sys.argv.index('--json') + 1] if '--json' in sys.argv else None

BLOCK = re.compile(r'Monitor\.(Wait|Enter|ReliableEnter)|WaitHandle\.Wait|WaitOne|ManualResetEventSlim\.Wait|SemaphoreSlim\.Wait\b|'
                   r'Thread\.Sleep|Task\.(Wait|InternalWait|SpinThenBlockingWait)|TaskAwaiter\.(GetResult|HandleNonSuccess)|'
                   r'SpinWait|Lock\.Enter|ReaderWriterLock|Thread\.Join|CountdownEvent\.Wait|Barrier\.Signal')
def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default
USER = re.compile(arg('--user', r'\bKevlar\.'))
TESTS = arg('--tests', 'Kevlar.Tests')


def meta(path):
    m = {}
    for line in open(path):
        if '=' in line:
            k, v = line.rstrip('\n').split('=', 1)
            m[k] = v
    return m


def threads(path):
    rows = {}
    try:
        lines = open(path).read().splitlines()[1:]
    except FileNotFoundError:
        return rows
    for line in lines:
        f = line.split('\t')
        rows[int(f[0])] = dict(comm=f[1], s1=f[2], s2=f[3], cpu=float(f[4]), wait=float(f[5]), total=float(f[6]))
    return rows


def parse_sos(path):
    txt = open(path, errors='replace').read()
    stacks = {}
    cut = txt.find('Index         SyncBlock')
    clr = txt[:cut] if cut > 0 else txt
    for m in re.finditer(r'OS Thread Id: 0x([0-9a-f]+)[^\n]*\n(.*?)(?=OS Thread Id: 0x|\Z)', clr, re.S):
        stacks[int(m.group(1), 16)] = [l for l in m.group(2).splitlines() if re.match(r'\s*[0-9A-Fa-f]{16}', l)]
    asyncs = re.split(r'\nSTACK \d+\n', txt[txt.find('STACK 1'):]) if 'STACK 1' in txt else []
    return stacks, asyncs


def frame_name(l):
    # "SP IP Method [file @ line]"
    parts = l.split(None, 2)
    s = parts[2] if len(parts) > 2 else l
    return re.sub(r'\s*\[/.*$', '', s).strip()


results = []
for mp in sorted(glob.glob(f'{d}/*.meta')):
    stem = mp[:-5]
    mutant = int(os.path.basename(stem).split('-')[0])
    m = meta(mp)
    th = threads(stem + '.threads.tsv')
    sos = stem + '.sos.txt'
    stacks, asyncs = parse_sos(sos) if os.path.exists(sos) else ({}, [])
    # spinning: a thread in user code that burned CPU across the 300 ms window
    hot = [(tid, t) for tid, t in th.items() if t['cpu'] >= 60 and 'Tiered' not in t['comm']]
    user_threads = {tid: fr for tid, fr in stacks.items() if any(USER.search(x) for x in fr)}
    spinning = [tid for tid, _ in hot if tid in user_threads] or ([tid for tid, _ in hot] if not stacks else [])
    blocked = []
    for tid, fr in user_threads.items():
        top = [frame_name(x) for x in fr[:12]]
        if any(BLOCK.search(x) for x in top) and tid not in spinning:
            first_user = next((frame_name(x) for x in fr if USER.search(x)), '')
            blk = next((x for x in top if BLOCK.search(x)), '')
            blocked.append(dict(tid=tid, wait=blk, user=first_user,
                                over_task=any(re.search(r'Task\.(Wait|InternalWait)|TaskAwaiter|GetResult', x) for x in top)))
    # async roots in user code: the leaf state machine (first line of each async stack) when it is Kevlar's
    pending = []
    for a in asyncs:
        lines = [l.strip() for l in a.strip().splitlines() if l.strip()]
        if not lines:
            continue
        awaiting = lines[0] if lines[0].startswith('<<') else ''
        body = [l for l in lines if not l.startswith('<<')]
        if not any(USER.search(l) for l in body):
            continue
        leaf = body[0] if body else ''
        user = [re.sub(r'^\S+\s+\S+\s+\([^)]*\)\s*', '', l) for l in body if USER.search(l)]
        # the innermost user state machine: is it the target's (instrumented) or the tests'?
        inner_target = bool(user) and not user[0].startswith(TESTS)
        pending.append(dict(leaf=re.sub(r'^\S+\s+\S+\s+\([^)]*\)\s*', '', leaf), awaiting=re.sub(r'^<< Awaiting: \S+ \S+ ', '', awaiting).rstrip(' >'),
                            user=user[:4], depth=len(body), inner_target=inner_target))
    def wake(p):
        t = p['leaf'] + ' ' + p['awaiting']
        if re.search(r'DelayPromise|Timer|Delay', t):
            return 'timer/delay'
        if re.search(r'SemaphoreSlim|AsyncLock|Channel|Monitor', t):
            return 'semaphore/channel'
        if re.search(r'^System\.Threading\.Tasks\.Task(<.*>)?\s*$|TaskCompletionSource|UnwrapPromise|WhenAll|WhenAny', p['leaf']):
            return 'bare task (TCS/promise)'
        return 'other: ' + p['leaf'][:60]
    waits = sorted({wake(p) for p in pending})
    if spinning:
        kind = 'spinning'
    elif blocked:
        kind = 'sync-over-async' if all(b['over_task'] for b in blocked) else 'sync-wait'
    elif not stacks:
        kind = 'no-dump'
    else:
        kind = 'stuck-async'
    results.append(dict(mutant=mutant, pid=int(m.get('pid', 0)), by=m.get('by'), uid=m.get('uid'), overstay_ms=m.get('overstay_ms'),
                        budget_ms=m.get('budget_ms'), dump_ms=m.get('dump_ms'), kind=kind, spinning=spinning,
                        hot=[(tid, t['comm'], t['cpu']) for tid, t in hot], blocked=blocked, pending=pending[:6],
                        waits=waits, inner_target=any(p['inner_target'] for p in pending), runnable_threads=sum(1 for t in th.values() if t['s2'] == 'R'), threads=len(th)))

c = collections.Counter(r['kind'] for r in results)
print('innermost user await in target code:', collections.Counter((r['kind'], r['inner_target']) for r in results))
print('awaited (user async chains):', collections.Counter(w for r in results for w in r['waits']))
print('kind x awaited:', collections.Counter((r['kind'], ' + '.join(r['waits']) or '-') for r in results).most_common(12))
print(dict(c), 'total', len(results))
for k in c:
    print(f'--- {k}')
    for r in [x for x in results if x['kind'] == k][:8]:
        print(f"  #{r['mutant']} by={r['by']} uid={str(r['uid'])[:90]}")
        for b in r['blocked'][:2]:
            print(f"      blocked: {b['wait'][:90]}  <- {b['user'][:110]}")
        for p in r['pending'][:2]:
            print(f"      async leaf: {p['leaf'][:110]} awaiting {p['awaiting'][:80]}")
        if r['hot']:
            print(f"      hot: {r['hot'][:3]}")
if out_json:
    json.dump(results, open(out_json, 'w'), indent=1)
