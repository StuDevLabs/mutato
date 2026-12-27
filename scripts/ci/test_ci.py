#!/usr/bin/env python3
"""Tests for the engine-tests workflow's scripts. Run: python3 -m unittest scripts/ci/test_ci.py"""
import json, os, pathlib, re, subprocess, sys, tempfile, unittest

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import engine_shard


class Shards(unittest.TestCase):
    def test_every_class_is_dealt_once(self):
        every, alone = engine_shard.classes(engine_shard.SUITE)
        self.assertGreater(len(every), 50)
        dealt, _ = engine_shard.deal(every, alone, engine_shard.read_times(engine_shard.TIMES), 3)
        self.assertEqual(sorted(every), sorted(c for d in dealt for c in d))

    def test_the_last_shard_excludes_exactly_what_the_others_run(self):
        dealt = [['ATests', 'DTests'], ['BTests'], ['CTests']]
        self.assertEqual('/*/*/(ATests)|(DTests)/*', engine_shard.tree_filter(dealt, 1))
        self.assertEqual('/*/*/(BTests)/*', engine_shard.tree_filter(dealt, 2))
        self.assertEqual('/*/*/(!ATests)&(!BTests)&(!DTests)/*', engine_shard.tree_filter(dealt, 3))

    def test_a_class_that_runs_alone_costs_every_lane(self):
        _, load = engine_shard.deal({'ATests', 'BTests'}, {'ATests'}, {'ATests': 10, 'BTests': 20}, 2)
        self.assertEqual([30, 20], load)

    def test_an_unlisted_class_gets_the_median(self):
        _, load = engine_shard.deal({'ATests', 'BTests', 'CTests', 'NewTests'}, set(),
                                    {'ATests': 1, 'BTests': 5, 'CTests': 90}, 1)
        self.assertEqual([101], load)

    def test_times_are_the_mean_over_runs(self):
        with tempfile.TemporaryDirectory() as d:
            paths = []
            for i, ms in enumerate((1000, 3000)):
                p = pathlib.Path(d, f'{i}.json')
                p.write_text(json.dumps({'groups': [{'tests': [{'className': 'N.ATests', 'durationMs': ms}]}]}))
                paths.append(str(p))
            self.assertEqual({'ATests': 2.0}, engine_shard.class_times(paths))

    def test_the_workflow_shard_list_matches_its_count(self):
        text = pathlib.Path(HERE, '../../.github/workflows/engine-tests.yml').read_text()
        shards = [int(s) for s in re.search(r'^ +shard: \[([\d, ]+)\]', text, re.M)[1].split(',')]
        count = int(re.search(r"ENGINE_SHARDS: .*&& (\d+) \|\| 1", text)[1])
        named = int(re.search(r"format\(', \{0\}/(\d+)'", text)[1])
        self.assertEqual(list(range(1, count + 1)), shards)
        self.assertEqual(count, named)


class Suites(unittest.TestCase):
    def pick(self, *paths):
        out = subprocess.run([os.path.join(HERE, 'suites-to-run.sh')], input='\n'.join(paths), text=True,
                             capture_output=True, check=True).stdout
        return {k for k, v in (line.split('=') for line in out.split()) if v == 'true'}

    def test_picks(self):
        every = {'rewriter', 'fsc', 'agent'}
        for paths, want in [
            (['src/Mutato.Cli/Run/A.cs', 'tests/Cli.Tests/ATests.cs', 'tests/fixtures/F/A.cs', 'README.md'], set()),
            (['src/Mutato.Agent/A.cs'], {'agent'}),
            (['src/Mutato.Xunit2Driver/A.cs'], {'agent'}),
            (['src/Mutato.CscWrapper/Purity/A.cs'], {'rewriter', 'fsc'}),
            (['src/Mutato.FscWrapper/A.fs'], {'fsc'}),
            (['src/Mutato.Cli/A.cs', 'tests/Rewriter.Tests/A.cs'], {'rewriter'}),
            (['src/Shared/EnvKnobs.cs'], every),
            (['src/Mutato.Runtime/MutantContext.cs'], every),
            (['src/Mutato.Brand.New/A.cs'], every),
            (['.github/workflows/engine-tests.yml'], every),
            ([], every),
        ]:
            with self.subTest(paths=paths):
                self.assertEqual(want, self.pick(*paths))


if __name__ == '__main__':
    unittest.main()
