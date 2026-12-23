using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mutato.Cli;
using static Cli.Tests.ExitCodeTests;

namespace Cli.Tests;

/// <summary>A --since run's score covers only the changed lines, and every output that shows it says so and names what
/// it was compared with.</summary>
public class DiffScopeTests
{
    private const string Label = "Changed lines only, since origin/main (1a2b3c4d)";
    private const string InWords = "changed lines only, since origin/main (1a2b3c4d)";

    private static readonly DiffScope Diff = new("origin/main", "1a2b3c4d5e6f70819293a4b5c6d7e8f901234567");

    private static readonly GitHubActionsRun Gh = new(
        StepSummary: "summary.md", RuntimeToken: null, ResultsUrl: null, ServerUrl: "https://github.com",
        Repository: "acme/calc", RunId: "42", Sha: "abc123", Workspace: Path.GetTempPath());

    readonly string dir = Directory.CreateTempSubdirectory("mutato-diff-scope-").FullName;

    [After(Test)]
    public void DeleteDir() => Directory.Delete(dir, recursive: true);

    private static string[] Lines(RunSummary s) => [.. SummaryRenderer.Render(s, color: false)];

    [Test]
    public async Task The_console_summary_names_the_scope_under_the_score()
    {
        var diff = Lines(Summary(Outcome(3, 1), null) with { Diff = Diff });
        var whole = Lines(Summary(Outcome(3, 1), null));

        await Assert.That(diff[1]).IsEqualTo($"  scope     {Label}");
        await Assert.That(whole).DoesNotContain(l => l.Contains("scope", StringComparison.Ordinal));
        await Assert.That(diff.Where((_, i) => i != 1)).IsEquivalentTo(whole);
    }

    [Test]
    public async Task A_diff_that_scored_nothing_shows_no_percentage()
    {
        var line = Lines(Summary(RunOutcome.Empty, 80) with { Diff = Diff })[0];

        await Assert.That(line).IsEqualTo("  score     no scored mutants in the diff");
    }

    [Test]
    public async Task The_job_summary_names_the_scope_at_every_level_of_detail()
    {
        var o = Outcome(3, 1);
        var s = Summary(o, null) with { Diff = Diff };

        string Render(RunSummary summary, long room) =>
            StepSummary.Render(o, summary, "Calc.dll", null, Gh, null, SummaryTip.None, room)!;

        const string scope = "**Changed lines only**, since <code>origin/main</code> (<code>1a2b3c4d</code>)";
        await Assert.That(Render(s, StepSummary.MaxBytes)).Contains(scope);
        await Assert.That(Render(s, 300)).Contains(scope).And.DoesNotContain("<details");
        await Assert.That(Render(Summary(o, null), StepSummary.MaxBytes)).DoesNotContain("Changed lines");
    }

    [Test]
    public async Task The_job_summary_of_an_empty_diff_says_so_and_gives_no_score()
    {
        var disabled = new Mutant
        {
            Id = 1,
            DeclaringType = "Calc",
            MethodName = "Add",
            Operator = "Arithmetic",
            Symbol = "+  ->  -",
            Disabled = "logging only",
        };
        var md = StepSummary.NothingToMutate(Diff, "Calc.csproj", "no .cs or .fs changes", [], Gh, 10_000)!;
        var listed = StepSummary.NothingToMutate(Diff, "Calc.csproj", "only disabled mutants", [disabled], Gh, 10_000)!;
        var tight = StepSummary.NothingToMutate(Diff, "Calc.csproj", "only disabled mutants", [disabled], Gh, 300)!;

        await Assert.That(md).StartsWith("### ⚪ Mutato: nothing to mutate in the diff — Calc.csproj");
        await Assert.That(md).Contains("since <code>origin/main</code>");
        await Assert.That(md).Contains("No mutant ran, so there is no score: no .cs or .fs changes.");
        await Assert.That(md).DoesNotContain("%");
        await Assert.That(listed).Contains("1 ignored mutant").And.Contains("logging only");
        await Assert.That(tight).DoesNotContain("<details");
        await Assert.That(StepSummary.NothingToMutate(Diff, "Calc.csproj", "x", [], Gh, 10)).IsNull();
    }

    [Test]
    public async Task The_json_report_carries_the_scope_in_the_schemas_free_form_config()
    {
        var partial = JsonNode.Parse(ReportSchema.BuildReport(Outcome(3, 1), diff: Diff))!;
        var empty = JsonNode.Parse(
            ReportSchema.BuildReport(RunOutcome.Empty, diff: Diff, nothingToMutate: "no .cs or .fs changes"))!;
        var whole = JsonNode.Parse(ReportSchema.BuildReport(Outcome(3, 1)))!;

        var scope = partial["config"]!["diff"]!;
        await Assert.That(scope["label"]!.GetValue<string>()).IsEqualTo(Label);
        await Assert.That(scope["since"]!.GetValue<string>()).IsEqualTo("origin/main");
        await Assert.That(scope["base"]!.GetValue<string>()).IsEqualTo(Diff.Base);
        await Assert.That(scope["nothingToMutate"]).IsNull();
        await Assert.That(empty["config"]!["diff"]!["nothingToMutate"]!.GetValue<string>())
            .IsEqualTo("no .cs or .fs changes");
        await Assert.That(whole["config"]).IsNull();
    }

    [Test]
    public async Task The_html_report_carries_the_scope()
    {
        using var partial = ScoreSummaryTests.Payload(
            HtmlReport.Render(Outcome(3, 1), "Calc.dll", TimeProvider.System, diff: Diff));
        using var whole = ScoreSummaryTests.Payload(
            HtmlReport.Render(Outcome(3, 1), "Calc.dll", TimeProvider.System));

        var scope = partial.RootElement.GetProperty("diff");
        await Assert.That(scope.GetProperty("title").GetString()).IsEqualTo("Changed lines only");
        await Assert.That(scope.GetProperty("since").GetString()).IsEqualTo("origin/main");
        await Assert.That(scope.GetProperty("base").GetString()).IsEqualTo("1a2b3c4d");
        await Assert.That(whole.RootElement.TryGetProperty("diff", out _)).IsFalse();
    }

    [Test, NotInParallel("run-reporter")]
    public async Task A_detached_runs_status_and_survivors_name_the_scope()
    {
        var o = Outcome(3, 1);
        var runDir = StartedRun();
        using (var reporter = RunReporter.Start(runDir, TimeProvider.System))
        {
            reporter.Summary(Summary(o, null) with { Diff = Diff });
            reporter.WriteResults(new RunResults
            {
                Totals = new ResultTotals { Killed = 3, Survived = 1 },
                Diff = Diff,
            });
        }
        DetachedRun.Finish(runDir, ExitCodes.Completed, cancelRequested: false, TimeProvider.System);

        var status = RunStore.Read(runDir)!;
        await Assert.That(status.Diff).IsEqualTo(Diff);
        await Assert.That(status.Outcome).IsEqualTo(
            $"completed: score 75% (3 killed, 1 survived, 0 with no coverage); {InWords}");
        var (page, _) = RunQueries.Survivors(dir, null, TimeProvider.System);
        await Assert.That(RunQueries.Describe(page!).ElementAt(1)).IsEqualTo($"  {Label}");
        // The label is spelled out for an agent reading the JSON, which has no line of prose to go by.
        using var json = JsonDocument.Parse(
            JsonSerializer.Serialize(page!, RunQueriesJsonContext.Default.SurvivorsPage));
        await Assert.That(json.RootElement.GetProperty("diff").GetProperty("label").GetString()).IsEqualTo(Label);
    }

    [Test, NotInParallel("run-reporter")]
    public async Task A_pass_by_the_excused_miss_shows_beside_the_score_everywhere()
    {
        const string excused = "below break (80%), one miss excused on a diff";
        var o = Outcome(2, 1);
        var s = Summary(o, 80) with { Diff = Diff };

        await Assert.That(Lines(s)[0]).EndsWith($"% · {excused}");
        await Assert.That(StepSummary.Render(o, s, "Calc.dll", null, Gh, null, SummaryTip.None, 10_000)!)
            .StartsWith($"### 🟡 Mutato: 66.7% · {excused} — Calc.dll");
        using var html = ScoreSummaryTests.Payload(HtmlReport.Render(o, "Calc.dll", TimeProvider.System,
            thresholdBreak: 80, diff: Diff, breakExcused: s.BreakExcused));
        await Assert.That(html.RootElement.GetProperty("breakExcused").GetString()).IsEqualTo(excused);
        var json = JsonNode.Parse(ReportSchema.BuildReport(o, diff: Diff, breakExcused: s.BreakExcused))!;
        await Assert.That(json["config"]!["diff"]!["breakExcused"]!.GetValue<string>()).IsEqualTo(excused);

        var runDir = StartedRun();
        using (var reporter = RunReporter.Start(runDir, TimeProvider.System))
        {
            reporter.Summary(s);
        }
        // The outcome is written in the host's culture; the text below needs "66.7".
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            DetachedRun.Finish(runDir, ExitCodes.Completed, cancelRequested: false, TimeProvider.System);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
        await Assert.That(RunStore.Read(runDir)!.Outcome).StartsWith($"completed, {excused}: score 66.7% (");

        // Nothing is excused where nothing was missed, or where one excuse isn't enough, or off a diff.
        await Assert.That((Summary(Outcome(3, 0), 80) with { Diff = Diff }).BreakExcused).IsNull();
        await Assert.That((Summary(Outcome(1, 2), 80) with { Diff = Diff }).BreakExcused).IsNull();
        await Assert.That(Summary(o, 80).BreakExcused).IsNull();
    }

    /// <summary>An aborted run exits 130 whatever its partial score, so no output calls it an excused pass.</summary>
    [Test]
    public async Task An_aborted_run_is_excused_nothing()
    {
        var scored = Summary(Outcome(2, 1), 80) with { Diff = Diff, Aborted = true };
        await Assert.That(scored.BreakExcused).IsNull();
        await Assert.That(Lines(scored)[0]).EndsWith("% · below break (80%) · partial, exit 130");

        var unscored = Summary(Outcome(0, 0), 80) with { Diff = Diff, Aborted = true, Unverified = 1 };
        await Assert.That(unscored.BreakExcused).IsNull();
        await Assert.That(Lines(unscored)[0]).Contains("partial, exit 130").And.DoesNotContain("excused");
    }

    /// <summary>A run interrupted before its first verdict counts nothing either, but it had mutants.</summary>
    [Test]
    public async Task Only_an_empty_scope_reads_as_nothing_to_mutate()
    {
        using var empty = ScoreSummaryTests.Payload(HtmlReport.Render(Outcome(0, 0), "Calc.dll", TimeProvider.System,
            noScore: "none ran", diff: Diff, nothingToMutate: true));
        await Assert.That(empty.RootElement.GetProperty("nothingToMutate").GetBoolean()).IsTrue();
        using var interrupted = ScoreSummaryTests.Payload(HtmlReport.Render(Outcome(0, 0), "Calc.dll",
            TimeProvider.System, noScore: "every run was stuck", diff: Diff));
        await Assert.That(interrupted.RootElement.TryGetProperty("nothingToMutate", out _)).IsFalse();
    }

    [Test, NotInParallel("run-reporter")]
    public async Task A_detached_run_with_an_empty_diff_says_nothing_was_there_to_mutate()
    {
        var runDir = StartedRun();
        using (var reporter = RunReporter.Start(runDir, TimeProvider.System))
        {
            reporter.NothingToMutate("no .cs or .fs changes since origin/main", Diff);
        }
        DetachedRun.Finish(runDir, ExitCodes.Completed, cancelRequested: false, TimeProvider.System);

        await Assert.That(RunStore.Read(runDir)!.Outcome).IsEqualTo(
            "completed — nothing to mutate in the diff (no .cs or .fs changes since origin/main)");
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
            Scope = "changed since origin/main",
            Args = [],
            StartedAt = DateTimeOffset.Now,
        }, TimeProvider.System);
        return runDir;
    }
}
