using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// Which tests the warm sweep's predicted time goes to (#573). A test costs its measured baseline once for every
/// mutant it covers, so a fuzz test covering a parser's every mutant can be most of a run, and the run should say so
/// after the coverage pass, not leave it to be found by stack-sampling a worker (CsvHelper's FuzzTests, Markdig's
/// nesting stress test).
/// <para>
/// Ranked by class, the unit <c>--exclude-test-class</c> takes: on CsvHelper no single test holds more than 5% of the
/// warm time, because each seeded theory row is its own test, while two classes of them hold 76%. Named only when the
/// class is SLOW as well as large: Scriban's <c>TestParser</c> holds a third of its warm time at 2.5 ms a run, and is
/// the suite doing its job, not a test to leave out.
/// </para>
/// </summary>
public class WarmTimeShareTests
{
    private static readonly Dictionary<string, double> CaseMs = new()
    {
        ["fuzz1"] = 1_000,
        ["fuzz2"] = 1_000,
        ["stress"] = 500,
        ["quick1"] = 1,
        ["quick2"] = 1,
    };

    private static readonly Dictionary<string, string?> ClassOf = new()
    {
        ["fuzz1"] = "Csv.Tests.FuzzTests",
        ["fuzz2"] = "Csv.Tests.FuzzTests",
        ["stress"] = null, // a host that couldn't say
        ["quick1"] = "Csv.Tests.QuickTests",
        ["quick2"] = "Csv.Tests.QuickTests",
    };

    // fuzz1 covers 3 mutants (3 s), fuzz2 2 (2 s), stress 2 (1 s), the quick tests 4 between them (4 ms).
    private static readonly string[][] Covering =
    [
        ["quick1", "fuzz1"],
        ["quick1", "fuzz1", "fuzz2", "stress"],
        ["quick2", "fuzz1", "fuzz2", "stress"],
        ["quick2"],
    ];

    private static IReadOnlyList<WarmTimeShare.Group> Top(double perTestMs = 0) =>
        WarmTimeShare.Top(Covering, CaseMs, perTestMs, u => ClassOf.GetValueOrDefault(u));

    [Test]
    public async Task Ranks_classes_by_their_tests_baselines_times_the_mutants_they_cover()
    {
        var top = Top();

        // 5000, 1000 and 4 of 6004 predicted ms.
        await Assert.That(top[0].Class).IsEqualTo("Csv.Tests.FuzzTests");
        await Assert.That(top[0].Tests).IsEqualTo(2);
        await Assert.That(top[0].Share).IsBetween(0.832, 0.833);
        await Assert.That(top[1].Share).IsBetween(0.166, 0.167);
        await Assert.That(top[2].Class).IsEqualTo("Csv.Tests.QuickTests");
        await Assert.That(top.Count).IsEqualTo(3);
    }

    [Test]
    public async Task A_group_s_run_cost_is_its_time_over_the_mutants_its_tests_cover()
    {
        var top = Top();

        // FuzzTests: 5000 ms over 5 covering runs. QuickTests: 4 ms over 4.
        await Assert.That(top[0].RunMs).IsEqualTo(1_000);
        await Assert.That(top[2].RunMs).IsEqualTo(1);
    }

    [Test]
    public async Task Each_class_names_its_costliest_test()
    {
        var fuzz = Top()[0];

        await Assert.That(fuzz.Costliest).IsEqualTo("fuzz1");
        await Assert.That(fuzz.CostliestMs).IsEqualTo(1_000);
        await Assert.That(fuzz.CostliestMutants).IsEqualTo(3);
    }

    [Test]
    public async Task A_test_whose_class_is_unknown_ranks_on_its_own()
    {
        var stress = Top()[1];

        await Assert.That(stress.Class).IsNull();
        await Assert.That(stress.Costliest).IsEqualTo("stress");
        await Assert.That(stress.Tests).IsEqualTo(1);
    }

    [Test]
    public async Task The_share_is_of_the_whole_prediction_dispatch_included()
    {
        // 11 covering-test runs at 1000 ms of dispatch each.
        var top = Top(perTestMs: 1_000);

        // 5000 of 6004 + 11000.
        await Assert.That(top[0].Share).IsBetween(0.294, 0.295);
    }

    [Test]
    public async Task Unmeasured_tests_are_never_named()
    {
        var top = WarmTimeShare.Top([["unmeasured"], ["unmeasured", "quick1"]], CaseMs, perTestMs: 5, _ => null);

        await Assert.That(top.Select(t => t.Costliest)).IsEquivalentTo(new[] { "quick1" });
    }

    [Test]
    public async Task Nothing_to_rank_names_nothing()
    {
        await Assert.That(WarmTimeShare.Top([], CaseMs, perTestMs: 0, _ => null)).IsEmpty();
        await Assert.That(
            WarmTimeShare.Top(Covering, new Dictionary<string, double>(), perTestMs: 0, _ => null)).IsEmpty();
    }

    private static WarmTimeShare.Group G(string cls, double share, double runMs = 2_000) =>
        new(cls, $"{cls}.T", runMs, 1, 1, share, runMs);

    private static string Named(params WarmTimeShare.Group[] ranked) =>
        string.Join(",", WarmTimeShare.WorthNaming(ranked).Select(t => t.Class));

    [Test]
    public async Task Worth_naming_only_when_one_slow_group_holds_a_real_share()
    {
        // Ten slow classes at 10% each: nothing stands out, and a note naming three of them would be noise.
        await Assert.That(Named([.. Enumerable.Range(0, 10).Select(i => G($"C{i}", 0.10))])).IsEqualTo("");

        await Assert.That(Named(G("Fuzz", 0.40), G("Stress", 0.06), G("Tiny", 0.01))).IsEqualTo("Fuzz,Stress");
    }

    [Test]
    public async Task A_large_but_fast_class_is_the_suite_doing_its_job()
    {
        // Scriban: TestParser holds a third of the warm time at 2.5 ms a covering run. Leaving it out would leave
        // the parser untested, so it isn't named, and a slow class behind it still is.
        await Assert.That(Named(G("TestParser", 0.34, runMs: 2.5), G("Rewriter", 0.17, runMs: 1.5))).IsEqualTo("");
        await Assert.That(Named(G("TestParser", 0.34, runMs: 2.5), G("Stress", 0.25), G("Fuzz", 0.10)))
            .IsEqualTo("Stress,Fuzz");
    }

    [Test]
    public async Task At_most_three_are_named()
    {
        await Assert.That(Named(G("A", 0.30), G("B", 0.20), G("C", 0.10), G("D", 0.10))).IsEqualTo("A,B,C");
    }

    [Test]
    public async Task A_class_is_what_the_host_said_else_what_a_qualified_name_reads_as()
    {
        var coverage = new CoverageData(new(), new(), new())
        {
            Names = new TestNames(new Dictionary<string, string>
            {
                ["u-xunit"] = "Lib.Tests.ParserTests.Parses(input: \"a.b\")",
                ["u-nunit"] = "Parses",
            }),
            Classes = new Dictionary<string, string>
            {
                ["u-nested"] = "Markdig.Tests.Stress+Nesting",
                ["u-generic"] = "Lib.Tests.Fixture`1",
            },
        };

        // Spelled the way --exclude-test-class reads them: nesting with a dot, no arity.
        await Assert.That(WarmTimeShare.ClassOf("u-nested", coverage)).IsEqualTo("Markdig.Tests.Stress.Nesting");
        await Assert.That(WarmTimeShare.ClassOf("u-generic", coverage)).IsEqualTo("Lib.Tests.Fixture");
        await Assert.That(WarmTimeShare.ClassOf("u-xunit", coverage)).IsEqualTo("Lib.Tests.ParserTests");
        // TUnit's direct host ids carry the class.
        await Assert.That(WarmTimeShare.ClassOf("Lib.Tests.ParserTests.Parses#0", coverage)).IsEqualTo(
            "Lib.Tests.ParserTests");
        // A bare method name or an opaque uid says nothing.
        await Assert.That(WarmTimeShare.ClassOf("u-nunit", coverage)).IsNull();
        await Assert.That(WarmTimeShare.ClassOf("3f2a9c", coverage)).IsNull();
    }

    [Test]
    public async Task The_note_names_each_class_its_costliest_test_and_the_flag_that_leaves_them_out()
    {
        var names = new TestNames(new Dictionary<string, string>
        {
            ["u1"] = "Csv.Tests.SeparatorStreamTests.StructuredRecords(seed: 3)",
            ["u2"] = "Nesting",
        });
        var top = new List<WarmTimeShare.Group>
        {
            new("Csv.Tests.SeparatorStreamTests", "u1", 9_730, 2_064, 104, 0.50, 3_100),
            new(null, "u2", 450, 300, 1, 0.26, 450),
            new("Csv.Tests.Quick", "u3", 1, 1, 1, 0.01, 1),
        };

        var lines = WarmTimeShare.Note(top, names)!.Split(Environment.NewLine);

        await Assert.That(lines[0]).StartsWith(
            "  slow tests: 76% of the predicted warm time is in tests averaging over 0.1s");
        // The class prefix isn't repeated in the test's name.
        await Assert.That(lines[1]).IsEqualTo(
            "     50%  Csv.Tests.SeparatorStreamTests: 104 tests, 3.10s a run; costliest StructuredRecords(seed: 3) (9.73s × 2064 mutants)");
        await Assert.That(lines[2]).IsEqualTo("     26%  Nesting (0.45s × 300 mutants)");
        await Assert.That(lines[3])
            .IsEqualTo("    a shorter run leaves the named classes out: --exclude-test-class Csv.Tests.SeparatorStreamTests "
                + "(Nesting's class wasn't reported; find it to leave that test out too)");
        await Assert.That(lines.Length).IsEqualTo(4);
    }

    [Test]
    public async Task With_every_class_known_the_flag_leaves_them_all_out()
    {
        var top = new List<WarmTimeShare.Group>
        {
            new("Csv.Tests.SeparatorStreamTests", "u1", 9_730, 2_064, 104, 0.50, 3_100),
            new("Csv.Tests.FuzzTests", "u2", 2_000, 900, 96, 0.26, 2_300),
        };

        var lines = WarmTimeShare.Note(top, new TestNames(new Dictionary<string, string>()))!.Split(
            Environment.NewLine);

        await Assert.That(lines[^1]).IsEqualTo(
            "    a shorter run leaves them out: --exclude-test-class Csv.Tests.SeparatorStreamTests,Csv.Tests.FuzzTests");
    }

    [Test]
    public async Task With_no_class_known_the_note_says_which_flag_to_use()
    {
        var lines = WarmTimeShare.Note(
            [new(null, "u1", 2_000, 10, 1, 0.5, 2_000)],
            new TestNames(new Dictionary<string, string>()))!
            .Split(Environment.NewLine);

        await Assert.That(lines[^1]).IsEqualTo("    a shorter run leaves their classes out with --exclude-test-class");
    }

    [Test]
    public async Task No_note_when_nothing_stands_out() =>
        await Assert.That(WarmTimeShare.Note([G("C", 0.12)], new TestNames(new Dictionary<string, string>()))).IsNull();
}
