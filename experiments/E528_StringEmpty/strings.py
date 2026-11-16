#!/usr/bin/env python3
"""String-category survival in one A/B run B, split by row: string.Empty (new), "" -> marker,
and "x" -> "". Puts the new row beside the literal rows it extends, in the same run.
  strings.py <batch-out-dir> <target>..."""
import sys, os
sys.path.insert(0, os.path.join(os.path.dirname(__file__), '../../scripts/corpus-ab'))
from analyse import load, COVERED

out = sys.argv[1]
print(f"{'target':10} {'row':22} {'total':>5} {'cover':>5} {'surv':>5} {'surv%':>6}")
for t in sys.argv[2:]:
    d = os.path.join(out, t)
    B = load(os.path.join(d, 'B.catalog.json'), os.path.join(d, 'B.report.json'))
    rows = {'string.Empty': [], '"" -> marker': [], '"x" -> ""': []}
    for m in B:
        if m['Category'] != 'String' or m.get('Data'):
            continue
        s = m['Symbol']
        k = 'string.Empty' if 'Empty' in s.split(' -> ')[0] else ('"" -> marker' if s.startswith('"" ->') else '"x" -> ""')
        rows[k].append(m)
    for k, ms in rows.items():
        cov = [m for m in ms if m['Status'] in COVERED]
        sv = [m for m in cov if m['Status'] == 'Survived']
        print(f"{t:10} {k:22} {len(ms):5} {len(cov):5} {len(sv):5} {(100*len(sv)/len(cov) if cov else 0):6.1f}")
