using Mutato.HostContract;

namespace Agent.Tests;

public class TestStagePlannerTests
{
    [Test]
    public async Task First_unit_runs_alone_and_slow_tests_are_held_back_from_fast_stages()
    {
        var selected = new (int Index, string Uid)[]
        {
            (10, "KnownKiller"),
            (2, "Fast1"),
            (5, "Fast2"),
            (1, "Fast3"),
            (7, "Fast4"),
            (3, "Fast5"),
            (0, "Slow8s"),
        };

        var stages = TestStagePlanner.Plan(
            selected,
            _ => null,
            uid => uid == "Slow8s" ? 4000.0 : 1.0);

        await Assert.That(stages.Count).IsEqualTo(4);
        await Assert.That(stages[0]).IsEquivalentTo(new[] { 10 });
        await Assert.That(stages[1]).IsEquivalentTo(new[] { 2, 5, 1, 7 });
        await Assert.That(stages[2]).IsEquivalentTo(new[] { 3 });
        await Assert.That(stages[3]).IsEquivalentTo(new[] { 0 });
    }

    [Test]
    public async Task Cases_sharing_a_fixture_or_orderer_group_stay_together_at_their_earliest_priority()
    {
        var selected = new (int Index, string Uid)[]
        {
            (4, "A_second"),
            (2, "FastOther"),
            (1, "A_first"),
            (3, "A_third"),
            (9, "Slow"),
        };

        var stages = TestStagePlanner.Plan(
            selected,
            idx => idx is 1 or 3 or 4 ? "cls:OrderedClass" : null,
            uid => uid == "Slow" ? 2000.0 : 1.0);

        // The ordered/fixture class appears first because A_second is at index 0, and pulls A_first and A_third
        // into the same stage so the class fixture and declared orderer are never split.
        await Assert.That(stages.Count).IsEqualTo(3);
        await Assert.That(stages[0]).IsEquivalentTo(new[] { 4, 1, 3 });
        await Assert.That(stages[1]).IsEquivalentTo(new[] { 2 });
        await Assert.That(stages[2]).IsEquivalentTo(new[] { 9 });
    }

    [Test]
    public async Task Single_group_or_empty_input_produces_at_most_one_stage()
    {
        var empty = TestStagePlanner.Plan([], _ => null, _ => 1.0);
        await Assert.That(empty).IsEmpty();

        var oneGroup = TestStagePlanner.Plan(
            [(3, "T1"), (1, "T2"), (2, "T3")],
            _ => "col:Shared",
            _ => 1.0);
        await Assert.That(oneGroup.Count).IsEqualTo(1);
        await Assert.That(oneGroup[0]).IsEquivalentTo(new[] { 3, 1, 2 });
    }

    [Test]
    public async Task Large_fast_suite_grows_geometrically_in_logarithmic_stages()
    {
        var selected = Enumerable.Range(0, 200).Select(i => (i, $"T{i}")).ToArray();
        var stages = TestStagePlanner.Plan(selected, _ => null, _ => 1.0);

        // 1 + 4 + 16 + 64 + 115 = 200 in 5 stages, preserving priority order across stages.
        await Assert.That(stages.Count).IsEqualTo(5);
        await Assert.That(stages.Select(s => s.Count).ToArray()).IsEquivalentTo(new[] { 1, 4, 16, 64, 115 });
        await Assert.That(stages.SelectMany(s => s).ToArray()).IsEquivalentTo(Enumerable.Range(0, 200).ToArray());
    }

    [Test]
    public async Task Slow_tier_tests_never_mix_into_wide_fast_stages_and_very_slow_tests_run_one_at_a_time()
    {
        var selected = new List<(int Index, string Uid)>();
        for (var i = 0; i < 100; i++)
        {
            selected.Add((i, $"Fast{i}"));
        }

        selected.Add((100, "Med500_A"));
        selected.Add((101, "Med500_B"));
        selected.Add((102, "Slow8s_A"));
        selected.Add((103, "Slow8s_B"));

        var stages = TestStagePlanner.Plan(
            selected,
            _ => null,
            uid => uid.StartsWith("Slow", StringComparison.Ordinal) ? 4000.0
                : uid.StartsWith("Med", StringComparison.Ordinal) ? 500.0
                    : 1.0);

        // Fast stages: 1 + 4 + 16 + 64 + 15 = 100 (zero slow tests mixed in)
        // Medium stage: both 500ms tests (<= 2 * 500ms)
        // Very slow stages: each 4000ms test runs alone
        await Assert.That(stages.Count).IsEqualTo(8);
        await Assert.That(stages[0]).IsEquivalentTo(new[] { 0 });
        await Assert.That(stages[4].Count).IsEqualTo(15);
        await Assert.That(stages[4].All(i => i < 100)).IsTrue();
        await Assert.That(stages[5]).IsEquivalentTo(new[] { 100, 101 });
        await Assert.That(stages[6]).IsEquivalentTo(new[] { 102 });
        await Assert.That(stages[7]).IsEquivalentTo(new[] { 103 });
    }
}
