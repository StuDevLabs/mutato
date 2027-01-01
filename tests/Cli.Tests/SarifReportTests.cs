using System.Text.Json.Nodes;
using Mutato;

namespace Cli.Tests;

/// <summary>
/// The SARIF log: a result for each test gap and for nothing else, where a code-scanning service looks for it in the
/// repository, under a rule named as the config names the operator.
/// </summary>
public class SarifReportTests
{
    readonly string root = PathCanon.Full(Directory.CreateTempSubdirectory("mutato-sarif-").FullName);

    [After(Test)]
    public void DeleteRoot() => Directory.Delete(root, recursive: true);

    private Mutant At(int id, string file = "src/Calc.cs", int line = 3, int column = 5, string span = "a + b",
        string? replacement = "a - b", string op = "Arithmetic", int lines = 1, bool data = false) => new()
    {
        Id = id,
        DeclaringType = "Calc",
        MethodName = "Add",
        Operator = op,
        Symbol = "+  ->  -",
        Replacement = replacement,
        IsData = data,
        Source = new SourceInfo(Path.Combine(root, file), line, column, line + lines - 1, column + span.Length,
            new string(' ', column - 1) + span + ";"),
    };

    private static RunOutcome Outcome(params (Mutant M, MutantStatus Status)[] mutants) => OutcomeOf(mutants);

    private static RunOutcome OutcomeOf(IReadOnlyList<(Mutant M, MutantStatus Status)> mutants,
        IReadOnlySet<int>? firstTouch = null) => RunOutcome.From([.. mutants.Select(x => x.M)],
        mutants.ToDictionary(x => x.M.Id, x => new Verdict(x.Status, 1, null)), firstTouch);

    private JsonNode Run(RunOutcome outcome, IReadOnlyDictionary<int, string>? handles = null,
        Func<Mutant, string>? targetOf = null, DiffScope? diff = null, bool aborted = false, string? noScore = null)
    {
        var log = JsonNode.Parse(SarifReport.Build(outcome, root, handles, targetOf, diff, aborted, noScore))!;
        return log["runs"]!.AsArray().Single()!;
    }

    private string MessageOf(Mutant m, MutantStatus status) =>
        Run(Outcome((m, status)))["results"]![0]!["message"]!["text"]!.GetValue<string>();

    [Test]
    public async Task A_survivor_is_a_warning_at_its_span_in_the_repository()
    {
        var run = Run(Outcome((At(7, op: "BlockRemoval"), MutantStatus.Survived)),
            new Dictionary<int, string> { [7] = "0123456789ab" }, _ => "Calc.dll");
        var result = run["results"]!.AsArray().Single()!;
        var index = result["ruleIndex"]!.GetValue<int>();

        await Assert.That(run["tool"]!["driver"]!["rules"]![index]!["id"]!.GetValue<string>()).IsEqualTo(
            "block-removal");
        result.AsObject().Remove("ruleIndex");
        await Assert.That(result.ToJsonString()).IsEqualTo(JsonNode.Parse(
            """
            {
              "ruleId": "block-removal",
              "level": "warning",
              "message": { "text": "No test fails when `a + b` becomes `a - b`" },
              "locations": [{ "physicalLocation": {
                "artifactLocation": { "uri": "src/Calc.cs", "uriBaseId": "%SRCROOT%" },
                "region": { "startLine": 3, "startColumn": 5, "endLine": 3, "endColumn": 10 }
              } }],
              "partialFingerprints": { "mutantHandle/v1": "0123456789ab" },
              "properties": {
                "status": "Survived", "change": "+  ->  -", "replacement": "a - b", "target": "Calc.dll",
                "handle": "0123456789ab"
              }
            }
            """)!.ToJsonString());
        await Assert.That(run["originalUriBaseIds"]!["%SRCROOT%"]!["uri"]!.GetValue<string>())
            .IsEqualTo(new Uri(root + "/").AbsoluteUri);
    }

    [Test]
    public async Task Only_survivors_and_uncovered_mutants_are_results()
    {
        var run = Run(OutcomeOf([
            (At(1), MutantStatus.Killed), (At(2), MutantStatus.Timeout), (At(3), MutantStatus.Survived),
            (At(4), MutantStatus.NoCoverage), (At(5), MutantStatus.Pending), (At(6), MutantStatus.Survived),
            (At(7, data: true), MutantStatus.Survived),
        ], firstTouch: new HashSet<int> { 6 }) with
        { Disabled = [At(8)] });

        await Assert.That(run["results"]!.AsArray().Select(r => r!["level"]!.GetValue<string>()))
            .IsEquivalentTo(["warning", "note"]);
        var counts = run["properties"]!;
        await Assert.That((counts["survived"]!.GetValue<int>(), counts["noCoverage"]!.GetValue<int>(),
            counts["unverified"]!.GetValue<int>(), counts["ignored"]!.GetValue<int>())).IsEqualTo((1, 1, 1, 1));
    }

    [Test]
    public async Task The_message_says_what_changed_and_whether_a_test_ran_it()
    {
        await Assert.That(MessageOf(At(1, span: "Log()", replacement: ""), MutantStatus.Survived))
            .IsEqualTo("No test fails when `Log()` is removed");
        await Assert.That(MessageOf(At(1), MutantStatus.NoCoverage))
            .IsEqualTo("No test runs this code, so none fails when `a + b` becomes `a - b`");
        // The line text holds only a multi-line span's first line, so the operator's own words stand in.
        await Assert.That(MessageOf(At(1, lines: 2), MutantStatus.Survived))
            .IsEqualTo("No test fails when this code changes: + -> -");
    }

    [Test]
    public async Task Code_that_looks_like_a_link_is_not_one()
    {
        await Assert.That(MessageOf(At(1, span: "on[0](e)", replacement: ""), MutantStatus.Survived))
            .IsEqualTo("No test fails when `on[0] (e)` is removed");
    }

    [Test]
    public async Task Paths_are_escaped_and_a_file_outside_the_repository_keeps_its_absolute_uri()
    {
        var outside = Path.Combine(Path.GetDirectoryName(root)!, "elsewhere", "Gen.cs");
        var locations = Run(Outcome((At(1, "src/C# code/Calc.cs"), MutantStatus.Survived),
                (At(2, outside), MutantStatus.Survived)))["results"]!.AsArray()
            .Select(r => r!["locations"]![0]!["physicalLocation"]!["artifactLocation"]!.ToJsonString());

        await Assert.That(locations).IsEquivalentTo([
            """{"uri":"src/C%23%20code/Calc.cs","uriBaseId":"%SRCROOT%"}""",
            $$"""{"uri":"{{new Uri(outside).AbsoluteUri}}"}""",
        ]);
    }

    [Test]
    public async Task A_run_cut_short_or_with_no_score_did_not_succeed()
    {
        var outcome = Outcome((At(1), MutantStatus.Survived), (At(2), MutantStatus.Pending));

        var whole = Run(outcome);
        await Assert.That(whole["invocations"]![0]!.ToJsonString()).IsEqualTo("""{"executionSuccessful":true}""");

        var aborted = Run(outcome, aborted: true);
        await Assert.That(aborted["invocations"]![0]!["executionSuccessful"]!.GetValue<bool>()).IsFalse();
        await Assert.That(aborted["results"]!.AsArray().Count).IsEqualTo(1);

        var stuck = Run(outcome, noScore: "no score: stuck");
        await Assert.That(stuck["invocations"]![0]!["executionSuccessful"]!.GetValue<bool>()).IsFalse();
        await Assert.That(stuck["results"]!.AsArray()).IsEmpty();
        await Assert.That(stuck["properties"]!["score"]).IsNull();
    }

    [Test]
    public async Task A_since_run_says_what_it_covers()
    {
        var run = Run(RunOutcome.Empty, diff: new DiffScope("origin/main", "0123456789abcdef"));

        await Assert.That(run["results"]!.AsArray()).IsEmpty();
        await Assert.That(run["properties"]!["diff"]!["label"]!.GetValue<string>())
            .IsEqualTo("Changed lines only, since origin/main (01234567)");
    }

    [Test]
    public async Task Every_operator_has_a_rule_whatever_the_run_found()
    {
        var rules = Run(RunOutcome.Empty)["tool"]!["driver"]!["rules"]!.AsArray();

        await Assert.That(rules.Select(r => r!["id"]!.GetValue<string>()))
            .IsEquivalentTo(MutationOperators.Categories.Select(MutationOperators.Name));
    }

    [Test]
    public async Task Paths_are_relative_to_the_checkout_from_a_folder_inside_it()
    {
        var inside = Directory.CreateDirectory(Path.Combine(root, "src", "Calc")).FullName;
        await Assert.That(SarifReport.RootOf(inside)).IsEqualTo(inside);

        Directory.CreateDirectory(Path.Combine(root, ".git"));
        await Assert.That(SarifReport.RootOf(inside)).IsEqualTo(root);
    }
}
