#!/usr/bin/env python3
"""Confusion tables and alone-pass replays for each settling rule. usage: report.py label..."""
import sys, os, json
sys.path.insert(0, os.path.dirname(__file__))
from analyze import rows
from simulate import replay

OURS_CB = ('WarmHostLoop',)

def foreign_due(r, horizon):
    mf = r.get('mf') or {}
    out = []
    for due, period, cb, state, by in mf.get('foreign', []):
        if any(o in by for o in OURS_CB): continue
        if due <= horizon: out.append((due, cb, state, by))
    return out

def still(r):
    w = r.get('w') or {}
    return w.get('span', 0) >= 300 and w.get('ticks') == 0 and w.get('calls') == 0 and w.get('resumes') == 0

def quiet_threads(r):
    tf = r.get('tf')
    return tf is not None and tf['R'] == 0 and tf['poll'] == 0 and tf['D'] == 0 and tf['other'] == 0

RULES = {
    'R1 still': still,
    'R2 still+no thread running/polling/IO': lambda r: still(r) and quiet_threads(r),
    'R3 R2+no foreign timer due <=5s': lambda r: still(r) and quiet_threads(r) and not foreign_due(r, 5000),
    'R4 R3+all work threads untimed': lambda r: still(r) and quiet_threads(r) and not foreign_due(r, 5000) and r['tf']['midtimed'] == 0,
    'R5 R4+guarded wait open': lambda r: RULES['R4 R3+all work threads untimed'](r) and (r['w'] or {}).get('parked', 0) > 0,
}

def table(labels):
    for name, rule in RULES.items():
        tot = dict(tp=0, fp=0, fn=0, tn=0, unk_s=0, unk_n=0)
        per = []
        for label in labels:
            c = dict(tp=0, fp=0, fn=0, tn=0, unk_s=0, unk_n=0)
            for r in rows(label):
                s = bool(rule(r))
                t = r['truth']
                if t == 'FALSE': c['fp' if s else 'tn'] += 1
                elif t in ('hang', 'test', 'timeout'): c['tp' if s else 'fn'] += 1
                else: c['unk_s' if s else 'unk_n'] += 1
            sim = replay(label, lambda r: bool(rule(r)))
            base = replay(label)
            per.append((label, c, base, sim))
            for k in c: tot[k] += c[k]
        print(f'\n### {name}')
        print('| run | real settled | FALSE settled (wrong) | real held | FALSE held | no truth | alone reads main → rule | alone s main → rule |')
        print('|---|---|---|---|---|---|---|---|')
        for label, c, base, sim in per:
            print(f"| {label} | {c['tp']} | {c['fp']} | {c['fn']} | {c['tn']} | {c['unk_s']}+{c['unk_n']} | {base['reads']} → {sim['reads']} | {base['alone_s']} → {sim['alone_s']} |")

if __name__ == '__main__':
    table(sys.argv[1:])
