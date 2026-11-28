using System.Text.Json;
using System.Text.Json.Nodes;
using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The reports name their tests (#646). <c>killedBy</c> and <c>coveredBy</c> hold test ids, which on most hosts are opaque
/// hashes, so the Stryker JSON carries a <c>testFiles</c> section naming each test once, and the HTML payload a name table
/// the mutants index into. A name comes from what the host said in the coverage pass, never from parsing an id.
/// </summary>
public class ReportTestNamesTests
{
    readonly string dir = Directory.CreateTempSubdirectory("mutato-report-test-names-").FullName;

    [After(Test)]
    public void Cleanup() => Directory.Delete(dir, recursive: true);

    private static CoverageData Coverage(Dictionary<int, string[]> map, Dictionary<string, string> names,
        Dictionary<string, string>? classes = null) =>
        new(map, new Dictionary<string, double>(), new Dictionary<string, double>())
        {
            Names = new TestNames(names),
            Classes = classes ?? new Dictionary<string, string>(),
        };

    private Mutant Sourced(int id, int line)
    {
        var src = Path.Combine(dir, "Calc.cs");
        if (!File.Exists(src))
        {
            File.WriteAllLines(src, [.. Enumerable.Range(1, 5).Select(_ => "    int Add(int a, int b) => a + b;")]);
        }
        return new Mutant
        {
            Id = id,
            DeclaringType = "Calc",
            MethodName = "Add",
            Operator = "Arithmetic",
            Symbol = "+  ->  -",
            Replacement = "a - b",
            Source = new SourceInfo(src, line, 33, line, 38, "    int Add(int a, int b) => a + b;"),
        };
    }

    [Test]
    public async Task A_test_is_named_by_its_host_with_its_class_where_the_name_leaves_it_out()
    {
        var cov = Coverage([], new Dictionary<string, string>
        {
            // xUnit: the display name is already qualified.
            ["81dc04dffef02640fe9db96ed5f85e66"] = "Cronos.Tests.CronExpressionFacts.Parse(expression: \"* * * * *\")",
            // NUnit and TUnit: the bare method, with the class known from the host.
            ["2c98336806b26e99185ab093df8738a6"] = "Adds(1,2)",
            // TUnit's direct host names a test by its id.
            ["NCalc.Tests.AsyncTests.1.1.ShouldEvaluateArrayParameters.1.1.0"] =
                "NCalc.Tests.AsyncTests.1.1.ShouldEvaluateArrayParameters.1.1.0",
        }, new Dictionary<string, string>
        {
            ["81dc04dffef02640fe9db96ed5f85e66"] = "Cronos.Tests.CronExpressionFacts",
            ["2c98336806b26e99185ab093df8738a6"] = "Calc.Tests.AddTests",
        });

        await Assert.That(cov.ReportNameOf("81dc04dffef02640fe9db96ed5f85e66"))
            .IsEqualTo("Cronos.Tests.CronExpressionFacts.Parse(expression: \"* * * * *\")");
        await Assert.That(cov.ReportNameOf("2c98336806b26e99185ab093df8738a6")).IsEqualTo(
            "Calc.Tests.AddTests.Adds(1,2)");
        await Assert.That(cov.ReportNameOf("NCalc.Tests.AsyncTests.1.1.ShouldEvaluateArrayParameters.1.1.0"))
            .IsEqualTo("NCalc.Tests.AsyncTests.ShouldEvaluateArrayParameters");
        // A test the host never named keeps its id: there is nothing to read a name from.
        await Assert.That(cov.ReportNameOf("844c522887fc33973df945513c592e5a")).IsEqualTo(
            "844c522887fc33973df945513c592e5a");
    }

    [Test]
    public async Task The_reports_list_every_test_once_and_no_marker()
    {
        var cov = Coverage(
            new Dictionary<int, string[]> { [1] = ["a", CoverageMap.Sentinel], [2] = ["a", "b"] },
            new Dictionary<string, string> { ["a"] = "T.A", ["b"] = "T.B", ["c"] = "T.C" });

        // "c" ran but covers nothing; "k" killed a mutant without a name, as a test missing from the pass would.
        var tests = cov.TestsForReport(["k", "a"]);
        await Assert.That(tests.Select(t => t.Id)).IsEquivalentTo(["a", "b", "c", "k"]);
        await Assert.That(tests.Single(t => t.Id == "b").Name).IsEqualTo("T.B");

        // With several suites, the ids are the suite-led ones killedBy and coveredBy use; the names stay the test's.
        var named = cov.TestsForReport([], "Calc.Tests");
        await Assert.That(named.Select(t => t.Id)).Contains("Calc.Tests: a");
        await Assert.That(named.Single(t => t.Id == "Calc.Tests: a").Name).IsEqualTo("T.A");
    }

    [Test]
    public async Task The_stryker_json_names_every_test_its_mutants_refer_to_in_testFiles()
    {
        var catalog = new[] { Sourced(1, 1), Sourced(2, 2) };
        var ledger = new VerdictLedger();
        ledger.Record(1, MutantStatus.Killed, killedBy: "h1", reason: "warm lane: h1 failed");
        ledger.Record(2, MutantStatus.Survived);
        var coveredBy = new Dictionary<int, string[]> { [1] = ["h1", "h2"], [2] = ["h2"] };
        var tests = new ReportTests(new Dictionary<string, IReadOnlyList<ReportTest>>
        {
            ["Calc.Tests"] = [new("h1", "Calc.Tests.AddTests.Adds"), new("h2", "Calc.Tests.AddTests.Zero")],
        });

        var json = JsonNode.Parse(
            ReportSchema.BuildReport(ledger.Snapshot(catalog), coveredBy: coveredBy, tests: tests))!;

        var named = json["testFiles"]!["Calc.Tests"]!["tests"]!.AsArray()
            .ToDictionary(t => t!["id"]!.GetValue<string>(), t => t!["name"]!.GetValue<string>());
        await Assert.That(named["h1"]).IsEqualTo("Calc.Tests.AddTests.Adds");
        var mutants = json["files"]!.AsObject().SelectMany(f => f.Value!["mutants"]!.AsArray()).ToList();
        var referred = mutants.SelectMany(
                m => (m!["killedBy"]?.AsArray() ?? []).Concat(m["coveredBy"]?.AsArray() ?? []))
            .Select(t => t!.GetValue<string>()).ToHashSet();
        await Assert.That(referred.All(named.ContainsKey)).IsTrue();
        // Ids stay ids: the names live in testFiles, once.
        await Assert.That(mutants[0]!["killedBy"]![0]!.GetValue<string>()).IsEqualTo("h1");

        // A report with no tests to name has no testFiles, as before.
        var bare = JsonNode.Parse(ReportSchema.BuildReport(ledger.Snapshot(catalog)))!;
        await Assert.That(bare["testFiles"]).IsNull();
    }

    [Test]
    public async Task The_html_names_the_killer_of_a_kill_and_the_covering_tests_of_a_survivor()
    {
        var catalog = new[] { Sourced(1, 1), Sourced(2, 2), Sourced(3, 3) };
        var ledger = new VerdictLedger();
        ledger.Record(1, MutantStatus.Killed, killedBy: "h1");
        ledger.Record(2, MutantStatus.Survived);
        ledger.Record(3, MutantStatus.Killed, killedBy: "unnamed.1.1.Test.1.1.0");
        var coveredBy = new Dictionary<int, string[]> { [1] = ["h1", "h2"], [2] = ["h2", "h1"], [3] = ["h2"] };
        var tests = new ReportTests(new Dictionary<string, IReadOnlyList<ReportTest>>
        {
            ["Calc.Tests"] = [new("h1", "Calc.Tests.AddTests.Adds"), new("h2", "Calc.Tests.AddTests.Zero")],
        });

        using var doc = Payload(HtmlReport.Render(ledger.Snapshot(catalog), "Calc.dll", coveredBy, tests: tests));

        var names = doc.RootElement.GetProperty("testNames").EnumerateArray().Select(n => n.GetString()!).ToList();
        var mutants = doc.RootElement.GetProperty("files")[0].GetProperty("mutants").EnumerateArray()
            .ToDictionary(m => m.GetProperty("id").GetInt32());
        await Assert.That(names[mutants[1].GetProperty("killedBy").GetInt32()]).IsEqualTo("Calc.Tests.AddTests.Adds");
        await Assert.That(mutants[2].GetProperty("coveredBy").EnumerateArray().Select(i => names[i.GetInt32()]))
            .IsEquivalentTo(["Calc.Tests.AddTests.Zero", "Calc.Tests.AddTests.Adds"]);
        // A killer no suite named still reads without TUnit's index segments.
        await Assert.That(names[mutants[3].GetProperty("killedBy").GetInt32()]).IsEqualTo("unnamed.Test");
        // Each name once, however many mutants name it.
        await Assert.That(names.Distinct().Count()).IsEqualTo(names.Count);
    }

    [Test]
    public async Task With_several_suites_the_html_names_a_test_with_its_suite()
    {
        var tests = new ReportTests(new Dictionary<string, IReadOnlyList<ReportTest>>
        {
            ["A.Tests"] = [new("A.Tests: h1", "A.Tests.One")],
            ["B.Tests"] = [new("B.Tests: h1", "B.Tests.One")],
        });

        await Assert.That(tests.NameOf("A.Tests: h1")).IsEqualTo("A.Tests: A.Tests.One");
        await Assert.That(tests.NameOf("B.Tests: h1")).IsEqualTo("B.Tests: B.Tests.One");
    }

    [Test]
    public async Task A_killer_name_two_tests_share_resolves_to_the_one_covering_the_mutant()
    {
        // NCalc run 3 (#646): TUnit's display name is the bare method, and AsyncTests and EvaluationTests both have a
        // ShouldEvaluateArrayParameters, so the history's killer meant two uids and 50 reused kills named no test.
        var names = new TestNames(new Dictionary<string, string>
        {
            ["NCalc.Tests.AsyncTests.1.1.ShouldEvaluateArrayParameters.1.1.0"] = "ShouldEvaluateArrayParameters",
            ["NCalc.Tests.EvaluationTests.1.1.ShouldEvaluateArrayParameters.1.1.0"] = "ShouldEvaluateArrayParameters",
        });
        var hash = RunHistory.NameHash("ShouldEvaluateArrayParameters");

        await Assert.That(names.Resolve(
                hash,
                ["x", "NCalc.Tests.EvaluationTests.1.1.ShouldEvaluateArrayParameters.1.1.0"]))
            .IsEquivalentTo(["NCalc.Tests.EvaluationTests.1.1.ShouldEvaluateArrayParameters.1.1.0"]);
        // Covered by neither, or by both: still both, and the reused kill names neither.
        await Assert.That(names.Resolve(hash, ["x"])).Count().IsEqualTo(2);
        await Assert.That(names.Resolve(hash, null)).Count().IsEqualTo(2);
        await Assert.That(names.Resolve(hash, names.Uids)).Count().IsEqualTo(2);
    }

    private static JsonDocument Payload(string html)
    {
        const string marker = "window.REPORT=";
        int start = html.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        int end = html.IndexOf(";</script>", start, StringComparison.Ordinal);
        return JsonDocument.Parse(html[start..end]);
    }
}
