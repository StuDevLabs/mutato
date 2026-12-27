using System.Diagnostics;
using Mutato.Cli.Build;
using Mutato.Cli.Model;
using Mutato.Cli.Presentation;
using Mutato.Cli.Setup;
using Mutato.Cli.Sweep;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.History;

/// <summary>What the run observed for the history, over every suite (ADR 0002): what reuse took and what disagreed with
/// it, each mutant's verdict as the history records it, and the suite whose view each entry records.</summary>
internal sealed record RunObserved(LoadedHistory? History, ReuseSummary? Reuse,
    Dictionary<ulong, (Mutant Mutant, HistoryEntry Entry)>? Verdicts, Dictionary<ulong, SuiteHistory>? DecidedBy);

/// <summary>The run's end, as the history sees it: what it observed (<see cref="Observe"/>), said before the report,
/// then written into each target's file (<see cref="Save"/>) after it.</summary>
internal static class RunObservations
{
    /// <summary>What the run observed of each mutant, for the history. <paramref name="swept"/> are the suites that
    /// swept, in the run's order; the first of them is the run's first suite.</summary>
    public static RunObserved Observe(RunUi ui, Activity? run, IReadOnlyList<SuiteRun> swept,
        IReadOnlyList<Mutant> catalog, RunOutcome outcome, bool several)
    {
        var first = swept[0];
        var sweeps = swept.Select(s => s.Sweep!).ToList();
        // The re-checked slice against what the history said of it: each disagreement is a reuse that would have
        // been wrong, and the history counts it as a flip, so that mutant isn't reused again.
        var reuses = sweeps.Select(s => s.Reuse).OfType<ReuseOutcome>().ToList();
        ReuseSummary? reuseSummary = null;
        if (reuses.Count > 0)
        {
            // A survivor reused by one suite is reused by every suite that runs it: counted once.
            var rechecked = reuses.SelectMany(r => r.Rechecked).DistinctBy(kv => kv.Key).ToList();
            // One with no verdict, or a kill left unconfirmed, neither agrees nor disagrees with the history.
            var compared = rechecked
                .Where(kv => outcome.Verdicts.GetValueOrDefault(kv.Key) is
                {
                    Unconfirmed: false, Status: not MutantStatus.Pending
                })
                .ToList();
            var undecided = rechecked.Count - compared.Count;
            var disagreed = compared.Count(kv =>
                (outcome.Verdicts[kv.Key].Status == MutantStatus.Survived) != (kv.Value == HistoryVerdict.Survived));
            var reused = reuses.SelectMany(r => r.Reused).ToHashSet();
            var narrowed = reuses.SelectMany(r => r.Narrowed.Keys).ToHashSet();
            var decidedNarrowed = sweeps.SelectMany(s => s.Warm.DecidedNarrowed()).ToHashSet();
            var survivedNarrowed = decidedNarrowed
                .Count(id => outcome.Verdicts.GetValueOrDefault(id).Status == MutantStatus.Survived);
            if (narrowed.Count > 0)
            {
                var killed = decidedNarrowed
                    .Count(id => outcome.Verdicts.GetValueOrDefault(id).Status == MutantStatus.Killed);
                ui.Note($"  history   : of {narrowed.Count} survivor(s) run against only their new or changed tests, "
                    + $"{survivedNarrowed} survived and {killed} were killed"
                    + (narrowed.Count - decidedNarrowed.Count is > 0 and var all
                        ? $"; {all} had to run all their tests"
                        : ""));
            }
            reuseSummary = several
                ? new ReuseSummary(
                    reused.Count(id => outcome.Verdicts.GetValueOrDefault(id).Status == MutantStatus.Survived),
                    reused.Count(id => outcome.Verdicts.GetValueOrDefault(id).Status == MutantStatus.Killed),
                    compared.Count,
                    disagreed,
                    undecided,
                    survivedNarrowed)
                : new ReuseSummary(
                    reuses[0].Survivors,
                    reuses[0].Hangs,
                    compared.Count,
                    disagreed,
                    undecided,
                    survivedNarrowed);
            if (rechecked.Count > 0)
            {
                ui.Note($"  history   : re-checked {rechecked.Count} reusable verdict(s) this run: "
                    + reuseSummary.RecheckOutcome);
            }
            run?.SetTag("reuse_rechecked", rechecked.Count);
            run?.SetTag("reuse_disagreed", disagreed);
        }

        var history = first.History.Loaded;
        var historySource = history is null ? null : first.History.SourceFor(first.Suite.Reach[0]);
        // What each suite observed, then what the run observed: a kill is its killing suite's, a survivor every suite's
        // that ran it (ADR 0002).
        var observedBySuite = history is null
            ? null
            : swept.Select(s => HistoryReuse.ObserveVerdicts(s.History.Loaded!,
                catalog.Where(s.Suite.Considers).ToList(), s.Outcome(catalog),
                s.Coverage.Data.Names, s.Coverage.RouteOf, s.History.CoveringOf, s.Sweep!.Warm.KnownKillerMissed,
                s.Sweep.Reuse?.Reused ?? [],
                s.History.FirstTouchMarkOf, s.Sweep.Warm.Cold.DecidedByWholeSuite(), SuiteHistory.ColdCoveringOf,
                s.Sweep.Warm.Doubts.Unread.Keys.ToHashSet(),
                // A type-init warm-first kill isn't read twice, so with the clean replay off nothing vouches for it.
                WarmSweep.CleanReplayOn
                    ? s.Sweep.Warm.UnnamedKills.Keys.ToHashSet()
                    : s.Sweep.Warm.UnnamedKills.Keys.Concat(s.Coverage.TypeInitFirst).ToHashSet(),
                s.History.TestsOf, s.Sweep.Warm.DecidedNarrowed())).ToList();
        var (observedVerdicts, decidedBy) = observedBySuite is null
            ? (null, null)
            : several
                ? SuiteHistory.MergeObserved(swept.Select(s => (s.Suite, s.History)).ToList(), observedBySuite, outcome)
                : (observedBySuite[0], observedBySuite[0].ToDictionary(kv => kv.Key, _ => first.History));
        if (history is not null)
        {
            HistoryReuse.NoteChangedVerdicts(ui, history, observedVerdicts!, historySource!);
        }

        return new RunObserved(history, reuseSummary, observedVerdicts, decidedBy);
    }

    /// <summary>Each target's observations into its own file, once the report is out. A run that observed nothing
    /// (<paramref name="systemicHardKills"/>) leaves the history as it was.</summary>
    public static void Save(RunUi ui, RunObserved observed, RunPlan plan, IReadOnlyList<BuiltTarget> targets,
        IReadOnlyList<Mutant> catalog, IReadOnlyList<SuiteRun> scored, int systemicHardKills)
    {
        var (history, observedVerdicts, decidedBy) = (observed.History, observed.Verdicts, observed.DecidedBy);
        if (history is null)
        {
            return;
        }
        // A run whose warm runs all stuck with no test running observed nothing, and its hard kills would
        // read as hangs a later run could reuse without running them: the history stays as it was.
        if (systemicHardKills > 0)
        {
            ui.Report(
                "  history   : not written — every warm run was hard-killed with no test running, so this run observed no verdict");
        }
        else
        {
            var bySuite = scored.Select(s => new SuiteObservation(
                HistoryReuse.ObserveRecheck(s.History.TestBuild, s.Coverage.Baseline.RecheckScope?.Mutants, s.Coverage.FirstTouch, s.Coverage.RecheckUnanswered,
                    history.Keys, s.History.Host, s.History.HistorySetup),
                // A suite an aborted run never swept measured no lanes, and leaves its memory record as it was.
                s.Sweep is { } sweep
                    ? MemoryRecord.Observe(s.History.HistorySetup, sweep.Warm.Memory, s.Coverage.MemoryRemembered,
                        s.Coverage.Baseline.FirstPassPeakBytes, s.Suite.Pool.Cpu.LargestColdBytes, RunHistory.Today(
                            plan.Time))
                    : null)).ToList();
            // Each target's observations into its own file, in the run's order, which is path order, so two runs never
            // wait on each other's locks in opposite orders (ADR 0002). What the run learned of each suite (the second
            // unmutated pass, the memory it measured) goes into the file of every target it reaches, under that suite's
            // setup. A target no suite that took part reaches learned nothing, and its file is left as it was.
            for (var k = 0; k < targets.Count; k++)
            {
                var reaching = Enumerable.Range(0, scored.Count).Where(i => scored[i].Suite.Reaches(k)).ToList();
                if (reaching.Count == 0)
                {
                    continue;
                }
                var lead = scored[reaching[0]];
                var owned = catalog.Where(m => BuiltTarget.IndexOf(targets, m.Id) == k).Select(m => m.Id).ToHashSet();
                var ownedObserved = observedVerdicts!.Where(kv => owned.Contains(kv.Value.Mutant.Id))
                    .ToDictionary(kv => kv.Key, kv => kv.Value);
                HistoryReuse.Save(ui, history with { Path = plan.HistoryPaths![k] },
                    ownedObserved,
                    lead.History.SourceFor(k),
                    reaching.Select(i => bySuite[i]).ToList(),
                    ownedObserved.ToDictionary(kv => kv.Key, kv => decidedBy![kv.Key].FirstTouchKeyOf(kv.Value.Mutant)),
                    // A reused verdict isn't observed, but a first-touch mark this run found for it is kept all the same,
                    // on an entry the first suite that reaches it wrote.
                    catalog.Where(m => owned.Contains(m.Id) && lead.Sweep?.Reuse?.Reused.Contains(m.Id) == true
                            && history.Keys.ContainsKey(m.Id))
                        .Select(m => (Key: history.Keys[m.Id], Mark: lead.History.FirstTouchMarkOf(m)))
                        .Where(x => x.Mark is not null)
                        .ToDictionary(x => x.Key, x => x.Mark!.Value),
                    plan.Time);
            }
        }
    }
}
