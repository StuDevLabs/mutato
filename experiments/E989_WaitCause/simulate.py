#!/usr/bin/env python3
"""Replay main's alone pass on an observe-all run, with and without a settling rule.
The observe-all run read every held kill alone, in main's order (most doubtful first), so each read's verdict and
cost are known. Main stops after 5 confirmed in a row (spin-held kills exempt: the first `spun` reads).
A rule settles a held kill as Killed without reading it. Wrong = it settles a kill that survived alone."""
import re, sys, os, json
sys.path.insert(0, os.path.dirname(__file__))
from analyze import rows, load_trace, R

def alone_reads(label):
    reads = [t for t in load_trace(label) if t['sweep'] == 'alone']
    reads.sort(key=lambda t: t['t_start'])
    # cost of a read: start to next start (fresh worker each), the last one its own span
    for a, b in zip(reads, reads[1:]): a['cost'] = b['t_start'] - a['t_start']
    if reads: reads[-1]['cost'] = reads[-1]['t_stop'] - reads[-1]['t_start']
    return reads

def spun(label):
    m = re.search(r'\((\d+) of them while another lane', open(f'{R}/{label}.log').read())
    return int(m.group(1)) if m else 0

def confirmed(t):
    return t.get('status') == 'Killed'

def replay(label, settle=lambda r: False, streak=5):
    held = {r['id']: r for r in rows(label)}
    reads = alone_reads(label); ns = spun(label)
    run = 0; cost = 0.0; nread = 0; settled = wrong = 0; kept_unread = []
    stopped = False
    for i, t in enumerate(reads):
        r = held.get(t['id']); exempt = i < ns
        if r is not None and settle(r):
            settled += 1; wrong += t.get('status') == 'Survived'; continue
        if stopped and not exempt:
            kept_unread.append(t); continue
        nread += 1; cost += t['cost']
        if exempt: continue
        if confirmed(t):
            run += 1
            if run >= streak: stopped = True
        else: run = 0
    # unread kept kills that would have flipped alone (main's own error, for reference)
    missed = sum(1 for t in kept_unread if t.get('status') == 'Survived')
    return dict(label=label, held=len(reads), reads=nread, alone_s=round(cost, 1), settled=settled, wrong=wrong,
                kept=len(kept_unread), kept_false=missed, total_s=round(sum(t['cost'] for t in reads), 1))

if __name__ == '__main__':
    for label in sys.argv[1:]:
        print(json.dumps(replay(label)))

def kept_unread(label):
    """The held kills main's streak stop leaves unread (kept as killed), with their alone truth."""
    held = {r['id']: r for r in rows(label)}
    reads = alone_reads(label); ns = spun(label)
    run = 0; stopped = False; out = []
    for i, t in enumerate(reads):
        exempt = i < ns
        if stopped and not exempt:
            out.append(held.get(t['id'])); continue
        if exempt: continue
        if confirmed(t):
            run += 1
            if run >= 5: stopped = True
        else: run = 0
    return [r for r in out if r]
