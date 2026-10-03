#!/usr/bin/env python3
"""Tests for analyse.py over hand-built catalogs. Run: python3 -m unittest scripts/corpus-ab/test_analyse.py"""
import io, json, os, sys, tempfile, unittest
from contextlib import redirect_stdout

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import analyse


def dump(path, obj):
    with open(path, 'w') as f:
        json.dump(obj, f)
    return path


def mk(id, file='src/A.cs', category='Arithmetic', symbol='+ -> -', line=1, col=1, method='M',
       replacement='-', status=None):
    m = {'Id': id, 'DeclaringType': 'Ns.T', 'MethodName': method, 'Category': category, 'Symbol': symbol,
         'Replacement': replacement, 'File': file, 'StartLine': line, 'StartColumn': col,
         'EndLine': line, 'EndColumn': col + 1, 'LineText': 'x = a + b;', 'Data': False}
    if status is not None:
        m['Status'] = status
    return m


class SplitNew(unittest.TestCase):
    def test_new_category_is_everything_the_control_lacks(self):
        A = [mk(1), mk(2, line=2)]
        B = [mk(10), mk(11, line=2), mk(12, category='AssignmentRemoval', symbol='remove field assignment')]
        new, shipped = analyse.split_new(A, B)
        self.assertEqual([m['Id'] for m in new], [12])
        self.assertEqual([m['Id'] for m in shipped], [10, 11])

    def test_extension_of_a_pre_existing_category_is_new_by_identity_not_by_category(self):
        A = [mk(1, category='Linq', symbol='First -> Last')]
        B = [mk(1, category='Linq', symbol='First -> Last'), mk(2, category='Linq', symbol='MaxBy -> MinBy', line=5)]
        new, shipped = analyse.split_new(A, B)
        self.assertEqual([m['Id'] for m in new], [2])

    def test_duplicate_identities_match_as_a_multiset(self):
        A = [mk(1)]
        B = [mk(1), mk(2)]  # same span, category, symbol, replacement
        new, shipped = analyse.split_new(A, B)
        self.assertEqual(len(new), 1)
        self.assertEqual(len(shipped), 1)


class PreExistingCountCheck(unittest.TestCase):
    def test_identical_counts_report_no_changed_file(self):
        A = [mk(1), mk(2, file='src/B.cs')]
        B = [mk(5), mk(6, file='src/B.cs'), mk(7, category='AssignmentRemoval')]
        self.assertEqual(analyse.pre_existing_changes(A, B), [])

    def test_a_reverted_file_shows_every_category_it_lost(self):
        A = [mk(1), mk(2, file='src/B.cs'), mk(3, file='src/B.cs', category='Boolean', symbol='true -> false')]
        B = [mk(5), mk(7, category='AssignmentRemoval')]  # src/B.cs reverted wholesale
        rows = analyse.pre_existing_changes(A, B)
        self.assertEqual(
            [(r.file, r.category, r.a, r.b, r.lost, r.gained) for r in rows],
            [('src/B.cs', 'Arithmetic', 1, 0, 1, 0), ('src/B.cs', 'Boolean', 1, 0, 1, 0)])

    def test_a_flag_extending_an_existing_category_shows_gained_but_not_lost(self):
        A = [mk(1, category='Linq', symbol='First -> Last')]
        B = [mk(1, category='Linq', symbol='First -> Last'), mk(2, category='Linq', symbol='Order -> OrderDescending', line=3)]
        [row] = analyse.pre_existing_changes(A, B)
        self.assertEqual((row.a, row.b, row.lost, row.gained), (1, 2, 0, 1))

    def test_categories_only_in_the_flagged_run_are_not_pre_existing(self):
        A = [mk(1)]
        B = [mk(1), mk(2, file='src/C.cs', category='AssignmentRemoval')]
        self.assertEqual(analyse.pre_existing_changes(A, B), [])


class Rates(unittest.TestCase):
    def test_survival_is_a_share_of_covered(self):
        ms = [mk(1, status='Killed'), mk(2, status='Survived'), mk(3, status='NoCoverage'), mk(4, status='Timeout')]
        r = analyse.rate(ms)
        self.assertEqual((r.total, r.covered, r.survived, r.timeouts), (4, 3, 1, 1))
        self.assertAlmostEqual(r.pct, 100.0 / 3)

    def test_no_covered_mutants_is_nan_not_a_crash(self):
        r = analyse.rate([mk(1, status='NoCoverage')])
        self.assertNotEqual(r.pct, r.pct)


class ControlDiff(unittest.TestCase):
    def test_per_file_per_category_rows_and_the_removed_mutants_keep_their_control_status(self):
        control = [mk(1, status='Survived', category='String', symbol='"x" -> ""'),
                   mk(2, status='Killed', category='BlockRemoval', symbol='remove call', line=4),
                   mk(3, status='Killed')]
        run = [mk(9, status='Killed')]
        d = analyse.diff(control, run)
        self.assertEqual([(r.file, r.category, r.a, r.b) for r in d.changes],
                         [('src/A.cs', 'BlockRemoval', 1, 0), ('src/A.cs', 'String', 1, 0)])
        self.assertEqual(sorted((m['Id'], m['Status']) for m in d.removed), [(1, 'Survived'), (2, 'Killed')])
        self.assertEqual(d.added, [])

    def test_identical_catalogs_diff_to_nothing(self):
        d = analyse.diff([mk(1), mk(2, line=2)], [mk(7), mk(8, line=2)])
        self.assertEqual((d.changes, d.removed, d.added), ([], [], []))


class Loading(unittest.TestCase):
    def test_statuses_come_from_the_report_by_id_and_unscored_runs_are_pending(self):
        with tempfile.TemporaryDirectory() as d:
            cat = os.path.join(d, 'c.json'); rep = os.path.join(d, 'r.json')
            dump(cat, [mk(1), mk(2, line=2)])
            dump(rep, {'files': {'src/A.cs': {'mutants': [{'id': '1', 'status': 'Survived'}]}}})
            self.assertEqual([m['Status'] for m in analyse.load(cat, rep)], ['Survived', 'Pending'])
            self.assertEqual([m['Status'] for m in analyse.load(cat)], ['Pending', 'Pending'])


class EndToEnd(unittest.TestCase):
    def run_cli(self, *argv):
        out = io.StringIO()
        with redirect_stdout(out):
            code = analyse.main(list(argv))
        return code, out.getvalue()

    def write(self, d, name, obj):
        return dump(os.path.join(d, name), obj)

    def test_flag_mode_passes_reports_both_sets_and_lists_survivors(self):
        with tempfile.TemporaryDirectory() as d:
            a = self.write(d, 'A.json', [mk(1)])
            b = self.write(d, 'B.json', [mk(10), mk(11, category='AssignmentRemoval', symbol='remove field assignment',
                                                    method='Init', replacement='', line=7)])
            r = self.write(d, 'R.json', {'files': {'src/A.cs': {'mutants': [
                {'id': '10', 'status': 'Killed'}, {'id': '11', 'status': 'Survived'}]}}})
            tsv = os.path.join(d, 'survivors.tsv')
            code, out = self.run_cli('flag', a, b, r, '--survivors-tsv', tsv)
            self.assertEqual(code, 0)
            self.assertIn('PASS', out)
            self.assertIn('AssignmentRemoval', out)
            self.assertIn('T.Init', out)
            self.assertIn('/* removed */', out)
            with open(tsv) as f:
                self.assertEqual(len(f.read().splitlines()), 2)  # header + one survivor

    def test_flag_mode_fails_on_a_reverted_file(self):
        with tempfile.TemporaryDirectory() as d:
            a = self.write(d, 'A.json', [mk(1), mk(2, file='src/B.cs')])
            b = self.write(d, 'B.json', [mk(10)])
            r = self.write(d, 'R.json', {'files': {}})
            code, out = self.run_cli('flag', a, b, r)
            self.assertEqual(code, 1)
            self.assertIn('FAIL', out)
            self.assertIn('B.cs', out)

    def test_diff_mode_lists_removed_survivors_by_category(self):
        with tempfile.TemporaryDirectory() as d:
            ca = self.write(d, 'ca.json', [mk(1, category='String', symbol='"x" -> ""'), mk(2, line=3)])
            cr = self.write(d, 'cr.json', {'files': {'f': {'mutants': [{'id': '1', 'status': 'Survived'}, {'id': '2', 'status': 'Killed'}]}}})
            ra = self.write(d, 'ra.json', [mk(5, line=3)])
            rr = self.write(d, 'rr.json', {'files': {'f': {'mutants': [{'id': '5', 'status': 'Killed'}]}}})
            code, out = self.run_cli('diff', ca, ra, '--control-report', cr, '--run-report', rr)
            self.assertEqual(code, 0)
            self.assertIn('String', out)
            self.assertIn('Survived', out)


if __name__ == '__main__':
    unittest.main()
