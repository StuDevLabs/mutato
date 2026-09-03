#!/usr/bin/env python3
"""Score an --assignment-removal run against the shipped set on the SAME run (#361).

usage: analyse.py <A.catalog.json> <B.catalog.json> <B.report.json> [--sample N] [--seed S] [--file NAME]

A = catalog of the control run (flag OFF), B = catalog + Stryker JSON of the run with the flag ON.
Every rate is survivors as a share of COVERED mutants, compared within run B only.
"""
import json, sys, random, collections, os

args = sys.argv[1:]
sample_n = 12; seed = 361; focus = None
if '--sample' in args: sample_n = int(args[args.index('--sample')+1])
if '--seed' in args: seed = int(args[args.index('--seed')+1])
if '--file' in args: focus = args[args.index('--file')+1]
A = json.load(open(args[0])); B = json.load(open(args[1])); R = json.load(open(args[2]))
AR = 'AssignmentRemoval'

status = {}
for f, node in R['files'].items():
    for m in node['mutants']:
        status[int(m['id'])] = m['status']
for m in B: m['Status'] = status.get(m['Id'], 'Pending')

def base(p): return os.path.basename(p)

# ---- 1. per-file revert check: shipped-category counts, A vs B ----
ca = collections.Counter(m['File'] for m in A if m['Category'] != AR)
cb = collections.Counter(m['File'] for m in B if m['Category'] != AR)
print(f"== control: A={len(A)} mutants, B={len(B)} (of which {sum(1 for m in B if m['Category']==AR)} {AR})")
lost = [(base(f), ca[f], cb.get(f,0)) for f in ca if cb.get(f,0) != ca[f]]
gained = [(base(f), 0, cb[f]) for f in cb if f not in ca]
if lost or gained:
    print("!! per-file SHIPPED counts differ between A and B (backstop revert or new file):")
    for r in sorted(lost+gained): print("   %-40s A=%d B=%d" % r)
else:
    print("   per-file shipped counts identical in A and B — no file was reverted")

# ---- 2. status tables ----
def covered(ms): return [m for m in ms if m['Status'] != 'NoCoverage']
def surv(ms): return [m for m in ms if m['Status'] == 'Survived']
def rate(ms):
    c = covered(ms); s = surv(c)
    return (len(ms), len(c), len(s), (100.0*len(s)/len(c)) if c else float('nan'))
ar = [m for m in B if m['Category'] == AR]
shipped = [m for m in B if m['Category'] != AR]
print("\n== survival of covered (run B)")
print("   %-34s %6s %6s %6s %7s" % ('set', 'total', 'cover', 'surv', 'surv%'))
for name, ms in [('shipped operators', shipped), (AR, ar), ('BlockRemoval', [m for m in shipped if m['Category']=='BlockRemoval'])]:
    t,c,s,p = rate(ms); print("   %-34s %6d %6d %6d %6.1f%%" % (name,t,c,s,p))
print("   -- by label --")
for lab, ms in sorted(collections.defaultdict(list, {k:[m for m in ar if m['Symbol']==k] for k in set(m['Symbol'] for m in ar)}).items(), key=lambda kv:-len(kv[1])):
    t,c,s,p = rate(ms); print("   %-34s %6d %6d %6d %6.1f%%" % (lab,t,c,s,p))
print("   timeouts: shipped %d, %s %d" % (sum(1 for m in shipped if m['Status']=='Timeout'), AR, sum(1 for m in ar if m['Status']=='Timeout')))

# ---- 3. same-site overlap ----
def site_key(m): return (m['File'], m['StartLine'], m['EndLine'])
def inside(a, b):
    "shipped mutant b lies within removal mutant a's span"
    if a['File'] != b['File']: return False
    if b['StartLine'] < a['StartLine'] or b['EndLine'] > a['EndLine']: return False
    if b['StartLine'] == a['StartLine'] and b['StartColumn'] < a['StartColumn']: return False
    if b['EndLine'] == a['EndLine'] and b['EndColumn'] > a['EndColumn']: return False
    return True
byfile = collections.defaultdict(list)
for m in shipped: byfile[m['File']].append(m)
arc = covered(ar); ars = surv(arc)
no_shipped_at_site = [m for m in arc if not any(inside(m, s) for s in byfile[m['File']])]
surv_no_shipped_survivor = [m for m in ars if not any(inside(m, s) and s['Status']=='Survived' for s in byfile[m['File']])]
surv_no_shipped_at_all = [m for m in ars if not any(inside(m, s) for s in byfile[m['File']])]
surv_all_shipped_killed = [m for m in ars if any(inside(m, s) for s in byfile[m['File']]) and all(s['Status'] in ('Killed','Timeout') for s in byfile[m['File']] if inside(m, s))]
print("\n== V: same-site comparison (covered %s = %d)" % (AR, len(arc)))
print("   at sites with NO shipped mutant inside the statement       %5d (%.0f%%)" % (len(no_shipped_at_site), 100.0*len(no_shipped_at_site)/max(1,len(arc))))
print("   survived                                                    %5d" % len(ars))
print("   survivors no shipped SURVIVOR at the same site              %5d / %d" % (len(surv_no_shipped_survivor), len(ars)))
print("     of which: no shipped mutant at the site at all            %5d" % len(surv_no_shipped_at_all))
print("     of which: shipped mutants at the site, ALL killed         %5d" % len(surv_all_shipped_killed))
# only survivor in their method
meth = collections.defaultdict(list)
for m in B: meth[(m['File'], m['DeclaringType'], m['MethodName'])].append(m)
only = [m for m in ars if all(o['Status'] in ('Killed','Timeout') for o in meth[(m['File'], m['DeclaringType'], m['MethodName'])] if o['Id'] != m['Id'])]
only_with_others = [m for m in only if len(meth[(m['File'], m['DeclaringType'], m['MethodName'])]) > 1]
print("   survivors that are the ONLY survivor in their method        %5d / %d  (%d of those methods carry other, killed mutants)" % (len(only), len(ars), len(only_with_others)))
print("   -- by label (survivors: no-shipped-survivor / only-in-method / total) --")
for lab in sorted(set(m['Symbol'] for m in ars), key=lambda k: -sum(1 for m in ars if m['Symbol']==k)):
    a = [m for m in ars if m['Symbol']==lab]
    print("   %-34s %4d / %4d / %4d" % (lab, sum(1 for m in a if m in surv_no_shipped_survivor), sum(1 for m in a if m in only), len(a)))

# ---- 4. files ----
print("\n== files: top by %s count (emitted / covered / survived)" % AR)
pf = collections.defaultdict(list)
for m in ar: pf[m['File']].append(m)
for f, ms in sorted(pf.items(), key=lambda kv: -len(kv[1]))[:8]:
    print("   %-40s %4d / %4d / %4d" % (base(f), len(ms), len(covered(ms)), len(surv(ms))))
if focus:
    fm = [m for m in B if base(m['File']) == focus]
    fa = [m for m in fm if m['Category']==AR]; fs = [m for m in fm if m['Category']!=AR]
    def span(ms): return (min(m['StartLine'] for m in ms), max(m['EndLine'] for m in ms)) if ms else (0,0)
    print("\n== %s: shipped %d (lines %d–%d, %d covered, %d survived) · %s %d (lines %d–%d, %d covered, %d survived)" % (
        focus, len(fs), *span(fs), len(covered(fs)), len(surv(fs)), AR, len(fa), *span(fa), len(covered(fa)), len(surv(fa))))
    lines = sorted(set(m['StartLine'] for m in fa))
    print("   %s lines: %s" % (AR, ' '.join(map(str, lines))))

# ---- 5. sample of survivors for reading ----
random.seed(seed)
print("\n== %d random covered survivors (seed %d)" % (sample_n, seed))
for m in random.sample(ars, min(sample_n, len(ars))):
    print("   #%-5d %-30s %-22s %s:%d  %s" % (m['Id'], m['Symbol'], m['DeclaringType'].split('.')[-1]+'.'+m['MethodName'], base(m['File']), m['StartLine'], m['LineText'].strip()))
