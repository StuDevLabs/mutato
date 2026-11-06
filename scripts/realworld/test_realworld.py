#!/usr/bin/env python3
"""Tests for compare.py and groundtruth.py. Run: python3 -m unittest scripts/realworld/test_realworld.py"""
import io
import json
import os
import subprocess
import sys
import tempfile
import unittest
from contextlib import redirect_stderr, redirect_stdout

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import compare
import groundtruth
import importlib

perf_table = importlib.import_module('perf-table')


def slurp(path):
    with open(path) as f:
        return f.read()


SRC = 'class C {\n    int F(int a) {\n        if (a > 0) Log();\n        return a + 1;\n    }\n}\n'


def mutant(id, line, col, eline, ecol, mutator, replacement, status, **extra):
    m = {'id': id, 'mutatorName': mutator, 'replacement': replacement, 'status': status,
         'location': {'start': {'line': line, 'column': col}, 'end': {'line': eline, 'column': ecol}}}
    m.update(extra)
    return m


def report(path, mutants, source=SRC, **top):
    return dict(schemaVersion='1', thresholds={'high': 80, 'low': 60},
                files={path: {'language': 'cs', 'source': source, 'mutants': mutants}}, **top)


class Fixture(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.dir = self.tmp.name

    def tearDown(self):
        self.tmp.cleanup()

    def dump(self, name, obj):
        p = os.path.join(self.dir, name)
        with open(p, 'w') as f:
            json.dump(obj, f)
        return p


class Family(unittest.TestCase):
    def test_both_tools_names_land_in_one_family(self):
        pairs = [('Equality mutation', 'Comparison'), ('Equality mutation', 'Equality'),
                 ('Statement mutation', 'BlockRemoval'),
                 ('Linq method mutation (First() to Last())', 'Linq'),
                 ('AddAssignmentExpression to SubtractAssignmentExpression mutation', 'Assignment'),
                 ('Conditional (true) mutation', 'ForcedConditional'),
                 ('String mutation', 'String'), ('String method mutation (Trim to TrimEnd)', 'StringMethod'),
                 ('Negate expression', 'Unary'),
                 ('PostIncrementExpression to PostDecrementExpression mutation', 'Update')]
        for s, m in pairs:
            with self.subTest(s=s):
                self.assertEqual(compare.family(s), compare.family(m))

    def test_block_and_statement_removal_are_different_families(self):
        self.assertNotEqual(compare.family('Block removal mutation'), compare.family('BlockRemoval'))

    def test_unknown_name_is_its_own_family(self):
        self.assertEqual(compare.family('Shiny new mutation'), 'shiny new mutation')


class NormReplacement(unittest.TestCase):
    def test_every_removal_spelling_is_one_token(self):
        for r in ['', ';', '{}', '{ }', '/* removed */', ' ;\n']:
            self.assertEqual(compare.norm_replacement(r), compare.REMOVED, r)

    def test_whitespace_is_ignored_otherwise(self):
        self.assertEqual(compare.norm_replacement('a  >= b'), compare.norm_replacement('a>=b'))


class PairFiles(unittest.TestCase):
    def test_two_clones_pair_by_shared_suffix(self):
        names = compare.pair_files({'/x/stryker-clone/src/A/F.cs', '/x/stryker-clone/src/B/F.cs'},
                                   {'/y/m/src/A/F.cs', '/y/m/src/B/F.cs'}, rel=lambda p: None)
        self.assertEqual(names['/x/stryker-clone/src/A/F.cs'], 'src/A/F.cs')
        self.assertEqual(names['/y/m/src/A/F.cs'], 'src/A/F.cs')
        self.assertEqual(names['/y/m/src/B/F.cs'], 'src/B/F.cs')

    def test_git_relative_path_wins(self):
        rel = {'/a/repo/src/F.cs': 'src/F.cs', '/b/other/src/F.cs': 'src/F.cs'}.get
        names = compare.pair_files({'/a/repo/src/F.cs'}, {'/b/other/src/F.cs'}, rel=rel)
        self.assertEqual(names['/a/repo/src/F.cs'], 'src/F.cs')

    def test_unpaired_file_named_from_its_reports_root(self):
        names = compare.pair_files({'/s/src/Only.cs', '/s/src/F.cs'}, {'/m/src/F.cs'}, rel=lambda p: None)
        self.assertEqual(names['/s/src/Only.cs'], 'Only.cs')


class Match(Fixture):
    def run_compare(self, s_mutants, m_mutants, s_top=None):
        sp = self.dump('s.json', report('/r/s/src/C.cs', s_mutants, **(s_top or {})))
        mp = self.dump('m.json', report('/r/m/src/C.cs', m_mutants))
        return compare.compare(sp, mp)

    def test_identical_span_and_replacement_pairs_even_across_removal_spellings(self):
        S, M, pairs, s_only, m_only, dis = self.run_compare(
            [mutant('1', 3, 20, 3, 26, 'Statement mutation', ';', 'Survived')],
            [mutant('9', 3, 20, 3, 26, 'BlockRemoval', '/* removed */', 'Killed')])
        self.assertEqual([k for k, _, _ in pairs], ['identical'])
        self.assertEqual(len(dis), 1)
        self.assertEqual(dis[0]['file'], 'src/C.cs')
        self.assertEqual(dis[0]['mutato']['original'], 'Log();')

    def test_same_family_pairs_nearest_column_and_only_once(self):
        S, M, pairs, s_only, m_only, dis = self.run_compare(
            [mutant('1', 4, 16, 4, 21, 'Arithmetic mutation', 'a - 1', 'Killed')],
            [mutant('8', 4, 16, 4, 21, 'Arithmetic', 'a * 1', 'Killed'),
             mutant('9', 4, 18, 4, 19, 'Arithmetic', '-', 'Killed')])
        self.assertEqual([(k, s['id'], m['id']) for k, s, m in pairs], [('family', '1', '8')])
        self.assertEqual([m['id'] for m in m_only], ['9'])
        self.assertEqual(dis, [])

    def test_different_family_or_line_does_not_pair(self):
        S, M, pairs, s_only, m_only, dis = self.run_compare(
            [mutant('1', 3, 13, 3, 18, 'Equality mutation', 'a >= 0', 'Survived')],
            [mutant('8', 3, 13, 3, 18, 'Boolean', 'true', 'Killed'),
             mutant('9', 4, 16, 4, 21, 'Comparison', 'a', 'Killed')])
        self.assertEqual(pairs, [])
        self.assertEqual(len(s_only) + len(m_only), 3)

    def test_disagreement_is_killed_versus_not_killed_only(self):
        S, M, pairs, s_only, m_only, dis = self.run_compare(
            [mutant('1', 3, 13, 3, 18, 'Equality mutation', 'a >= 0', 'Survived'),
             mutant('2', 4, 16, 4, 21, 'Arithmetic mutation', 'a - 1', 'Timeout'),
             mutant('3', 3, 20, 3, 26, 'Statement mutation', ';', 'CompileError')],
            [mutant('7', 3, 13, 3, 18, 'Comparison', 'a >= 0', 'NoCoverage'),
             mutant('8', 4, 16, 4, 21, 'Arithmetic', 'a - 1', 'Survived'),
             mutant('9', 3, 20, 3, 26, 'BlockRemoval', '/* removed */', 'Killed')])
        self.assertEqual(len(pairs), 3)
        # Survived/NoCoverage: both live. CompileError: Stryker never tested it. Timeout is a kill.
        self.assertEqual([(d['stryker']['id'], d['mutato']['id']) for d in dis], [('2', '8')])

    def test_killed_by_resolves_through_stryker_test_names(self):
        top = {'testFiles': {'T.cs': {'tests': [
            {'id': 'aaaa-bbbb', 'name': 'Ns.Tests.Adds_one'}]}}}
        S, M, pairs, s_only, m_only, dis = self.run_compare(
            [mutant('1', 4, 16, 4, 21, 'Arithmetic mutation', 'a - 1', 'Survived')],
            [mutant('8', 4, 16, 4, 21, 'Arithmetic', 'a - 1', 'Killed', killedBy=['aaaabbbb'],
                    statusReason='warm: Assert.Equal failed')], s_top=top)
        self.assertEqual(dis[0]['mutato']['killedBy'], ['Ns.Tests.Adds_one'])
        self.assertEqual(dis[0]['mutato']['statusReason'], 'warm: Assert.Equal failed')

    def test_main_writes_markdown_and_json(self):
        sp = self.dump('s.json', report('/r/s/src/C.cs', [mutant('1', 4, 16, 4, 21, 'Arithmetic mutation', 'a - 1', 'Survived')]))
        mp = self.dump('m.json', report('/r/m/src/C.cs', [mutant('8', 4, 16, 4, 21, 'Arithmetic', 'a - 1', 'Killed')]))
        out, js = os.path.join(self.dir, 'o.md'), os.path.join(self.dir, 'd.json')
        with redirect_stderr(io.StringIO()):
            compare.main([sp, mp, '--md', out, '--json', js])
        md = slurp(out)
        self.assertIn('### Agreement, identical pairs: 0 of 1 agree', md)
        self.assertIn('mutato killed, Stryker did not (1)', md)
        self.assertEqual(len(json.loads(slurp(js))), 1)


class Apply(unittest.TestCase):
    def test_removal_becomes_an_empty_block(self):
        for r in [';', '/* removed */', '{}', '']:
            with self.subTest(r=r):
                out = groundtruth.apply_mutant(SRC, (3, 20), (3, 26), r, original='Log();')
                self.assertIn('if (a > 0) { }\n', out)

    def test_block_removal_spans_lines(self):
        out = groundtruth.apply_mutant(SRC, (2, 18), (5, 6), '{}')
        self.assertEqual(out, 'class C {\n    int F(int a) { }\n}\n')

    def test_expression_replacement_is_verbatim(self):
        out = groundtruth.apply_mutant(SRC, (4, 16), (4, 21), 'a - 1', original='a + 1')
        self.assertIn('return a - 1;', out)

    def test_crlf_line_endings_are_kept(self):
        crlf = SRC.replace('\n', '\r\n')
        out = groundtruth.apply_mutant(crlf, (4, 16), (4, 21), 'a - 1', original='a + 1')
        self.assertEqual(out, crlf.replace('a + 1', 'a - 1'))

    def test_original_mismatch_refuses(self):
        with self.assertRaises(groundtruth.SourceMismatch):
            groundtruth.apply_mutant(SRC, (4, 16), (4, 21), 'a - 1', original='b + 2')


class Cases(unittest.TestCase):
    def rec(self, s_repl, m_repl, m_start=(4, 16)):
        side = lambda st, start, r: dict(status=st, start=list(start), end=[4, 21], replacement=r, original='a + 1')
        return dict(key='k', file='src/C.cs', family='arithmetic',
                    stryker=side('Survived', (4, 16), s_repl), mutato=side('Killed', m_start, m_repl))

    def test_identical_pair_runs_once_family_pair_runs_both(self):
        self.assertEqual([c['side'] for c in groundtruth.cases([self.rec(';', '/* removed */')], 'auto')], ['mutato'])
        self.assertEqual([c['side'] for c in groundtruth.cases([self.rec('a - 1', 'a * 1')], 'auto')],
                         ['mutato', 'stryker'])
        self.assertEqual([c['side'] for c in groundtruth.cases([self.rec('a - 1', 'a - 1')], 'stryker')], ['stryker'])

    def test_whitespace_only_difference_is_still_one_mutant(self):
        self.assertEqual([c['side'] for c in groundtruth.cases([self.rec('a !=0\n   || b', 'a != 0 || b')], 'auto')],
                         ['mutato'])


class GroundTruthRun(Fixture):
    """End to end against a throwaway git repo whose 'suite' is a shell one-liner."""

    def setUp(self):
        super().setUp()
        self.repo = os.path.join(self.dir, 'repo')
        os.makedirs(os.path.join(self.repo, 'src'))
        self.file = os.path.join(self.repo, 'src', 'C.cs')
        with open(self.file, 'w') as f:
            f.write(SRC)
        for cmd in (['git', 'init', '-q'], ['git', 'add', '.'],
                    ['git', '-c', 'user.name=t', '-c', 'user.email=t@t', 'commit', '-qm', 'x']):
            subprocess.run(cmd, cwd=self.repo, check=True)
        side = lambda st, r, orig, start, end: dict(status=st, start=start, end=end, replacement=r, original=orig)
        self.dis = self.dump('dis.json', [
            dict(key='a', file='src/C.cs', family='arithmetic',
                 stryker=side('Survived', 'a - 1', 'a + 1', [4, 16], [4, 21]),
                 mutato=side('Killed', 'a - 1', 'a + 1', [4, 16], [4, 21])),
            dict(key='b', file='src/C.cs', family='statement',
                 stryker=side('Killed', ';', 'Log();', [3, 20], [3, 26]),
                 mutato=side('Survived', '/* removed */', 'Log();', [3, 20], [3, 26]))])
        self.log = os.path.join(self.dir, 'gt.jsonl')
        # "Suite": fails if the arithmetic mutant is present, passes otherwise.
        self.test_cmd = "! grep -q 'a - 1' src/C.cs"

    def gt(self, *extra):
        out = io.StringIO()
        with redirect_stdout(out), redirect_stderr(io.StringIO()):
            rc = groundtruth.main([self.dis, '--repo', self.repo, '--test-cmd', self.test_cmd,
                                   '--log', self.log, *extra])
        return rc, out.getvalue()

    def records(self):
        return [json.loads(l) for l in slurp(self.log).splitlines()]

    def test_verdicts_logged_and_tree_restored(self):
        rc, out = self.gt()
        self.assertEqual(rc, 0)
        self.assertEqual([(r['key'], r['truth']) for r in self.records()], [('a', 'Killed'), ('b', 'Survived')])
        self.assertEqual(slurp(self.file), SRC)
        self.assertIn('| mutato | Survived/Killed | mutato right | 1 |', out)
        self.assertIn('| mutato | Killed/Survived | mutato right | 1 |', out)

    def test_resumes_from_the_log(self):
        self.gt('--limit', '1')
        self.assertEqual(len(self.records()), 1)
        self.gt()
        self.assertEqual([r['key'] for r in self.records()], ['a', 'b'])

    def test_refuses_a_dirty_tree(self):
        with open(self.file, 'a') as f:
            f.write('// edit\n')
        rc, _ = self.gt()
        self.assertEqual(rc, 2)
        self.assertFalse(os.path.exists(self.log))

    def test_restores_a_file_an_interrupted_run_left_patched(self):
        tree = groundtruth.Tree(self.log + '.inflight')
        tree.patch(self.file, SRC, SRC.replace('a + 1', 'a - 1'))   # then "crash"
        rc, _ = self.gt()
        self.assertEqual(rc, 0)
        self.assertEqual(slurp(self.file), SRC)
        self.assertFalse(os.path.exists(self.log + '.inflight'))

    def test_build_failure_is_a_compile_error_and_regeneration_is_caught(self):
        rc, _ = self.gt('--build-cmd', "echo 'C.cs(4,16): error CS0019: nope'; false")
        self.assertEqual({r['truth'] for r in self.records()}, {'CompileError'})
        os.remove(self.log)
        rc, _ = self.gt('--build-cmd', 'git checkout -- src/C.cs')   # a generator rewriting the file
        self.assertEqual({r['truth'] for r in self.records()}, {'Regenerated'})
        self.assertEqual(slurp(self.file), SRC)

    def test_hang_is_a_timeout(self):
        self.test_cmd = 'sleep 30'
        self.gt('--timeout', '1', '--limit', '1')
        self.assertEqual(self.records()[0]['truth'], 'Timeout')

    def test_source_mismatch_is_reported_not_applied(self):
        with open(self.dis) as f:
            d = json.load(f)
        d[0]['mutato']['original'] = d[0]['stryker']['original'] = 'b + 2'
        with open(self.dis, 'w') as f:
            json.dump(d, f)
        self.gt('--limit', '1')
        self.assertEqual(self.records()[0]['truth'], 'SourceMismatch')


class PerfTraceTests(Fixture):
    LINES = [
        {'ev': 'trace', 'schema': 1},
        {'ev': 'start', 'ms': 0, 'name': 'mutato.run', 'span': 'r', 'tags': {'lanes': 4, 'requested_host': 'auto', 'version': '1'}},
        {'ev': 'start', 'ms': 0, 'name': 'mutato.phase', 'span': 'b', 'parent': 'r', 'tags': {'phase': 'build'}},
        {'ev': 'stop', 'ms': 2000, 'span': 'b', 'dur_ms': 2000, 'tags': {'phase': 'build', 'mutants': 9}},
        {'ev': 'point', 'ms': 2100, 'name': 'run.config', 'parent': 'r',
         'tags': {'effective_host': 'mtp', 'warm_mutants': 7}},
        {'ev': 'point', 'ms': 2200, 'name': 'host.fallback', 'parent': 'r',
         'tags': {'stage': 'discovery', 'from': 'tunit-direct', 'to': 'mtp', 'reason': 'hooks'}},
        {'ev': 'start', 'ms': 3000, 'name': 'mutato.phase', 'span': 'c', 'parent': 'r', 'tags': {'phase': 'cold'}},
        {'ev': 'start', 'ms': 3000, 'name': 'mutato.phase', 'span': 'w', 'parent': 'r', 'tags': {'phase': 'warm'}},
        {'ev': 'start', 'ms': 3100, 'name': 'mutato.warm.mutant', 'span': 'm', 'parent': 'w',
         'tags': {'id': 5, 'sweep': 'scoring'}},
        {'ev': 'stop', 'ms': 3200, 'span': 'm', 'dur_ms': 100,
         'tags': {'id': 5, 'sweep': 'scoring', 'status': 'Killed', 'decision': 'res', 'elapsed_ms': 100}},
        {'ev': 'start', 'ms': 3100, 'name': 'mutato.warm.run', 'span': 'x', 'parent': 'm', 'tags': {}},
        {'ev': 'stop', 'ms': 3200, 'span': 'x', 'dur_ms': 100, 'tags': {'run_ms': 90, 'test_ms': 60}},
        {'ev': 'stop', 'ms': 8000, 'span': 'w', 'dur_ms': 5000, 'tags': {'phase': 'warm'}},
        {'ev': 'stop', 'ms': 11000, 'span': 'c', 'dur_ms': 8000, 'tags': {'phase': 'cold'}},
        {'ev': 'start', 'ms': 11000, 'name': 'mutato.cold.mutant', 'span': 'hung', 'parent': 'c', 'tags': {'id': 6}},
        {'ev': 'stop', 'ms': 12000, 'span': 'r', 'dur_ms': 12000,
         'tags': {'lanes': 4, 'requested_host': 'auto', 'version': '1', 'exit_code': 0, 'score': 50.0,
                  'respawns': 1, 'cold_runs': 2, 'hard_kills': 3}},
    ]

    def trace(self, truncated=False):
        path = os.path.join(self.dir, 'x.trace.jsonl')
        with open(path, 'w') as f:
            for line in self.LINES:
                f.write(json.dumps(line) + '\n')
            if truncated:
                f.write('{"ev":"sto')
        return path

    def test_a_row_comes_from_the_trace(self):
        r = perf_table.parse_trace(self.trace())
        self.assertEqual((r['build'], r['warm'], r['cold'], r['tail'], r['wall']), (2, 5, 8, 3, 12))
        self.assertEqual((r['lanes'], r['respawns'], r['mutants'], r['cold_runs'], r['hard_kills'], r['score']),
                         (4, 1, 7, 2, 3, 50.0))
        self.assertEqual(r['host'], 'mtp')
        self.assertEqual(r['fallbacks'][0]['reason'], 'hooks')

    def test_a_span_that_never_stopped_is_reported_in_flight(self):
        self.assertEqual(perf_table.parse_trace(self.trace())['unterminated'], ['mutato.cold.mutant'])

    def test_a_partial_last_line_is_skipped(self):
        self.assertEqual(len(perf_table.read_trace(self.trace(truncated=True))[0]), 7)

    def test_the_phase_table_prints(self):
        out = io.StringIO()
        with redirect_stdout(out):
            perf_table.show_trace(self.trace())
        text = out.getvalue()
        self.assertIn('build', text)
        self.assertIn('host fallback at discovery', text)
        self.assertIn('in the worker 0 s (tests report 0 s), dispatch 0 s, no reply 0 s (0 runs)', text)
        self.assertIn('in flight when the trace ends: mutato.cold.mutant 1', text)

    def test_an_unfinished_wrapper_span_still_prints(self):
        extra = {'ev': 'start', 'ms': 500, 'name': 'mutato.build.wrapper', 'span': 'cw', 'parent': 'b',
                 'tags': {'assembly': 'Lib', 'instrumented': True, 'parse_ms': 4.0}}
        self.LINES = self.LINES + [extra]
        out = io.StringIO()
        with redirect_stdout(out):
            perf_table.show_trace(self.trace())
        self.assertNotIn('instrumented Lib', out.getvalue())

    def test_warm_verdicts_come_from_the_scoring_sweep(self):
        self.assertEqual(perf_table.trace_verdicts(self.trace()), {5: ('Killed', 'res', 100)})

    def test_a_table_row_prefers_the_trace(self):
        self.trace()
        for name, text in (('x.log', 'build 99.0s'), ('x.time', 'Elapsed (wall clock) time (h:mm:ss or m:ss): 0:13\n')):
            with open(os.path.join(self.dir, name), 'w') as f:
                f.write(text)
        out = io.StringIO()
        with redirect_stdout(out):
            perf_table.table(self.dir, 'x')
        row = out.getvalue().splitlines()[1]
        self.assertNotIn('99.0', row)
        self.assertIn('13.0', row)

    def test_flips_read_the_reports_of_runs_with_or_without_a_trace(self):
        self.dump('a.json', report('a.cs', [mutant('1', 1, 1, 1, 2, 'Equality', '<', 'Killed')]))
        self.dump('b.json', report('a.cs', [mutant('77', 1, 1, 1, 2, 'Equality', '<', 'Survived')]))
        out = io.StringIO()
        with redirect_stdout(out):
            perf_table.show_flips(self.dir, 'a', 'b')
        self.assertIn('1 of 1 verdicts differ', out.getvalue())


class PerfTableTests(unittest.TestCase):
    def test_a_summary_row_with_every_phase(self):
        log = """[ 1.0]   score     87.3% covered
[ 1.0]   phases    build        2.9s  x
[ 1.0]             coverage     7.0s  x
[ 1.0]             warm       150.0s  x
[ 1.0]             cold         0.5s  x
[ 1.0]   hangs     343 hard-killed
[ 1.0]   workers   15 warm lanes · 350 respawns · 1884 mutants @ ~427 ms · 112 cold
"""
        timing = """User time (seconds): 2000.5
System time (seconds): 224.5
Elapsed (wall clock) time (h:mm:ss or m:ss): 2:40.70
Exit status: 2
"""
        r = perf_table.parse_run(log, timing)
        self.assertEqual((r['rc'], r['wall'], r['cpu']), (2, 160.7, 2225.0))
        self.assertEqual((r['build'], r['warm'], r['cold']), (2.9, 150.0, 0.5))
        self.assertEqual((r['lanes'], r['respawns'], r['mutants'], r['cold_runs']), (15, 350, 1884, 112))
        self.assertEqual((r['hard_kills'], r['score']), (343, 87.3))

    def test_a_run_that_never_reached_the_summary_has_no_numbers(self):
        r = perf_table.parse_run('BUILD FAILED', 'Exit status: 1\n')
        self.assertEqual((r['rc'], r['wall'], r['warm'], r['score']), (1, None, None, None))

    def test_verdict_rows_survive_a_symbol_holding_a_separator(self):
        rows = perf_table.parse_verdicts([
            '1|Killed|res|1|1|Op|a.cs:1:1|Sym|0|1500|25\n',
            '2|Survived|res|3|0|Op|a.cs:2:1|a|b|0|1500|40\n',
            'the rest of a symbol with a newline in it\n',
        ])
        self.assertEqual(rows, {1: ('Killed', 'res', 25), 2: ('Survived', 'res', 40)})

    def test_flips_count_only_mutants_scored_in_both_runs(self):
        a = {1: ('Killed', 'hard-kill', 1), 2: ('Killed', 'res', 1), 3: ('Survived', 'res', 1)}
        b = {1: ('Survived', 'res', 1), 2: ('Killed', 'res', 1)}
        self.assertEqual(perf_table.flips(a, b), {('Killed', 'Survived'): 1})


if __name__ == '__main__':
    unittest.main()
