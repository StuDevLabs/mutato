using System.Globalization;
using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The exit-code table (#394), one case per row. Survivors used to exit 2, so every real
/// codebase failed CI on a healthy score while the thresholds the user wrote gated nothing.
/// Now 0 = completed, 1 = no trustworthy result, 2 = below break, 130 = Ctrl-C. The red/empty
/// baseline rows of 1 need a real suite and live in Engine.Tests (ReleaseOnlyGreenTests,
/// ZeroTestBaselineTests); the rest are decided here, in-process.
/// </summary>
public class ExitCodeTests
{
    readonly string dir = Directory.CreateTempSubdirectory("mutato-exit-codes-").FullName;

    [After(Test)]
    public void DeleteDir() => Directory.Delete(dir, recursive: true);

    private static Mutant M(int id) => new()
    {
        Id = id,
        DeclaringType = "Calc",
        MethodName = "Add",
        Operator = "Arithmetic",
        Symbol = "+  ->  -",
        Replacement = "a - b",
    };

    // killed of (killed + survived) covered mutants, plus any number of uncovered ones.
    private static RunOutcome Outcome(int killed, int survived, int noCoverage = 0)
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
        // Kevlar's shape: hundreds of survivors at a healthy score, no thresholds set.
        await Assert.That(
                ExitCodes.ForReport(Outcome(killed: 1474, survived: 573), aborted: false, thresholdBreak: null))
            .IsEqualTo(0);
    }

    [Test]
    public async Task A_score_at_or_above_break_exits_0()
    {
        // 94% against Stryker's common break: 80 — the run the old rule failed.
        await Assert.That(ExitCodes.ForReport(Outcome(94, 6), aborted: false, thresholdBreak: 80)).IsEqualTo(0);
        // Exactly on the line clears it: break is "below this fails", as in Stryker.
        await Assert.That(ExitCodes.ForReport(Outcome(80, 20), aborted: false, thresholdBreak: 80)).IsEqualTo(0);
    }

    [Test]
    public async Task A_score_below_break_exits_2()
    {
        await Assert.That(ExitCodes.ForReport(Outcome(79, 21), aborted: false, thresholdBreak: 80)).IsEqualTo(2);
        // A 100% gate is "no survivors allowed" — the old behaviour, now opt-in.
        await Assert.That(ExitCodes.ForReport(Outcome(99, 1), aborted: false, thresholdBreak: 100)).IsEqualTo(2);
    }

    [Test]
    public async Task No_covered_mutants_is_never_below_break()
    {
        // Nothing a test reaches (all NoCoverage, or an empty scope): the 0% is an empty
        // denominator, not a measurement, and the summary says "no covered mutants".
        await Assert.That(
            ExitCodes.ForReport(Outcome(0, 0, noCoverage: 5), aborted: false, thresholdBreak: 80)).IsEqualTo(0);
        await Assert.That(ExitCodes.ForReport(RunOutcome.Empty, aborted: false, thresholdBreak: 80)).IsEqualTo(0);
    }

    [Test]
    public async Task An_abort_exits_130_even_below_break()
    {
        await Assert.That(ExitCodes.ForReport(Outcome(10, 90), aborted: true, thresholdBreak: 80)).IsEqualTo(130);
        await Assert.That(ExitCodes.ForReport(Outcome(10, 0), aborted: true, thresholdBreak: null)).IsEqualTo(130);
    }

    [Test]
    public async Task The_summary_verdict_and_the_exit_code_agree()
    {
        static string ScoreLine(RunOutcome o, int? brk) =>
            SummaryRenderer.Render(Summary(o, brk), color: false).First();

        var below = Outcome(79, 21);
        await Assert.That(ScoreLine(below, 80)).Contains("below break (80%) · exit 2");
        await Assert.That(ExitCodes.ForReport(below, aborted: false, thresholdBreak: 80)).IsEqualTo(2);

        var empty = Outcome(0, 0, noCoverage: 3);
        await Assert.That(ScoreLine(empty, 80)).Contains("no covered mutants");
        await Assert.That(ScoreLine(empty, 80)).DoesNotContain("below break");

        await Assert.That(ScoreLine(Outcome(94, 6), 80)).DoesNotContain("below break");

        // Ctrl-C below break exits 130, so the line must not promise 2.
        var aborted = SummaryRenderer.Render(Summary(below, 80) with { Aborted = true }, color: false).First();
        await Assert.That(aborted).Contains("partial, exit 130");
        await Assert.That(aborted).DoesNotContain("exit 2");
        await Assert.That(ExitCodes.ForReport(below, aborted: true, thresholdBreak: 80)).IsEqualTo(130);
    }

    [Test]
    public async Task The_score_line_also_prints_the_all_mutants_score_without_changing_the_verdict()
    {
        // #575: Stateless's numbers. 89.6% covered reads "nice and tight" while a quarter of the
        // mutants have no test; Stryker's headline (NoCoverage counted as survived) is 67.4%.
        // The exact-text asserts below need "89.6", not the host's "89,6" (CodeRabbit).
        static string ScoreLine(RunOutcome o, int? brk)
        {
            var previous = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            try
            {
                return SummaryRenderer.Render(Summary(o, brk), color: false).First();
            }
            finally
            {
                CultureInfo.CurrentCulture = previous;
            }
        }

        var stateless = Outcome(655, 76, noCoverage: 241);
        await Assert.That(ScoreLine(stateless, null))
            .IsEqualTo("  score     89.6% covered · nice and tight · 67.4% of all mutants (241 no-cover)");
        // The gate stays on the covered score: 67.4% is under 80 but this run clears it.
        await Assert.That(ScoreLine(stateless, 80)).DoesNotContain("below break");
        await Assert.That(ExitCodes.ForReport(stateless, aborted: false, thresholdBreak: 80)).IsEqualTo(0);

        // Nothing uncovered: the two scores are equal, so the line doesn't repeat itself.
        await Assert.That(ScoreLine(Outcome(94, 6), null)).IsEqualTo("  score     94.0% covered · nice and tight");
        // Nothing covered: "no covered mutants" already says it, and 0% of all adds nothing.
        await Assert.That(ScoreLine(Outcome(0, 0, noCoverage: 3), null)).DoesNotContain("of all mutants");
    }

    [Test]
    public async Task The_hang_line_names_the_envelope_guard_not_a_missing_timing_baseline()
    {
        // #436: "no budget baseline" read as if the timing itself was unmeasured. The line names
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

    [Test]
    public async Task A_break_outside_0_to_100_from_the_flag_is_refused_with_exit_1()
    {
        await Assert.That(await CliApp.RunAsync(["--threshold-break", "150", "--config", WriteConfig("{}")]))
            .IsEqualTo(1);
    }

    [Test]
    public async Task A_break_outside_0_to_100_from_the_config_is_refused_with_exit_1()
    {
        await Assert.That(await CliApp.RunAsync(["--config", WriteConfig("""{ "thresholds": { "break": -1 } }""")]))
            .IsEqualTo(1);
    }

    string WriteConfig(string json)
    {
        var path = Path.Combine(dir, "config.json");
        File.WriteAllText(path, json);
        return path;
    }

    private static RunSummary Summary(RunOutcome o, int? thresholdBreak) => new(
        Scored: o.Scored, Killed: o.Killed, TimeoutCoop: 0, TimeoutHard: 0, Survived: o.Survived, NoCoverage: o.NoCoverage,
        Score: o.Score, ThresholdBreak: thresholdBreak, ThresholdHigh: null,
        Workers: 1, Respawns: 0, WarmCovered: o.Killed + o.Survived, MsPerMutant: 0, Cold: 0,
        BuildS: 0, CoverageS: 0, WarmS: 0, ColdS: 0, TotalS: 0,
        HardUnguarded: 0, HardGuarded: 0, DataKilled: 0, DataDenom: 0,
        AuditS: 0, AuditSampled: 0, AuditDiverged: 0, AuditFlaky: 0,
        SuiteIdempotent: null, FirstTouchFound: 0, FirstTouchRerouted: 0,
        CandidatesCollected: 0, CandidatesKept: 0, CandidateFilesReverted: 0, HtmlPath: null);
}
