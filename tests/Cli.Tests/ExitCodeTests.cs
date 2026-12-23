using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The exit-code table, one case per row. Survivors alone don't fail CI; the user's thresholds
/// do. 0 = completed, 1 = no trustworthy result, 2 = below break, 130 = Ctrl-C. The red/empty
/// baseline rows of 1 need a real suite and live in Engine.Tests (ReleaseOnlyGreenTests,
/// ZeroTestBaselineTests); the rest are decided here, in-process.
/// </summary>
public class ExitCodeTests
{
    readonly string dir = Directory.CreateTempSubdirectory("mutato-exit-codes-").FullName;

    [After(Test)]
    public void DeleteDir() => Directory.Delete(dir, recursive: true);

    internal static Mutant M(int id) => new()
    {
        Id = id,
        DeclaringType = "Calc",
        MethodName = "Add",
        Operator = "Arithmetic",
        Symbol = "+  ->  -",
        Replacement = "a - b",
    };

    // killed of (killed + survived) covered mutants, plus any number of uncovered ones.
    internal static RunOutcome Outcome(int killed, int survived, int noCoverage = 0)
    {
        var ledger = new VerdictLedger();
        var catalog = new List<Mutant>();
        foreach (var status in Enumerable.Repeat(MutantStatus.Killed, killed)
            .Concat(Enumerable.Repeat(MutantStatus.Survived, survived))
            .Concat(Enumerable.Repeat(MutantStatus.NoCoverage, noCoverage)))
        {
            catalog.Add(M(catalog.Count + 1));
            ledger.Record(catalog.Count, status);
        }
        return ledger.Snapshot(catalog);
    }

    [Test]
    public async Task Survivors_without_a_break_threshold_exit_0()
    {
        // Hundreds of survivors at a healthy score, no thresholds set.
        await Assert.That(
                RunReport.ExitCode(Outcome(killed: 1474, survived: 573), aborted: false, thresholdBreak: null))
            .IsEqualTo(0);
    }

    [Test]
    public async Task A_score_at_or_above_break_exits_0()
    {
        // 94% against Stryker's common break: 80.
        await Assert.That(RunReport.ExitCode(Outcome(94, 6), aborted: false, thresholdBreak: 80)).IsEqualTo(0);
        // Exactly on the line clears it: break is "below this fails", as in Stryker.
        await Assert.That(RunReport.ExitCode(Outcome(80, 20), aborted: false, thresholdBreak: 80)).IsEqualTo(0);
    }

    [Test]
    public async Task A_score_below_break_exits_2()
    {
        await Assert.That(RunReport.ExitCode(Outcome(79, 21), aborted: false, thresholdBreak: 80)).IsEqualTo(2);
        // A 100% gate is "no survivors allowed", opt-in.
        await Assert.That(RunReport.ExitCode(Outcome(99, 1), aborted: false, thresholdBreak: 100)).IsEqualTo(2);
    }

    [Test]
    public async Task An_empty_run_is_never_below_break_but_uncovered_mutants_score_zero()
    {
        // An empty scope has nothing to measure; uncovered mutants count as survived (0%) and fail the break gate.
        await Assert.That(
            RunReport.ExitCode(Outcome(0, 0, noCoverage: 5), aborted: false, thresholdBreak: 80)).IsEqualTo(2);
        await Assert.That(RunReport.ExitCode(RunOutcome.Empty, aborted: false, thresholdBreak: 80)).IsEqualTo(0);
    }

    [Test]
    [Arguments(2, 1, 0, 80, 0)] // 1 of 3 missed
    [Arguments(2, 0, 1, 80, 0)] // an uncovered mutant is a miss like a survivor
    [Arguments(1, 2, 0, 80, 2)]
    [Arguments(0, 3, 0, 80, 2)] // 3 of 3 missed: a change with no tests
    [Arguments(0, 0, 9, 80, 2)]
    [Arguments(31, 9, 0, 80, 0)] // 9 of 40 missed, exactly on the line with one excused
    [Arguments(30, 10, 0, 80, 2)]
    [Arguments(0, 1, 0, 80, 0)] // the only mutant
    [Arguments(99, 1, 0, 100, 0)]
    [Arguments(98, 2, 0, 100, 2)]
    [Arguments(3, 0, 0, 100, 0)]
    public async Task A_diff_is_excused_one_undetected_mutant(int killed, int survived, int noCoverage, int brk,
        int exit)
    {
        var o = Outcome(killed, survived, noCoverage);
        var whole = 100.0 * killed / (killed + survived + noCoverage) < brk ? 2 : 0;

        await Assert.That(RunReport.ExitCode(o, aborted: false, brk, onDiff: true)).IsEqualTo(exit);
        // A whole-target run gets no such excuse, and neither an abort nor a run with no gate changes.
        await Assert.That(RunReport.ExitCode(o, aborted: false, brk)).IsEqualTo(whole);
        await Assert.That(RunReport.ExitCode(o, aborted: true, brk, onDiff: true)).IsEqualTo(130);
        await Assert.That(RunReport.ExitCode(o, aborted: false, thresholdBreak: null, onDiff: true)).IsEqualTo(0);

        // The summary's words and colour say which of the three it was.
        var (color, verdict) = SummaryRenderer.ScoreStyle(
            Summary(o, brk) with { Diff = new("origin/main", "1a2b3c4d5e6f") });
        await Assert.That((color, verdict)).IsEqualTo(exit == 2 ? ("red", $"below break ({brk}%) · exit 2")
            : whole == 2 ? ("gold", $"below break ({brk}%), one miss excused on a diff")
                : ("green", $"at/above break ({brk}%)"));
    }

    [Test]
    [Arguments(1, 0)]
    [Arguments(2, 2)]
    public async Task A_diff_with_only_unscored_mutants_is_excused_one_of_them(int leftOut, int exit)
    {
        // Each is at worst one miss, so one alone is what a diff is excused; two or more stand behind no score.
        var ledger = new VerdictLedger();
        var catalog = Enumerable.Range(1, leftOut).Select(M).ToList();
        foreach (var m in catalog)
        {
            ledger.Record(m.Id, MutantStatus.Survived);
        }
        var o = ledger.Snapshot(catalog, catalog.Select(m => m.Id).ToHashSet());
        var s = Summary(o, 60) with { Unverified = o.Unverified, Diff = new("origin/main", "1a2b3c4d5e6f") };

        await Assert.That(o.LeftOut).IsEqualTo(leftOut);
        await Assert.That(RunReport.ExitCode(o, aborted: false, 60, onDiff: true)).IsEqualTo(exit);
        await Assert.That(RunReport.ExitCode(o, aborted: false, 60)).IsEqualTo(2);
        await Assert.That(SummaryRenderer.ScoreStyle(s)).IsEqualTo(exit == 0
            ? ("gold", "below break (60%), one unscored mutant excused on a diff · no verified score: all 1 survivor is "
                + "unverified")
            : ("red", "below break (60%) · no verified score: all 2 survivors are unverified · exit 2"));
    }

    [Test]
    public async Task An_excused_partial_score_still_names_the_aborts_exit_code()
    {
        var s = Summary(Outcome(2, 1), 80) with { Aborted = true, Diff = new("origin/main", "1a2b3c4d5e6f") };

        await Assert.That(SummaryRenderer.ScoreStyle(s).verdict)
            .IsEqualTo("below break (80%), one miss excused on a diff · partial, exit 130");
    }

    [Test]
    public async Task An_abort_exits_130_even_below_break()
    {
        await Assert.That(RunReport.ExitCode(Outcome(10, 90), aborted: true, thresholdBreak: 80)).IsEqualTo(130);
        await Assert.That(RunReport.ExitCode(Outcome(10, 0), aborted: true, thresholdBreak: null)).IsEqualTo(130);
    }

    [Test]
    public async Task The_summary_verdict_and_the_exit_code_agree()
    {
        static string ScoreLine(RunOutcome o, int? brk) =>
            SummaryRenderer.Render(Summary(o, brk), color: false).First();

        var below = Outcome(79, 21);
        await Assert.That(ScoreLine(below, 80)).Contains("below break (80%) · exit 2");
        await Assert.That(RunReport.ExitCode(below, aborted: false, thresholdBreak: 80)).IsEqualTo(2);

        var empty = RunOutcome.Empty;
        await Assert.That(ScoreLine(empty, 80)).Contains("no mutants");
        await Assert.That(ScoreLine(empty, 80)).DoesNotContain("below break");

        await Assert.That(ScoreLine(Outcome(94, 6), 80)).DoesNotContain("below break");

        // Ctrl-C below break exits 130, so the line must not promise 2.
        var aborted = SummaryRenderer.Render(Summary(below, 80) with { Aborted = true }, color: false).First();
        await Assert.That(aborted).Contains("partial, exit 130");
        await Assert.That(aborted).DoesNotContain("exit 2");
        await Assert.That(RunReport.ExitCode(below, aborted: true, thresholdBreak: 80)).IsEqualTo(130);
    }

    [Test]
    public async Task The_hang_line_names_the_envelope_guard_not_a_missing_timing_baseline()
    {
        // "no budget baseline" would read as if the timing itself was unmeasured. The line names
        // the envelope guard and nothing else: a hard-kill may be a timeout or a crashed worker.
        static string HangLine(int unguarded, int guarded) => SummaryRenderer.Render(
                Summary(Outcome(90, 10), null) with
                {
                    TimeoutHard = unguarded + guarded,
                    HardUnguarded = unguarded,
                    HardGuarded = guarded,
                },
                color: false)
            .Single(l => l.TrimStart().StartsWith("hangs", StringComparison.Ordinal));

        var off = HangLine(528, 0);
        await Assert.That(off).Contains("528 hard-killed (envelope guard off");
        await Assert.That(off).DoesNotContain("time budget");
        await Assert.That(off).Contains("envelope guard off");
        await Assert.That(off).DoesNotContain("no budget baseline");
        await Assert.That(HangLine(3, 5)).Contains("3 with the envelope guard off");
        await Assert.That(HangLine(0, 5)).Contains("envelope guard armed but under its ceiling");
    }

    [Test, NotInParallel("setup-log")]
    public async Task A_break_outside_0_to_100_from_the_flag_is_refused_with_exit_1()
    {
        await Assert.That(await CliApp.RunAsync(["--threshold-break", "150", "--config", WriteConfig("{}")]))
            .IsEqualTo(1);
    }

    [Test, NotInParallel("setup-log")]
    public async Task A_break_outside_0_to_100_from_the_config_is_refused_with_exit_1()
    {
        await Assert.That(await CliApp.RunAsync(["--config", WriteConfig("""{ "thresholds": { "break": -1 } }""")]))
            .IsEqualTo(1);
    }

    [Test]
    public async Task A_timeout_below_the_budget_floor_is_refused()
    {
        // A 1 s ceiling under the 1.5 s per-mutant floor would crash the scheduler after the baseline: refused
        // before anything is built, from the flag or the config alike.
        foreach (var seconds in new[] { 1, 0, -3 })
        {
            await Assert.That(RunPlan.TimeoutRefusal(seconds))
                .IsEqualTo(
                    $"timeout must be at least 2 seconds (the least budget a mutant gets is 1.5 s), got {seconds}");
        }
        await Assert.That(RunPlan.TimeoutRefusal(2)).IsNull();
        await Assert.That(RunPlan.TimeoutRefusal(null)).IsNull();
    }

    string WriteConfig(string json)
    {
        var path = Path.Combine(dir, "config.json");
        File.WriteAllText(path, json);
        return path;
    }

    internal static RunSummary Summary(RunOutcome o, int? thresholdBreak) => new(
        Scored: o.Scored, Killed: o.Killed, TimeoutCoop: 0, TimeoutHard: 0, Survived: o.Survived, NoCoverage: o.NoCoverage,
        Score: o.Score, ThresholdBreak: thresholdBreak, ThresholdHigh: null,
        Workers: 1, Respawns: 0, WarmCovered: o.Killed + o.Survived, MsPerMutant: 0, Cold: 0,
        BuildS: 0, CoverageS: 0, WarmS: 0, ColdS: 0, TotalS: 0,
        HardUnguarded: 0, HardGuarded: 0, DataKilled: 0, DataDenom: 0,
        AuditS: 0, AuditSampled: 0, AuditDiverged: 0, AuditFlaky: 0,
        SuiteIdempotent: null, FirstTouchFound: 0, FirstTouchRerouted: 0,
        CandidatesCollected: 0, CandidatesKept: 0, CandidateFilesReverted: 0, HtmlPath: null);
}
