#!/usr/bin/env python3
"""Assemble report.html: report-body.html + E534's stylesheet + chart.py's SVG + issue/PR links.

usage: build-report.py <scratch dir> <style.html> [KEY=VALUE ...]   (ISSUE_G=#540 ...)
  <style.html> is a whole <style>...</style> element (E534's), pasted in at {{STYLE}} as it is.
"""
import subprocess, sys, os
here = os.path.dirname(os.path.abspath(__file__))
S, style = sys.argv[1], sys.argv[2]
body = open(f'{here}/report-body.html').read()
chart = subprocess.run([sys.executable, f'{here}/chart.py', S], capture_output=True, text=True, check=True).stdout
subs = dict(a.split('=', 1) for a in sys.argv[3:])
body = body.replace('{{STYLE}}', open(style).read()).replace('{{CHART}}', chart)
for k in ('ISSUE_G', 'ISSUE_W', 'ISSUE_C', 'PR_G', 'PR_W'):
    v = subs.get(k, '(pending)')
    if v.startswith('#'):
        kind = 'pull' if k.startswith('PR') else 'issues'
        v = f'<a href="https://github.com/StuDevLabs/mutato/{kind}/{v[1:]}">{v}</a>'
    body = body.replace('{{' + k + '}}', v)
open(f'{here}/report.html', 'w').write(body)
print(f'{here}/report.html')
