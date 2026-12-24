using System.Text.Json.Nodes;

namespace Cli.Tests;

/// <summary>
/// A run whose every warm run was hard-killed with no test running gives no score, and nothing it writes for another
/// program gives one either: the Stryker JSON, a detached run's results and its status.
/// </summary>
public class NoScoreOutputsTests
{
    private static readonly string NoScore = RunSummary.SystemicNoteFor(2);

    readonly string dir = Directory.CreateTempSubdirectory("mutato-no-score-").FullName;

    [After(Test)]
    public void DeleteDir() => Directory.Delete(dir, recursive: true);

    [Test]
    public async Task The_json_report_leaves_a_viewer_nothing_to_score_and_keeps_each_verdict()
    {
        var report = JsonNode.Parse(ReportSchema.BuildReport(Stuck(), noScore: NoScore))!;
        var mutants = report["files"]!.AsObject().SelectMany(f => f.Value!["mutants"]!.AsArray()).ToList();

        await Assert.That(mutants.Select(m => m!["status"]!.GetValue<string>()))
            .IsEquivalentTo(["Ignored", "Ignored", "Ignored", "Pending"]);
        await Assert.That(mutants.Take(3).Select(m => m!["statusReason"]!.GetValue<string>())).IsEquivalentTo([
            "no score: Killed; warm lane: hard-killed", "no score: Killed; warm lane: hard-killed",
            "no score: NoCoverage",
        ]);
        await Assert.That(report["config"]!["noScore"]!.GetValue<string>()).IsEqualTo(NoScore);

        // A run that gives a score is unchanged.
        var scored = JsonNode.Parse(ReportSchema.BuildReport(Stuck()))!;
        await Assert.That(scored["config"]).IsNull();
        await Assert.That(scored["files"]!.AsObject().SelectMany(f => f.Value!["mutants"]!.AsArray())
            .Count(m => m!["status"]!.GetValue<string>() == "Killed")).IsEqualTo(2);
    }

    [Test, NotInParallel("run-reporter")]
    [Arguments(ExitCodes.NoResult, false)]
    [Arguments(ExitCodes.Aborted, true)]
    public async Task A_detached_runs_status_and_results_say_why_there_is_no_score(int exitCode, bool aborted)
    {
        var o = Stuck();
        var runDir = StartedRun();
        using (var reporter = RunReporter.Start(runDir, TimeProvider.System))
        {
            reporter.Enter(RunPhase.Scoring);
            reporter.ReportWritten(Path.Combine(dir, "report.html"));
            reporter.Summary(ExitCodeTests.Summary(o, null) with { SystemicHardKills = 2, Aborted = aborted });
            reporter.WriteResults(RunResults.From(o, o.Catalog, dir, new Dictionary<int, string[]>(),
                new Dictionary<string, double>(), ReportTests.None, [], targetOf: null, "Calc.dll", timeouts: 2,
                aborted, noScore: NoScore));
        }
        DetachedRun.Finish(runDir, exitCode, cancelRequested: aborted, TimeProvider.System);

        var status = RunStore.Read(runDir)!;
        await Assert.That((status.Totals!.Score, status.Totals.NoScore)).IsEqualTo((0, NoScore));
        await Assert.That(status.Outcome!).Contains(NoScore).And.DoesNotContain("score 0%");

        var results = RunResults.Read(runDir)!;
        await Assert.That((results.Totals.Score, results.Totals.NoScore)).IsEqualTo((0, NoScore));
        await Assert.That(results.Totals.Killed).IsEqualTo(2);

        var (page, _) = RunQueries.Survivors(dir, null, TimeProvider.System);
        await Assert.That(RunQueries.Describe(page!).First()).Contains($"{NoScore} — 2 killed").And.DoesNotContain("%");
    }

    private RunOutcome Stuck()
    {
        var file = Path.Combine(dir, "Calc.cs");
        File.WriteAllText(file, "class Calc { int Add(int a, int b) => a + b; }\n");
        var ledger = new VerdictLedger();
        ledger.Record(1, MutantStatus.Killed, inferredReason: "warm lane: hard-killed");
        ledger.Record(2, MutantStatus.Killed, inferredReason: "warm lane: hard-killed");
        ledger.Record(3, MutantStatus.NoCoverage);
        return ledger.Snapshot([.. Enumerable.Range(1, 4).Select(id => new Mutant
            {
                Id = id,
                DeclaringType = "Calc",
                MethodName = "Add",
                Operator = "Arithmetic",
                Symbol = "+ -> -",
                Replacement = $"a - {id}",
                Source = new SourceInfo(file, 1, 39, 1, 44, "class Calc { int Add(int a, int b) => a + b; }"),
            })]);
    }

    private string StartedRun()
    {
        const string id = "20261101-000000-0000";
        var runDir = RunStore.Create(dir, id);
        RunStore.Write(runDir, new RunStatus
        {
            Id = id,
            Phase = RunPhase.Starting,
            Directory = dir,
            Scope = "everything",
            Args = [],
            StartedAt = DateTimeOffset.Now,
        }, TimeProvider.System);
        return runDir;
    }
}
