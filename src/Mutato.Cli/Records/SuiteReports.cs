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
        swept.Sum(s => s.Coverage.Cold.Count + s.Sweep!.Warm.ColdConfirmations + s.Sweep.Warm.KillRechecksToCold
            + s.Sweep.Warm.UnreachedToCold + s.Sweep.Warm.UnreachedFreshNeverToCold + s
            .Sweep
            .Warm
            .UnreachedFirstFreshToCold
            + s.Sweep.Warm.FirstTouchReadToCold
            + s.Sweep.Warm.CleanReplaysToCold);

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
            run.SetTag("score", outcome.Score);
            run.SetTag("aborted", aborted);
            run.SetTag("respawns", stats.Respawns);
            run.SetTag("hard_kills", stats.CrashKilled);
            run.SetTag("coop_timeouts", stats.TimeoutKilled);
            run.SetTag("requeues", stats.Recycles.Requeued);
            run.SetTag("drift_recycles", stats.Recycles.Drift);
            run.SetTag("burst_recycles", stats.Recycles.Burst);
            run.SetTag("cold_runs", coldRuns);
            run.SetTag("lanes_max", stats.LanesMax);
            run.SetTag("cold_stalled", coldOutcome.Stalled);
            run.SetTag("cold_deadline", coldOutcome.Deadline);
            run.SetTag("cold_bail_rechecks", coldOutcome.BailRechecks);
            run.SetTag("cold_count_confirmed", coldOutcome.CountConfirmed);
            run.SetTag("known_kills", sweeps.Sum(s => s.Warm.KnownKills));
            run.SetTag("known_kill_misses", sweeps.Sum(s => s.Warm.KnownKillMisses));
            run.SetTag("probe_kills", sweeps.Sum(s => s.Warm.ProbeKills));
            run.SetTag("probe_misses", sweeps.Sum(s => s.Warm.ProbeMisses));
            run.SetTag("probe_shelved", sweeps.Sum(s => s.Warm.ProbeShelved));
            run.SetTag("untrusted_killers", sweeps.Sum(s => s.Warm.KnownKillersUntrusted));
            run.SetTag("unreached_rechecks", sweeps.Sum(s => s.Warm.UnreachedRechecks));
            run.SetTag("unreached_killed", sweeps.Sum(s => s.Warm.UnreachedOverturned));
            run.SetTag("unreached_fresh_never_cold",
                sweeps.Sum(s => s.Warm.UnreachedFreshNeverToCold + s.Warm.UnreachedFirstFreshToCold));
            run.SetTag("first_touch_reads", sweeps.Sum(s => s.Warm.FirstTouchReads));
            run.SetTag("first_touch_read_killed", sweeps.Sum(s => s.Warm.FirstTouchReadKills));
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
                    several ? s.Name : null)))));
        if (targets.Count > 1)
        {
            ReportTargets(ui, targets, outcome, scored: stats.SystemicHardKills == 0);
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

            int killed = 0, survived = 0, pending = 0;
            foreach (var m in catalog.Where(m => !m.IsData && s.Suite.Considers(m) && s.Coverage.Runs.Contains(m.Id)))
            {
                switch (s.Suite.Ledger.StatusOf(m.Id))
                {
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
            ui.Report(head + $"{killed + survived + pending} mutants decided · {killed} killed · {survived} not killed here"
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
