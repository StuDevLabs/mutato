#!/usr/bin/env python3
"""How the #553 mutants die (adapted from E527_ExprIncrement/kills.py): the V floor's evidence.

For each target dir a batch.sh run left (A.catalog.json, B.catalog.json, B.report.json), split
run B into the new set (analyse.split_new) and the shipped set, then classify every kill by the
first exception its statusReason names:

  fault   a runtime fault the mutant caused on its own: index/argument out of range, the loop
          budget (MutationLoopException), the cooperative deadline, overflow, null dereference,
          a read past the end of a buffer. Any test that runs the code kills it: coverage-shaped.
          Counted when ANY type the reason names is one, since a test expecting an assertion
          that gets a fault reports both.
  assert  a test framework's assertion failed (xunit *Exception from Xunit.Sdk, Shouldly,
          TUnit/NUnit AssertionException, FluentAssertions): the suite checked a value.
  other   anything else (a domain exception the code threw, a test that expected one).

Timeouts are counted apart. Usage: kills.py <target dir>... (a batch.sh <out>/<name>/ each)
"""
import collections, json, os, re, sys

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..', 'scripts', 'corpus-ab'))
import analyse  # noqa: E402

FAULTS = {
    'IndexOutOfRangeException', 'ArgumentOutOfRangeException', 'MutationLoopException',
    'MutationTimeoutException', 'OverflowException', 'NullReferenceException', 'OutOfMemoryException',
    'InsufficientMemoryException', 'StackOverflowException', 'InsufficientDataException',
    'EndOfStreamException', 'DivideByZeroException', 'InvalidCastException',
}
EXC = re.compile(r'([A-Za-z_][\w.]*(?:Exception|Error))\b')
EXPECTED = re.compile(r'Expected:\s*typeof\([^)]*\)|should\s+(?:not\s+)?throw\s+[\w.`<>]+', re.I)


def kill_shape(reason):
    reason = reason or ''
    # The reason is "warm lane: <test> — TypeA|TypeB: message". A test that expects an
    # assertion and gets a fault reads "should throw ShouldAssertException but threw
    # System.IndexOutOfRangeException", so every type named near the front counts, not the first.
    # Except the type a test EXPECTED, which the mutant may never have thrown: xUnit's
    # "Expected: typeof(X)" and Shouldly's "should throw X" are cut before the scan.
    head = EXPECTED.sub(' ', reason[:400])
    if any(n.rsplit('.', 1)[-1] in FAULTS for n in EXC.findall(head)):
        return 'fault'
    m = EXC.search(reason)
    full = m.group(1) if m else ''
    name = full.rsplit('.', 1)[-1]
    if full.startswith('Xunit.Sdk.') or 'Assert' in name or 'Should' in name:
        return 'assert'
    return 'other'


def sub_shape(m):
    """The replacement class, from the symbol: 'local = e -> local = 0' -> '0'."""
    return m['Symbol'].rsplit('= ', 1)[-1]


def tally(ms, rep):
    t = collections.Counter()
    for m in ms:
        st = m['Status']
        t['total'] += 1
        if st not in analyse.COVERED:
            continue
        t['covered'] += 1
        if st == 'Survived':
            t['survived'] += 1
        elif st == 'Timeout':
            t['timeout'] += 1
        else:
            t[kill_shape(rep.get(m['Id'], {}).get('statusReason'))] += 1
    return t


def row(name, t):
    killed = t['fault'] + t['assert'] + t['other']
    pct = lambda n, d: f'{100.0 * n / d:5.1f}%' if d else '    -'
    return (f'   {name:22} {t["total"]:5} {t["covered"]:5} {t["survived"]:5} {pct(t["survived"], t["covered"])}'
            f' {t["timeout"]:4} {killed:5} {t["fault"]:5} {t["assert"]:5} {t["other"]:5} {pct(t["fault"], killed)}')


def target(d):
    A = analyse.load(os.path.join(d, 'A.catalog.json'))
    B = analyse.load(os.path.join(d, 'B.catalog.json'), os.path.join(d, 'B.report.json'))
    with open(os.path.join(d, 'B.report.json')) as f:
        rep = {int(m['id']): m for node in json.load(f)['files'].values() for m in node['mutants']}
    new, shipped = analyse.split_new(A, B)
    by = collections.defaultdict(list)
    for m in new:
        by[sub_shape(m)].append(m)
    ret = [m for m in shipped if m['Category'] == 'Return']
    out = {'shipped': tally(shipped, rep), 'shipped Return': tally(ret, rep), 'NEW': tally(new, rep)}
    for k in sorted(by):
        out['  ' + k] = tally(by[k], rep)
    return out


def main(dirs):
    pooled = collections.defaultdict(collections.Counter)
    names = [os.path.basename(os.path.normpath(d)) for d in dirs]
    head = (f'   {"set":22} {"total":>5} {"cover":>5} {"surv":>5} {"surv%":>6} {"tmo":>4} {"kill":>5}'
            f' {"fault":>5} {"assert":>5} {"other":>5} {"fault%":>6}')
    for n, d in zip(names, dirs):
        print(f'== {n}\n{head}')
        for k, t in target(d).items():
            print(row(k, t))
            pooled[k].update(t)
    print(f'== pooled ({", ".join(names)})\n{head}')
    for k, t in pooled.items():
        print(row(k, t))


if __name__ == '__main__':
    main(sys.argv[1:])
