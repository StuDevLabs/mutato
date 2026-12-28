using Mutato.Cli.History;
using Mutato.Cli.Model;
using Mutato.Cli.Presentation;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Coverage;

/// <summary>Where one suite reads each of its mutants, decided from the coverage pass before anything runs: warm in a
/// lane, cold in a fresh process for the whole suite, warm first and cold only if it survives, or not at all (no test
/// reaches it, recorded NoCoverage). The sweep takes these lists; a later suite's kills are dropped from them.</summary>
internal sealed class SuiteRoutes
{
    /// <summary>Every mutant routed warm, covered or not.</summary>
    public required List<Mutant> Warm
    {
        get; init;
    }

    /// <summary>The mutants read cold: those that run once per process, and those only code outside any test reached.
    /// </summary>
    public required List<Mutant> Cold
    {
        get; init;
    }

    /// <summary>The warm mutants some test covers: what the warm sweep runs.</summary>
    public required List<Mutant> WarmCovered
    {
        get; init;
    }

    /// <summary>How many warm mutants no test covers, as routed.</summary>
    public required int NoCoverage
    {
        get; init;
    }

    /// <summary>The second unmutated pass read against the first: which mutants only run on first touch, and which of
    /// those it moved cold.</summary>
    public required FirstTouchScan FirstTouch
    {
        get; set;
    }

    /// <summary>Warm mutants also hit outside any test, or under a type initializer: read warm on their named tests
    /// first, cold only if they survive there.</summary>
    public required List<Mutant> WarmFirst
    {
        get; init;
    }

    /// <summary>Warm mutants hit off their test's async flow, attributed to the test running then.</summary>
    public required List<Mutant> OffFlow
    {
        get; init;
    }

    /// <summary>The mutants in <see cref="WarmFirst"/> for a hit under a type initializer alone.</summary>
    public required HashSet<int> TypeInitFirst
    {
        get; set;
    }

    /// <summary>The ids of <see cref="WarmFirst"/> as routed, before a later suite's kills are dropped.</summary>
    public required HashSet<int> WarmFirstRouted
    {
        get; set;
    }

    /// <summary>Each run mutant's route, as the run history records it.</summary>
    public required Dictionary<int, HistoryRoute> RouteOf
    {
        get; init;
    }

    /// <summary>The mutants this suite's sweep would run as routed, before anything is reused or dropped: what a
    /// survivor's history entry records as decided by it.</summary>
    public required HashSet<int> Runs
    {
        get; init;
    }

    /// <summary>A suite not routed yet, or skipped: nothing to run. Its <see cref="FirstTouch"/> is unset.</summary>
    public static SuiteRoutes None() => new()
    {
        Warm = [],
        Cold = [],
        WarmCovered = [],
        NoCoverage = 0,
        FirstTouch = null!,
        WarmFirst = [],
        OffFlow = [],
        TypeInitFirst = [],
        WarmFirstRouted = [],
        RouteOf = new(),
        Runs = [],
    };

    /// <summary>Folds in a second unmutated pass that landed after <see cref="Route"/>: every mutant ends on the route
    /// it would have had if the pass had landed first. The sets are replaced rather than changed, since the cold phase
    /// can be reading them.</summary>
    /// <param name="scan">The scan of the late pass, planned.</param>
    /// <param name="rerouted">The mutants <paramref name="scan"/> moved cold.</param>
    public void Settle(FirstTouchScan scan, IReadOnlyList<Mutant> rerouted, CoverageData coverage)
    {
        FirstTouch = scan;
        var moved = rerouted.Select(m => m.Id).ToHashSet();
        foreach (var list in new[] { Warm, WarmCovered, WarmFirst, OffFlow })
        {
            list.RemoveAll(m => moved.Contains(m.Id));
        }
        Cold.AddRange(rerouted);
        foreach (var id in moved)
        {
            RouteOf[id] = HistoryRoute.Cold;
        }

        // First-touch code that a type initializer runs is the scan's to decide, as RouteByAttribution leaves it.
        var leftWarm = TypeInitFirst.Where(scan.LeftWarm.Contains).ToHashSet();
        foreach (var id in leftWarm)
        {
            RouteOf[id] = HistoryRoute.Warm;
        }
        OffFlow.AddRange(WarmFirst.Where(m => leftWarm.Contains(m.Id) && coverage.OffFlow.ContainsKey(m.Id)));
        WarmFirst.RemoveAll(m => leftWarm.Contains(m.Id));

        bool Stays(int id) => !moved.Contains(id) && !leftWarm.Contains(id);

        TypeInitFirst = TypeInitFirst.Where(Stays).ToHashSet();
        WarmFirstRouted = WarmFirstRouted.Where(Stays).ToHashSet();
    }

    /// <summary>Routes <paramref name="catalog"/> by what the coverage pass saw, and records NoCoverage in
    /// <paramref name="ledger"/> for each warm mutant no test reached.</summary>
    /// <param name="several">The run has several suites: one whose tests never ran a mutant's type initializer
    /// doesn't owe it a cold run.</param>
    /// <param name="recheck">The second unmutated pass, for the first-touch scan.</param>
    /// <param name="workers">The warm lanes, which bound how many first-touch mutants the scan can afford cold.</param>
    /// <param name="coldRunMs">What one cold run is expected to take.</param>
    /// <param name="rememberedFirstTouch">The run history's first-touch answer by this run's ids, when it stands in for
    /// the second pass.</param>
    /// <param name="markedFirstTouch">Mutants an earlier run's pass marked first-touch.</param>
    /// <param name="typeInitFirst">Whether a hit under a type initializer routes warm first.</param>
    public static SuiteRoutes Route(IReadOnlyList<Mutant> catalog, CoverageData coverage, bool several,
        BaselineOutcomeView recheck, int workers, int coldRunMs, IReadOnlySet<int>? rememberedFirstTouch,
        IReadOnlySet<int> markedFirstTouch, bool typeInitFirst, RunUi ui, VerdictLedger ledger)
    {
        // Type-initialization code: .cctor bodies and initializers by name, plus the helpers only
        // they reach (StaticInitReach in csc-mutato). Each runs once per process, before any warm
        // mutant is active, so a warm lane would report it Survived without ever running it.
        // A lazy static initialization (LazyStaticInit) runs its check on every call, but only
        // the first decides anything, and a warm lane has made that one before the mutant is active.
        var cold = catalog.Where(m => m.RunsOncePerProcess).ToList();
        var warm = catalog.Where(m => !m.RunsOncePerProcess).ToList();

        // A static-init-only helper is routed cold by inference, unlike a .cctor body, so it only
        // needs the cold run if the coverage pass saw it execute. One it never saw (a branch
        // initialization never takes, a type no test touches) stays warm, where it is scored
        // NoCoverage: a green cold run would call it a survivor though the site never ran.
        // Initialization during discovery still counts: coverage records it under "*".
        // A lazy static initialization is routed the same way, by syntax, and owes the same coverage.
        // In a run with several suites a .cctor body owes it too (ADR 0002): a suite whose tests never load the type
        // would pay a full-suite cold run for it and score a survivor it never ran.
        var unrunHelpers = cold.Where(
            m => (several || m.IsStaticInit || m.IsLazyInit) && !coverage.Map.ContainsKey(m.Id)).ToList();
        if (unrunHelpers.Count > 0)
        {
            var back = unrunHelpers.ToHashSet();
            cold.RemoveAll(back.Contains);
            warm.AddRange(unrunHelpers);
        }

        // "*" is the runtime's process sentinel: the mutant executed where no test was
        // attributable — fixture construction, ASP.NET host startup, TestServer request
        // threads (the ambient test context doesn't flow there). No uid list can re-run
        // that context: a warm host matches nothing on "*", runs zero tests, and the
        // passed-count gate can only guess. Like .cctor mutants these are not warm-schedulable — replay each
        // against the FULL suite in a fresh process (the cold phase), where startup
        // re-executes and the verdict is observed, not inferred.
        //
        // That reasoning needs the mutant to have ONLY "*". One that also has named covering tests
        // can be run warm against those first: a test failing there is an observed kill, so
        // only a mutant that gets through them still owes the cold run that replays "*".
        var starCovered = warm.Where(
            m => coverage.Map.TryGetValue(m.Id, out var u) && u.Contains(CoverageMap.Sentinel)).ToList();
        if (starCovered.Count > 0)
        {
            var starOnly = starCovered.Where(m => coverage.Map[m.Id].Length == 1).ToList();
            var reroute = starOnly.ToHashSet();
            warm.RemoveAll(reroute.Contains);
            cold.AddRange(starOnly);
            ui.Note(
                $"  {starCovered.Count} mutant(s) covered outside any test context (fixture/app-startup) → {starOnly.Count} cold full-suite runs, "
                + $"{starCovered.Count - starOnly.Count} warm first on their named tests, cold only if they survive");
        }

        // First-touch-only reroute. Diff the two unmutated coverage passes: a mutant
        // covered in pass 1 and absent in pass 2 lives in code that executes ONCE per process —
        // behind a static memo, a Lazy<T>, one-time registration. A warm lane can never evaluate it
        // honestly, because by the time the lane reaches it some earlier mutant has already filled
        // the cache: the mutation goes inert (a false Survivor), and the leftovers it froze go on to
        // falsely kill the equivalent mutants that share the lane. This generalises the .cctor
        // reroute above from a NAME CHECK to a MEASUREMENT, so it also catches the cases a name
        // cannot see. The fix is the same: evaluate them in a fresh process, where they are the
        // first toucher and the verdict is observed rather than inferred.
        var firstTouch = new FirstTouchScan(
            recheck,
            coverage.Map,
            warm,
            cold,
            workers,
            coldRunMs,
            rememberedFirstTouch,
            markedFirstTouch);
        firstTouch.Apply(ui);

        // After the scan: one it just moved cold is decided there and has nothing to confirm.
        // A kill by a test that reached its mutant only off its own flow still repeats in a fresh worker, as
        // warm-first ones do: work an earlier test left running in the lane could have reached it instead.
        var (warmFirst, offFlow) = CoverageMap.RouteByAttribution(
            warm,
            typeInitFirst ? coverage : coverage with { TypeInit = new HashSet<int>() },
            firstTouch.AllFirstTouch);
        if (offFlow.Count > 0)
        {
            ui.Note(
                $"  {offFlow.Count} mutant(s) hit off their test's async flow, attributed to the test running then → warm, no cold run");
        }
        var typeInit = warmFirst.Where(m => coverage.TypeInit.Contains(m.Id)
            && !(coverage.Map.TryGetValue(m.Id, out var tests) && tests.Contains(CoverageMap.Sentinel)))
            .Select(m => m.Id).ToHashSet();
        if (typeInit.Count > 0)
        {
            ui.Note($"  {typeInit.Count} mutant(s) also ran under a type initializer, whose result other tests read without "
                + "being credited → warm first on their named tests, cold only if they survive");
        }

        var warmCovered = CoverageMap.MarkCoverage(warm, coverage.Map, ledger);
        var warmFirstRouted = warmFirst.Select(m => m.Id).ToHashSet();
        var routeOf = new Dictionary<int, HistoryRoute>();
        foreach (var m in warmCovered)
        {
            routeOf[m.Id] = warmFirstRouted.Contains(m.Id) ? HistoryRoute.WarmFirst : HistoryRoute.Warm;
        }
        foreach (var m in cold)
        {
            routeOf[m.Id] = HistoryRoute.Cold;
        }
        return new SuiteRoutes
        {
            Warm = warm,
            Cold = cold,
            WarmCovered = warmCovered,
            NoCoverage = warm.Count - warmCovered.Count,
            FirstTouch = firstTouch,
            WarmFirst = warmFirst,
            OffFlow = offFlow,
            TypeInitFirst = typeInit,
            WarmFirstRouted = warmFirstRouted,
            RouteOf = routeOf,
            Runs = warmCovered.Concat(cold).Select(m => m.Id).ToHashSet(),
        };
    }
}
