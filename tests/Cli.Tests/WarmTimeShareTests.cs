using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// Which tests the warm sweep's predicted time goes to (#573). A test costs its measured baseline once for every
/// mutant it covers, so a 2 s fuzz test covering a parser's every mutant can be most of a run, and the run should
/// say so after the coverage pass, not leave it to be found by stack-sampling a worker (CsvHelper's FuzzTests,
/// Markdig's nesting stress test).
/// </summary>
public class WarmTimeShareTests
{
    private static readonly Dictionary<string, double> CaseMs = new()
    {
        ["fuzz"] = 2_000,
        ["stress"] = 500,
        ["quick1"] = 1,
        ["quick2"] = 1,
    };

    // fuzz covers 3 mutants (6 s), stress 2 (1 s), the quick tests 4 between them (4 ms).
    private static readonly string[][] Covering =
    [
        ["quick1", "fuzz"],
        ["quick1", "fuzz", "stress"],
        ["quick2", "fuzz", "stress"],
        ["quick2"],
    ];

    [Test]
    public async Task Ranks_tests_by_their_baseline_times_the_mutants_they_cover()
    {
        var top = WarmTimeShare.Top(Covering, CaseMs, perTestMs: 0, count: 2);

        await Assert.That(string.Join(",", top.Select(t => t.Uid))).IsEqualTo("fuzz,stress");
        await Assert.That(top[0].Mutants).IsEqualTo(3);
        await Assert.That(top[0].CaseMs).IsEqualTo(2_000);
        // 6000 of 7004 predicted ms.
        await Assert.That(top[0].Share).IsBetween(0.856, 0.857);
        await Assert.That(top[1].Share).IsBetween(0.142, 0.143);
    }

    [Test]
    public async Task The_share_is_of_the_whole_prediction_dispatch_included()
    {
        // 9 covering-test runs at 1000 ms of dispatch each double-and-then-some the total the shares divide.
        var top = WarmTimeShare.Top(Covering, CaseMs, perTestMs: 1_000, count: 1);

        // 6000 of 7004 + 9000.
        await Assert.That(top[0].Share).IsBetween(0.374, 0.375);
    }

    [Test]
    public async Task Unmeasured_tests_are_never_named()
    {
        var top = WarmTimeShare.Top([["unmeasured"], ["unmeasured", "quick1"]], CaseMs, perTestMs: 5, count: 3);

        await Assert.That(top.Select(t => t.Uid)).IsEquivalentTo(new[] { "quick1" });
    }

    [Test]
    public async Task Nothing_to_rank_names_nothing()
    {
        await Assert.That(WarmTimeShare.Top([], CaseMs, perTestMs: 0, count: 3)).IsEmpty();
        await Assert.That(WarmTimeShare.Top(Covering, new Dictionary<string, double>(), perTestMs: 0, count: 3)).IsEmpty();
    }

    [Test]
    public async Task Worth_naming_only_when_one_test_holds_a_real_share()
    {
        // Ten tests at 10% each: nothing stands out, and a note naming three of them would be noise.
        var even = Enumerable.Range(0, 10).Select(i => new WarmTimeShare.Entry($"t{i}", 10, 1, 0.10)).ToList();
        await Assert.That(WarmTimeShare.WorthNaming(even)).IsEmpty();

        var skewed = new List<WarmTimeShare.Entry>
        {
            new("fuzz", 2_000, 3, 0.40),
            new("stress", 500, 2, 0.06),
            new("quick", 1, 4, 0.01),
        };
        await Assert.That(string.Join(",", WarmTimeShare.WorthNaming(skewed).Select(t => t.Uid))).IsEqualTo("fuzz,stress");
    }

    [Test]
    public async Task Suggests_the_classes_to_exclude_by_the_name_patterns_match()
    {
        var classes = new Dictionary<string, string>
        {
            ["u-fuzz"] = "CsvHelper.Tests.FuzzTests",
            ["u-fuzz2"] = "CsvHelper.Tests.FuzzTests",
            ["u-nested"] = "Markdig.Tests.Stress+Nesting",
            ["u-generic"] = "Lib.Tests.Fixture`1",
        };
        var names = new Dictionary<string, string> { ["u-xunit"] = "Lib.Tests.ParserTests.Parses(input: \"a.b\")" };
        var coverage = new CoverageData(new(), new(), new())
        {
            Names = new TestNames(names),
            Classes = classes,
        };

        // One pattern per class, in the order named; nesting and arity spelled the way --exclude-test-class reads
        // them. A test whose class can't be told (an opaque uid, a bare method name) adds none.
        var pattern = WarmTimeShare.ExcludePattern(
            ["u-fuzz", "u-fuzz2", "u-nested", "u-generic", "u-xunit", "opaque-guid"],
            coverage);

        await Assert.That(pattern)
            .IsEqualTo("CsvHelper.Tests.FuzzTests,Markdig.Tests.Stress.Nesting,Lib.Tests.Fixture,Lib.Tests.ParserTests");
    }

    [Test]
    public async Task The_note_names_each_test_its_cost_and_the_flag_that_leaves_it_out()
    {
        var coverage = new CoverageData(new(), new(), new())
        {
            Names = new TestNames(new Dictionary<string, string> { ["u1"] = "Fuzz(seed: 3)", ["u2"] = "Nesting" }),
            Classes = new Dictionary<string, string> { ["u1"] = "CsvHelper.Tests.FuzzTests", ["u2"] = "Md.Tests.Stress" },
        };
        var top = new List<WarmTimeShare.Entry> { new("u1", 2_000, 210, 0.41), new("u2", 450, 300, 0.23), new("u3", 1, 1, 0.01) };

        var lines = WarmTimeShare.Note(top, coverage)!.Split(Environment.NewLine);

        await Assert.That(lines[0]).StartsWith("  slow tests: 2 test(s) hold 64% of the predicted warm time");
        await Assert.That(lines[1]).IsEqualTo("     41%  Fuzz(seed: 3)  (2.00s × 210 mutants)");
        await Assert.That(lines[2]).IsEqualTo("     23%  Nesting  (0.45s × 300 mutants)");
        await Assert.That(lines[3])
            .IsEqualTo("    a shorter run leaves them out: --exclude-test-class CsvHelper.Tests.FuzzTests,Md.Tests.Stress");
        await Assert.That(lines.Length).IsEqualTo(4);
    }

    [Test]
    public async Task No_note_when_no_test_stands_out()
    {
        var coverage = new CoverageData(new(), new(), new());
        await Assert.That(WarmTimeShare.Note([new("u1", 10, 1, 0.12)], coverage)).IsNull();
    }

    [Test]
    public async Task No_class_to_suggest_reads_null()
    {
        var coverage = new CoverageData(new(), new(), new());
        await Assert.That(WarmTimeShare.ExcludePattern(["opaque-guid"], coverage)).IsNull();
    }
}
