using System.Diagnostics;
using Mutato.Cli.Build;
using Mutato.Cli.Coverage;
using Mutato.Cli.History;
using Mutato.Cli.Model;
using Mutato.Cli.Presentation;
using Mutato.Cli.Setup;
using Mutato.Cli.Sweep;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Records;

/// <summary>The run's report over its suites (ADR 0002): the trace's totals, the report itself, and a line per target
/// and per suite of a run with several.</summary>
internal static class SuiteReports
{
    /// <summary>The cold full-suite runs the swept suites made: those routed cold, and those a warm read sent on.
    /// </summary>
    public static int ColdRuns(IReadOnlyList<SuiteRun> swept) =>
        swept.Sum(s => s.Coverage.Cold.Count + s.Sweep!.Warm.Runs.ColdConfirmations + s.Sweep.Warm.Reads.ToCold);

    /// <summary>The run's totals on its trace span. <paramref name="suites"/> is how many suites scored, in a run with
    /// several.</summary>
    public static void Tag(Activity? run, RunOutcome outcome, SweepStats stats, ColdPhaseOutcome coldOutcome,
        int coldRuns, IReadOnlyList<SuiteSweep> sweeps, bool aborted, int? suites)
    {
        if (run is not null)
        {
            run.SetTag("scored", outcome.Scored);
            run.SetTag("killed", outcome.Killed);
            run.SetTag("survived", outcome.Survived);
            run.SetTag("no_coverage", outcome.NoCoverage);
            run.SetTag("pending", outcome.Pending);
            // A run stuck with no test running gives no score, so its span has none.
            if (stats.Runs.SystemicHardKills == 0)
            {
                run.SetTag("score", outcome.Score);
            }
            run.SetTag("aborted", aborted);
            run.SetTag("respawns", stats.Runs.Respawns);
            run.SetTag("hard_kills", stats.Runs.CrashKilled);
            run.SetTag("coop_timeouts", stats.Runs.TimeoutKilled);
            run.SetTag("guard_kills", stats.Runs.GuardKilled);
            run.SetTag("requeues", stats.Runs.Recycles.Requeued);
            run.SetTag("drift_recycles", stats.Runs.Recycles.Drift);
            run.SetTag("burst_recycles", stats.Runs.Recycles.Burst);
            run.SetTag("cold_runs", coldRuns);
            run.SetTag("lanes_max", stats.Runs.LanesMax);
            run.SetTag("cold_stalled", coldOutcome.Stalled);
            run.SetTag("cold_deadline", coldOutcome.Deadline);
            run.SetTag("cold_bail_rechecks", coldOutcome.BailRechecks);
            run.SetTag("cold_count_confirmed", coldOutcome.CountConfirmed);
            sweeps.Select(s => s.Warm.Reads).Aggregate(default(FreshReadStats), (a, b) => a.Plus(b)).Tag(run);
            if (suites is { } count)
            {
                run.SetTag("suites", count);
            }
        }
    }

    /// <summary>The report, then a line per target and per suite of a run with several; the exit code it asks for.
    /// <paramref name="suites"/> are every suite of the run, <paramref name="scored"/> those that had their coverage
    /// pass, the first of which swept.</summary>
    public static int Write(RunUi ui, RunOutcome outcome, RunPlan plan, IReadOnlyList<SuiteRun> suites,
        IReadOnlyList<SuiteRun> scored, IReadOnlyList<Mutant> catalog, IReadOnlyList<Mutant> keyCatalog,
        IReadOnlyList<BuiltTarget> targets, SweepStats stats, ColdPhaseOutcome coldOutcome, int coldRuns,
        string displayName, PhaseTimes times, bool aborted, InstrumentationRecovery? recovery, ReuseSummary? reuseSummary)
    {
        var several = suites.Count > 1;
        var first = scored[0];
        var swept = scored.Where(s => s.Sweep is not null).ToList();
        var sweeps = swept.Select(s => s.Sweep!).ToList();
        var exitCode = RunReport.Write(ui, outcome, new ReportContext(
            several ? plan with { Workers = scored.Max(s => s.Suite.Plan.Workers) } : first.Suite.Plan,
            several
                ? SuiteVerdicts.MergeCoverage(scored.Select(s => (s.Name, s.Coverage.Data.Map)))
                : first.Coverage.Data.Map,
            stats, swept.SelectMany(s => s.Coverage.WarmCovered).ToList(),
            coldRuns,
            displayName,
            times,
            Aborted: aborted, Audit: CombinedAudit(sweeps.Select(s => s.Audit).ToList()),
            FirstTouch: first.Coverage.FirstTouch,
            UnansweredRechecks: scored.Where(s => s.Coverage.RecheckUnanswered).Select(s => s.Name).ToList(),
            Cold: coldOutcome, Recovery: recovery,
            Binds: scored.Select(s => s.Suite.Pool.Binds).Aggregate((a, b) => new BindRecurrence(a.Workers + b.Workers,
                b.WorstCount > a.WorstCount ? b.WorstName : a.WorstName, Math.Max(a.WorstCount, b.WorstCount))),
            AuditRecycles: sweeps.Select(s => s.AuditRecycles).Aggregate(default(WarmRecycles), (a, b) => a.Plus(b)),
            WarmFirst: swept.SelectMany(s => s.Coverage.WarmFirst).ToList(),
            TypeInitFirst: swept.Sum(s => s.Coverage.WarmFirst.Count(m => s.Coverage.TypeInitFirst.Contains(m.Id))),
            OffFlow: swept.SelectMany(s => s.Coverage.OffFlow).ToList(), Reuse: reuseSummary,
            Linked: scored.Select(s => s.Suite.Linked).OfType<string>().Distinct().ToList() is { Count: > 0 } linked
                ? string.Join(" ", linked)
                : null,
            RecheckSkippedS: scored.Sum(s => s.Coverage.Baseline.RecheckSkipped && !s.Coverage.FirstTouch.Ran
                ? s.Coverage.Baseline.SuiteWallMs / 1000
                : 0),
            TargetOf: targets.Count > 1 ? m => targets[BuiltTarget.IndexOf(targets, m.Id)].TargetFileName : null,
            FirstTouches: several ? scored.Select(s => s.Coverage.FirstTouch).ToList() : null,
            Timings: several
                ? swept.Select(s => new SuiteTiming(s.Name, s.Coverage.WarmCovered, s.Suite.Ledger, s.Sweep!.Warm.Stats(),
                    s.Coverage.Data.Map)).ToList()
                : null,
            KeyCatalog: keyCatalog,
            // Keyed as the reports' test ids are: led by the suite's name in a run with several.
            Baselines: scored.SelectMany(s => s.Coverage.Data.CaseMs.Select(kv => (
                    Id: several ? SuiteVerdicts.Named(s.Name, kv.Key) : kv.Key, Ms: kv.Value)))
                .GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First().Ms),
            // Each suite's tests by name, with every test its verdicts name, reused ones included.
            Tests: new ReportTests(scored.ToDictionary(s => s.Name, s => (IReadOnlyList<ReportTest>)s.Coverage.Data
                .TestsForReport(
                    catalog.Where(s.Suite.Considers).Select(m => s.Suite.Ledger[m.Id].KilledBy).OfType<string>(),
                    several ? s.Name : null))),
            GitHub: GitHubActionsRun.Current(),
            TargetFileNames: targets.Count > 1 ? targets.Select(t => t.TargetFileName).ToList() : null));
        if (targets.Count > 1)
        {
            ReportTargets(ui, targets, outcome, scored: stats.Runs.SystemicHardKills == 0);
        }
        if (several)
        {
            ReportSuites(ui, suites, catalog);
        }
        return exitCode;
    }

    /// <summary>A line per target of a run with several (ADR 0002): the run's score covers them all, and these say where
    /// it comes from.</summary>
    private static void ReportTargets(RunUi ui, IReadOnlyList<BuiltTarget> targets, RunOutcome outcome,
        bool scored = true)
    {
        var width = targets.Max(t => t.TargetFileName.Length);
        for (var k = 0; k < targets.Count; k++)
        {
            var mine = outcome.Catalog.Where(m => BuiltTarget.IndexOf(targets, m.Id) == k).ToList();
            var o = RunOutcome.From(mine, outcome.Verdicts, outcome.FirstTouchLeftWarm);
            ui.Report($"  target    {targets[k].TargetFileName.PadRight(width)}  {o.Scored} mutants · {o.Killed} killed · "
                + $"{o.Survived} survived · {o.NoCoverage} no-cover"
                + (o.Unverified > 0 ? $" · {o.Unverified} unverified" : "")
                + (o.Unconfirmed > 0 ? $" · {o.Unconfirmed} unconfirmed" : "")
                + (o.Pending > 0 ? $" · {o.Pending} pending" : "")
                // A run that gives no score gives none per target either.
                + (scored && o.Killed + o.Survived + o.NoCoverage > 0 ? $" · {o.Score:F1}%" : ""));
        }
    }

    /// <summary>A line per suite of a run with several (ADR 0002): the mutants it decided, and its wall time, its
    /// coverage pass and its sweep. The run has one score; these say where it comes from.</summary>
    private static void ReportSuites(RunUi ui, IReadOnlyList<SuiteRun> suites, IReadOnlyList<Mutant> catalog)
    {
        var width = suites.Max(s => s.Name.Length);
        foreach (var s in suites)
        {
            var head = $"  suite     {s.Name.PadRight(width)}  ";
            if (s.Suite.Skipped is { } why)
            {
                ui.Report(head + $"skipped: {why}"
                    + (s.CoverWall > TimeSpan.Zero ? $" · {s.CoverWall.TotalSeconds:F1}s" : ""));
                continue;
            }
            if (s.Sweep is not { } sweep)
            {
                ui.Report(head + "not swept: the run stopped before it");
                continue;
            }

            int killed = 0, survived = 0, unconfirmed = 0, pending = 0;
            foreach (var m in catalog.Where(m => !m.IsData && s.Suite.Considers(m) && s.Coverage.Runs.Contains(m.Id)))
            {
                var verdict = s.Suite.Ledger[m.Id];
                switch (verdict.Status)
                {
                    case MutantStatus.Killed when verdict.Unconfirmed:
                        unconfirmed++;
                        break;
                    case MutantStatus.Killed or MutantStatus.Timeout:
                        killed++;
                        break;
                    case MutantStatus.Survived:
                        survived++;
                        break;
                    case MutantStatus.Pending:
                        pending++;
                        break;
                }
            }
            ui.Report(head + $"{killed + survived + unconfirmed + pending} mutants decided · {killed} killed · {survived} not killed here"
                + (unconfirmed > 0 ? $" · {unconfirmed} unconfirmed" : "")
                + (pending > 0 ? $" · {pending} pending" : "")
                + $" · {(s.CoverWall + sweep.SweepWall).TotalSeconds:F1}s");
        }
    }

    /// <summary>The isolation audits of several suites as the run's one finding.</summary>
    private static IsolationAudit? CombinedAudit(IReadOnlyList<IsolationAudit?> audits) =>
        audits.OfType<IsolationAudit>().ToList() switch
        {
            [] => null,
            [var only] => only,
            var all => new IsolationAudit(all.Sum(a => a.Sampled), all.SelectMany(a => a.Divergences).ToList(),
                all.SelectMany(a => a.Flaky).ToList()),
        };
}
