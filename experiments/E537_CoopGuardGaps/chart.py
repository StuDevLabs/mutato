#!/usr/bin/env python3
"""Hard kills per run, small multiples (one panel per target, own y-scale), as inline SVG.

usage: chart.py <scratch dir>  -> prints the <div class="chart">…</div> block for report.html
"""
import json, sys

S = sys.argv[1]
SERIES = [('ctl', 'control', 'var(--s1)'), ('g1', 'guard v1', 'var(--s2)'), ('g2', 'guard v2 / dedup weave', 'var(--s3)')]


def runs(f, variant):
    d = json.load(open(f'{S}/{f}.json'))
    pts = sorted((k, r['hard_kills']) for k, r in d['runs'].items() if k.split('/')[0] == variant)
    missing = [k for k, v in pts if v is None]
    if missing:
        # compare.py found no hard-kill summary in the log: plot nothing for that run, rather than a 0.
        print(f'chart.py: no hard-kill count for {", ".join(missing)} in {f}; left out', file=sys.stderr)
    return [(k, v) for k, v in pts if v is not None]


panels = [
    ('Kevlar', {'ctl': runs('cmp-k-gv2', 'ctl'), 'g1': runs('cmp-k-grd', 'grd'), 'g2': runs('cmp-k-gv2', 'gv2')}, 200),
    ('Polly', {'ctl': runs('cmp-p-gv2', 'ctl'), 'g1': runs('cmp-p', 'grd'), 'g2': runs('cmp-p-gv2', 'gv2')}, 50),
    ('Shouldly', {'ctl': runs('cmp-s', 'ctl'), 'g1': runs('cmp-s', 'grd'), 'g2': runs('cmp-s-wv', 'wv')}, 50),
]
W, H, PL, PB, PT = 300, 220, 36, 34, 14
out = ['<div class="chart"><div class="legend">'
       + ''.join(f'<span style="--c:{c}">{n}</span>' for _, n, c in SERIES)
       + '</div><div style="display:flex;flex-wrap:wrap;gap:8px">']
for name, data, ymax in panels:
    g = [f'<svg viewBox="0 0 {W} {H}" width="100%" style="max-width:{W}px;flex:1 1 240px" role="img" '
         f'aria-label="{name}: hard kills per run by variant">',
         f'<text x="{PL}" y="11" fill="var(--ink)" font-weight="600">{name}</text>']
    ih = H - PB - PT
    for t in range(0, ymax + 1, ymax // 4):
        y = PT + ih - ih * t / ymax
        g.append(f'<line x1="{PL}" x2="{W - 6}" y1="{y:.1f}" y2="{y:.1f}" stroke="var(--grid)"/>'
                 f'<text x="{PL - 6}" y="{y + 4:.1f}" text-anchor="end" fill="var(--muted)">{t}</text>')
    col = (W - PL - 6) / 3
    for i, (key, label, color) in enumerate(SERIES):
        cx = PL + col * (i + 0.5)
        lbl = 'dedup' if (name == 'Shouldly' and key == 'g2') else label.split(' /')[0]
        g.append(f'<text x="{cx:.1f}" y="{H - 14}" text-anchor="middle" fill="var(--ink2)">{lbl}</text>')
        pts = data[key]
        for j, (run, v) in enumerate(pts):
            x = cx + (j - (len(pts) - 1) / 2) * min(9, 60 / max(len(pts), 1))
            y = PT + ih - ih * min(v, ymax) / ymax
            g.append(f'<circle cx="{x:.1f}" cy="{y:.1f}" r="5" fill="{color}" stroke="var(--surface)" stroke-width="2">'
                     f'<title>{name} {run}: {v} hard kills</title></circle>')
        if pts:
            m = sum(v for _, v in pts) / len(pts)
            y = PT + ih - ih * m / ymax
            g.append(f'<line x1="{cx - col * 0.38:.1f}" x2="{cx + col * 0.38:.1f}" y1="{y:.1f}" y2="{y:.1f}" '
                     f'stroke="var(--ink2)" stroke-width="2"><title>mean {m:.1f}</title></line>')
    g.append(f'<text x="10" y="{PT + ih / 2:.0f}" transform="rotate(-90 10 {PT + ih / 2:.0f})" text-anchor="middle" '
             f'fill="var(--muted)">hard kills</text></svg>')
    out.append(''.join(g))
out.append('</div><p class="note">One dot per run (hover for the run); the bar is the mean. Each panel has its own '
           'scale. Shouldly\'s third column is the dedup weave, not a guard.</p></div>')
print('\n'.join(out))
