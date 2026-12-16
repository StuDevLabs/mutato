using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The test classes that reach no mutant. No warm run runs them, so the warm time share never names them, yet the
/// coverage pass and every cold one-shot run them: a test that publishes an app or shells out to a CLI can be most of
/// both. The slow ones holding a large share of the coverage pass are named.
/// </summary>
public class IdleTestsTests
{
    private static readonly Dictionary<string, double> CaseMs = new()
    {
        ["aot"] = 6_300,
        ["parse1"] = 40,
        ["parse2"] = 30,
        ["helpers1"] = 300,
        ["helpers2"] = 250,
        ["mixed-idle"] = 4_000,
        ["mixed-covering"] = 10,
        ["lone"] = 700,
        ["tiny"] = 2,
    };

    private static readonly Dictionary<string, string?> ClassOf = new()
    {
        ["aot"] = "App.Tests.AotTests",
        ["parse1"] = "App.Tests.ParserTests",
        ["parse2"] = "App.Tests.ParserTests",
        ["helpers1"] = "App.Tests.HelperTests",
        ["helpers2"] = "App.Tests.HelperTests",
        ["mixed-idle"] = "App.Tests.MixedTests",
        ["mixed-covering"] = "App.Tests.MixedTests",
        ["lone"] = null, // a host that couldn't say
        ["tiny"] = "App.Tests.TinyTests",
    };

    // "*" is code run outside any test: it names no test.
    private static readonly string[][] Covering =
    [
        ["parse1", "*"],
        ["parse2", "mixed-covering"],
        [],
    ];

    private static IReadOnlyList<IdleTests.Group> Find() =>
        IdleTests.Find(CaseMs, Covering, u => ClassOf.GetValueOrDefault(u));

    [Test]
    public async Task Groups_by_class_the_tests_no_mutant_reaches_slowest_first()
    {
        var groups = Find();

        await Assert.That(string.Join(",", groups.Select(g => g.Class ?? g.Slowest)))
            .IsEqualTo("App.Tests.AotTests,lone,App.Tests.HelperTests,App.Tests.TinyTests");
        await Assert.That(groups[0].Ms).IsEqualTo(6_300);
        await Assert.That(groups[2].Uids).IsEquivalentTo(["helpers1", "helpers2"]);
        await Assert.That(groups[2].Ms).IsEqualTo(550);
        await Assert.That(groups[2].Slowest).IsEqualTo("helpers1");
    }

    [Test]
    public async Task A_class_with_any_test_that_reaches_a_mutant_is_not_idle()
    {
        // MixedTests' idle test is slow, but leaving its class out, or splitting its fixture across two batches, would
        // take the covering test with it.
        await Assert.That(Find().Any(g => g.Class == "App.Tests.MixedTests")).IsFalse();
    }

    [Test]
    public async Task Named_only_when_slow_and_a_large_share_of_the_coverage_pass()
    {
        // A 7.8 s coverage pass: AotTests holds 81%; the lone test (700 ms) and HelperTests (550 ms) under 20%.
        var named = IdleTests.WorthNaming(Find(), suiteWallMs: 7_800, coldRuns: true);
        await Assert.That(named.Select(g => g.Class!)).IsEquivalentTo(["App.Tests.AotTests"]);

        // A 2.5 s pass: HelperTests' 550 ms is 22%, and slow enough; TinyTests is neither.
        var shortPass = IdleTests.WorthNaming(Find(), suiteWallMs: 2_500, coldRuns: true);
        await Assert.That(shortPass.Select(g => g.Class ?? g.Slowest))
            .IsEquivalentTo(["App.Tests.AotTests", "lone", "App.Tests.HelperTests"]);
    }

    [Test]
    public async Task Without_cold_runs_only_a_group_that_costs_the_coverage_pass_whole_seconds_is_named()
    {
        // With no cold one-shot they cost only the coverage pass, once.
        var named = IdleTests.WorthNaming(Find(), suiteWallMs: 2_500, coldRuns: false);
        await Assert.That(named.Select(g => g.Class!)).IsEquivalentTo(["App.Tests.AotTests"]);
        await Assert.That(IdleTests.WorthNaming(Find(), suiteWallMs: 0, coldRuns: true)).IsEmpty();
    }

    [Test]
    public async Task Nothing_idle_and_slow_says_nothing()
    {
        var quick = IdleTests.Find(new Dictionary<string, double> { ["a"] = 5, ["b"] = 400 }, [["a"]],
            _ => "App.Tests.T");
        await Assert.That(IdleTests.Note(quick, 1_000, coldRuns: true, Names())).IsNull();
    }

    [Test]
    public async Task The_note_names_the_class_its_time_and_the_flag_that_leaves_it_out()
    {
        var note = IdleTests.Note(Find(), 7_800, coldRuns: true,
            Names(("aot", "App.Tests.AotTests.PublishProducesNoWarnings")));

        await Assert.That(note).IsEqualTo(string.Join(Environment.NewLine,
            "  slow tests: 81% of the coverage pass is in tests that reach no mutant, yet every cold full-suite run "
            + "runs them too:",
            "     6.30s  App.Tests.AotTests: 1 test; slowest PublishProducesNoWarnings (6.30s)",
            "    a shorter run leaves them out: --exclude-test-class App.Tests.AotTests"));
    }

    [Test]
    public async Task A_test_whose_class_is_unknown_is_named_but_cannot_be_excluded()
    {
        var note = IdleTests.Note(Find(), 2_500, coldRuns: true, Names(("lone", "LoneTest")));

        await Assert.That(note).Contains("yet every cold full-suite run runs them too:");
        await Assert.That(note).Contains("     0.70s  LoneTest");
        await Assert.That(note).Contains(
            "--exclude-test-class App.Tests.AotTests,App.Tests.HelperTests (LoneTest's class wasn't reported");
    }

    private static TestNames Names(params (string Uid, string Name)[] names) =>
        new(names.ToDictionary(n => n.Uid, n => n.Name));
}
