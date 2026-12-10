using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// Routing one suite's mutants from its coverage pass: which run warm in a lane, which owe a cold full-suite run in a
/// fresh process, which go warm first and cold only if they survive, and which no test reaches. A mutant routed warm
/// that the warm lane can't evaluate is a false survivor; one routed cold that never ran is a survivor it never tested.
/// </summary>
public class SuiteRoutesTests
{
    private static Mutant Mut(int id, string method = "M", bool staticInit = false, bool lazyInit = false) => new()
    {
        Id = id,
        DeclaringType = "T",
        MethodName = method,
        Operator = "Arithmetic",
        Symbol = "+ -> -",
        IsStaticInit = staticInit,
        IsLazyInit = lazyInit,
    };

    // No second unmutated pass: the first-touch scan has nothing to read, so it moves nothing.
    private static readonly BaselineOutcomeView NoRecheck = new(Passed: 1, Recheck: null, RecheckFile: null);

    private static SuiteRoutes Route(IReadOnlyList<Mutant> catalog, string[] coverageRows, bool several = false,
        bool typeInitFirst = true, VerdictLedger? ledger = null)
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllLines(file, coverageRows);
            return SuiteRoutes.Route(catalog, CoverageMap.Load(file), several, NoRecheck, workers: 2, coldRunMs: 1_000,
                rememberedFirstTouch: null, markedFirstTouch: new HashSet<int>(), typeInitFirst, new PlainRunUi(
                    TimeProvider.System),
                ledger ?? new VerdictLedger());
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static int[] Ids(IEnumerable<Mutant> ms) => ms.Select(m => m.Id).Order().ToArray();

    [Test]
    public async Task Code_that_runs_once_per_process_is_read_cold_and_the_rest_warm()
    {
        var routes = Route([Mut(1), Mut(2, ".cctor"), Mut(3, staticInit: true), Mut(4, lazyInit: true)],
            ["1\tTestA", "2\tTestA", "3\tTestA", "4\tTestA"]);

        await Assert.That(Ids(routes.Cold)).IsEquivalentTo(new[] { 2, 3, 4 });
        await Assert.That(Ids(routes.WarmCovered)).IsEquivalentTo(new[] { 1 });
        await Assert.That(routes.RouteOf[1]).IsEqualTo(HistoryRoute.Warm);
        await Assert.That(routes.RouteOf[2]).IsEqualTo(HistoryRoute.Cold);
        await Assert.That(routes.Runs.Order()).IsEquivalentTo(new[] { 1, 2, 3, 4 });
    }

    /// <summary>An initializer helper the coverage pass never saw run would pass a cold run it never took part in.
    /// A .cctor body owes the cold run regardless, unless the run has several suites and this one never loads the type.
    /// </summary>
    [Test]
    [Arguments(false, new[] { 2 })]
    [Arguments(true, new int[0])]
    public async Task Initializer_code_the_coverage_pass_never_saw_stays_warm_and_scores_NoCoverage(bool several,
        int[] cold)
    {
        var ledger = new VerdictLedger();
        var routes = Route([Mut(2, ".cctor"), Mut(3, staticInit: true), Mut(4, lazyInit: true)], [], several,
            ledger: ledger);

        await Assert.That(Ids(routes.Cold)).IsEquivalentTo(cold);
        await Assert.That(routes.WarmCovered).IsEmpty();
        await Assert.That(routes.NoCoverage).IsEqualTo(3 - cold.Length);
        await Assert.That(ledger.StatusOf(3)).IsEqualTo(MutantStatus.NoCoverage);
        await Assert.That(ledger.StatusOf(4)).IsEqualTo(MutantStatus.NoCoverage);
    }

    /// <summary>Code run outside any test (fixture or host start-up) is replayed only by a whole-suite run. With named
    /// tests too, those are tried warm first, and only a survivor there owes the cold run.</summary>
    [Test]
    public async Task A_hit_outside_any_test_goes_cold_alone_and_warm_first_beside_named_tests()
    {
        var routes = Route([Mut(1), Mut(2), Mut(3)],
            ["1\t" + CoverageMap.Sentinel, "2\tTestA\t" + CoverageMap.Sentinel, "3\tTestA"]);

        await Assert.That(Ids(routes.Cold)).IsEquivalentTo(new[] { 1 });
        await Assert.That(Ids(routes.WarmCovered)).IsEquivalentTo(new[] { 2, 3 });
        await Assert.That(Ids(routes.WarmFirst)).IsEquivalentTo(new[] { 2 });
        await Assert.That(routes.RouteOf[2]).IsEqualTo(HistoryRoute.WarmFirst);
        await Assert.That(routes.RouteOf[3]).IsEqualTo(HistoryRoute.Warm);
    }

    [Test]
    public async Task A_hit_off_its_tests_async_flow_stays_warm_with_no_cold_run()
    {
        var routes = Route([Mut(1), Mut(2)], ["1\tTestA\t" + MutantContext.OffFlow, "2\tTestA"]);

        await Assert.That(Ids(routes.OffFlow)).IsEquivalentTo(new[] { 1 });
        await Assert.That(routes.WarmFirst).IsEmpty();
        await Assert.That(routes.Cold).IsEmpty();
        await Assert.That(routes.RouteOf[1]).IsEqualTo(HistoryRoute.Warm);
    }

    /// <summary>A hit under a type initializer goes warm first, so a survivor gets the cold run that replays every
    /// test reading what the initializer built. Turned off, it is an ordinary warm mutant.</summary>
    [Test]
    [Arguments(true, new[] { 1 })]
    [Arguments(false, new int[0])]
    public async Task A_hit_under_a_type_initializer_goes_warm_first_unless_turned_off(bool on, int[] warmFirst)
    {
        var routes = Route([Mut(1), Mut(2)], ["1\tTestA\t" + MutantContext.TypeInit, "2\tTestA"], typeInitFirst: on);

        await Assert.That(Ids(routes.WarmFirst)).IsEquivalentTo(warmFirst);
        await Assert.That(routes.TypeInitFirst.Order()).IsEquivalentTo(warmFirst);
        await Assert.That(routes.Cold).IsEmpty();
    }

    [Test]
    public async Task Warm_mutants_no_test_covers_are_recorded_NoCoverage_and_not_run()
    {
        var ledger = new VerdictLedger();
        var routes = Route([Mut(1), Mut(2), Mut(3)], ["1\tTestA", "2\t"], ledger: ledger);

        await Assert.That(Ids(routes.WarmCovered)).IsEquivalentTo(new[] { 1 });
        await Assert.That(Ids(routes.Warm)).IsEquivalentTo(new[] { 1, 2, 3 });
        await Assert.That(routes.NoCoverage).IsEqualTo(2);
        await Assert.That(ledger.StatusOf(2)).IsEqualTo(MutantStatus.NoCoverage);
        await Assert.That(ledger.StatusOf(1)).IsEqualTo(MutantStatus.Pending);
        await Assert.That(routes.Runs).IsEquivalentTo(new[] { 1 });
        await Assert.That(routes.RouteOf.ContainsKey(2)).IsFalse();
    }
}
