#!/usr/bin/env python3
"""Tests for batch.py and the real targets.tsv. Run: python3 -m unittest scripts/corpus-ab/test_batch.py"""
import os, shlex, subprocess, sys, tempfile, unittest

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import batch

HEADER = '\t'.join(batch.COLUMNS)


def row(name='t', status='ok', sha='abc1234', env='-', args='-', workers='4', local='-'):
    return '\t'.join([name, 'https://example.com/t', local, sha, 'src/T.csproj', 'tests/T.Tests.csproj', args, env,
                      workers, status, 'E1', 'a note'])


def tsv(*rows, header=HEADER):
    f = tempfile.NamedTemporaryFile('w', suffix='.tsv', delete=False)
    f.write('# a comment\n' + header + '\n' + '\n'.join(rows) + '\n')
    f.close()
    return f.name


class RealTargets(unittest.TestCase):
    def test_targets_tsv_loads_and_every_ok_row_is_pinned(self):
        rows = batch.load(os.path.join(HERE, 'targets.tsv'))
        self.assertIn('lunr', rows)
        for r in rows.values():
            if r['status'] in ('ok', 'flaky'):
                self.assertTrue(r['sha'], r['name'])
                self.assertTrue(r['project'] and r['tests'], r['name'])


class Load(unittest.TestCase):
    def test_dash_reads_as_empty(self):
        r = batch.load(tsv(row()))['t']
        self.assertEqual(r['env'], '')
        self.assertEqual(r['local'], '')

    def test_rejects_bad_rows(self):
        for bad in (row(status='meh'), row(sha='HEAD'), row(workers='four'), row(args='"unbalanced'),
                    row() + '\textra'):
            with self.subTest(bad=bad), self.assertRaises(batch.TargetError):
                batch.load(tsv(bad))

    def test_rejects_duplicate_and_wrong_header(self):
        with self.assertRaises(batch.TargetError):
            batch.load(tsv(row(), row()))
        with self.assertRaises(batch.TargetError):
            batch.load(tsv(row(), header='name\trepo'))


class Select(unittest.TestCase):
    def setUp(self):
        self.rows = batch.load(tsv(row('a'), row('b', status='flaky'), row('c', status='broken'),
                                   row('d'), row('e', status='unverified', sha='-')))

    def test_all_ok_is_only_ok_rows_in_file_order(self):
        self.assertEqual(batch.select(self.rows, ['all-ok']), ['a', 'd'])

    def test_named_flaky_runs_and_repeats_drop(self):
        self.assertEqual(batch.select(self.rows, ['b', 'all-ok', 'a']), ['b', 'a', 'd'])

    def test_broken_needs_force(self):
        with self.assertRaises(batch.TargetError):
            batch.select(self.rows, ['c'])
        self.assertEqual(batch.select(self.rows, ['c'], force=True), ['c'])

    def test_unpinned_is_refused_even_with_force(self):
        with self.assertRaises(batch.TargetError):
            batch.select(self.rows, ['e'], force=True)

    def test_unknown_name(self):
        with self.assertRaises(batch.TargetError):
            batch.select(self.rows, ['zz'])


class Show(unittest.TestCase):
    def run_bash(self, script):
        return subprocess.run(['bash', '-c', script], capture_output=True, text=True, check=True).stdout

    def test_round_trips_through_bash_eval(self):
        r = batch.load(tsv(row(env="TestPath={clone}/Files/ 'X=a b'", args="--tf net8.0 --test-class 'A B'",
                               local='~/repos/t')))['t']
        out = self.run_bash(batch.show(r, '/o/clones/t') +
                            'printf "%s|" "$T_LOCAL" "${T_ENV[@]}"; echo; printf "%s|" "${T_ARGS[@]}"')
        env, args = out.splitlines()
        self.assertEqual(env, os.path.expanduser('~/repos/t') + '|TestPath=/o/clones/t/Files/|X=a b|')
        self.assertEqual(args, '--project|src/T.csproj|--tests-project|tests/T.Tests.csproj|--tf|net8.0|'
                               '--test-class|A B|')

    def test_env_must_be_assignments(self):
        r = batch.load(tsv(row(env='notanassignment')))['t']
        with self.assertRaises(batch.TargetError):
            batch.show(r, '/c')


ANALYSIS = """== 1. revert check: per-file counts of pre-existing categories, A (off) vs B (on)
   A=726 mutants, B=735, of which 9 new in B
   PASS: 5 file/category cells changed — all gains, none lost

== 2. survival of covered, run B (new vs the same run's shipped set)
   set                                     total  cover   surv   surv%   tmo
   shipped (B minus new)                     726    674    109   16.2%     0
   NEW                                         9      9      0    0.0%     0
"""


class Summary(unittest.TestCase):
    def test_parse_analysis(self):
        self.assertEqual(batch.parse_analysis(ANALYSIS),
                         {'A': '726', 'B': '735', 'new': '9', 'revert': 'PASS', 'shipped': '109/674 16.2%',
                          'new_rate': '0/9 0.0%'})
        self.assertEqual(batch.parse_analysis(''), {})

    def test_table_names_failures(self):
        out = tempfile.mkdtemp()
        for name, text in (('good', ANALYSIS), ('reverted', ANALYSIS.replace('PASS', 'FAIL'))):
            os.makedirs(os.path.join(out, name))
            with open(os.path.join(out, name, 'analysis.txt'), 'w') as f:
                f.write(text)
        lines = batch.summary(out, [('good', 0), ('reverted', 1), ('crashed', 1)]).splitlines()
        self.assertEqual(len(lines), 4)
        self.assertEqual(lines[1].split()[:6], ['good', 'ok', '726', '735', '9', 'PASS'])
        self.assertIn('REVERT FAIL', lines[2])
        self.assertIn('FAILED (exit 1)', lines[3])


if __name__ == '__main__':
    unittest.main()
