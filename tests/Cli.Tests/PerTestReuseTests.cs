using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The survivor rule of <c>--reuse</c>, test by test: a survivor whose covering tests it has all survived already is
/// taken from the history, one with new or changed tests runs against those alone, and a kill always runs.
/// </summary>
public class PerTestReuseTests
{
    private const uint Member = 77;
    private static readonly HistorySource Source = new("", VerdictEpoch.Engine, "xunit", 5, Setup: "s");
    private static readonly TestNames Names = new(new Dictionary<string, string>());

    private static ulong Key(string test, string code = "code") => TestSet.KeyOf("Tests", test, code);

    private static HistoryEntry Survivor(params ulong[] survived) => new(HistoryVerdict.Survived,
        Route: HistoryRoute.Warm, Covering: 1, Source: Source, Tests: TestSet.Of(survived), Member: Member);

    private static Mutant M(int id) => new()
    {
        Id = id,
        DeclaringType = "Calc",
        MethodName = "Add",
        Operator = "Arithmetic",
        Symbol = "+  ->  -",
        MemberHash = "m",
    };

    private static SuiteDecision Decision => new(1, HistoryRoute.Warm, 5, "s", "xunit");

    /// <summary>One mutant whose history is <paramref name="e"/>, put through reuse with <paramref name="left"/> of its
    /// three covering tests not yet survived.</summary>
    private static (ReuseOutcome Outcome, VerdictLedger Ledger) Reuse(HistoryEntry e, string[] left,
        bool mayNarrow = true, uint runs = 1)
    {
        // Key 2 against run 1: not its turn to be re-checked.
        var file = new RunHistory { Runs = runs };
        file.Entries[2] = e with { SeenRun = runs };
        var history = new LoadedHistory("", file, new Dictionary<int, ulong> { [1] = 2 }, [], "");
        var ledger = new VerdictLedger();
        List<Mutant> warm = [M(1)];
        var outcome = HistoryReuse.Reuse(history, warm, [], (_, _) => Decision,
            (_, was, _) => was.Tests is null ? null : new SurvivorTests(left, 3, mayNarrow), 10, ledger,
            new PlainRunUi(TimeProvider.System), 0);
        return (outcome, ledger);
    }

    [Test]
    public async Task A_survivor_with_no_test_left_to_run_is_reused()
    {
        var (o, ledger) = Reuse(Survivor(1, 2, 3), []);

        await Assert.That(o.Reused).IsEquivalentTo([1]);
        await Assert.That(o.Survivors).IsEqualTo(1);
        await Assert.That(o.Narrowed).IsEmpty();
        await Assert.That(ledger.StatusOf(1)).IsEqualTo(MutantStatus.Survived);
    }

    [Test]
    public async Task A_survivor_with_some_tests_left_runs_those_alone()
    {
        var (o, ledger) = Reuse(Survivor(1, 2), ["c"]);

        await Assert.That(o.Reused).IsEmpty();
        await Assert.That(o.Narrowed[1]).IsEquivalentTo(["c"]);
        await Assert.That(ledger.StatusOf(1)).IsEqualTo(MutantStatus.Pending);
    }

    [Test]
    public async Task A_survivor_runs_all_its_tests_where_the_few_cannot_decide_it()
    {
        // Every test is new, the few can't stand for the whole, or it is the mutant's turn to be read in full.
        await Assert.That(Reuse(Survivor(), ["a", "b", "c"]).Outcome.Narrowed).IsEmpty();
        await Assert.That(Reuse(Survivor(1, 2), ["c"], mayNarrow: false).Outcome.Narrowed).IsEmpty();
        var itsTurn = Reuse(Survivor(1, 2), ["c"], runs: 2).Outcome;
        await Assert.That(itsTurn.Narrowed).IsEmpty();
        await Assert.That(itsTurn.Reused).IsEmpty();
        // Its verdict may move with its tests, so it is not compared with what the history said.
        await Assert.That(itsTurn.Rechecked).IsEmpty();
        // With nothing left to run, its turn is the recheck the history is held to.
        await Assert.That(Reuse(Survivor(1, 2, 3), [], runs: 2).Outcome.Rechecked.Keys).IsEquivalentTo([1]);
    }

    [Test]
    public async Task A_kill_is_run_however_often_it_was_seen()
    {
        var killed = new HistoryEntry(HistoryVerdict.Killed, Killer: 3, Route: HistoryRoute.Warm, Covering: 1,
            Streak: HistoryEntry.MaxCount, Source: Source);
        var (o, ledger) = Reuse(killed, []);

        await Assert.That(o.Reused).IsEmpty();
        await Assert.That(ledger.StatusOf(1)).IsEqualTo(MutantStatus.Pending);
    }

    [Test]
    public async Task Only_a_steady_warm_survivor_with_its_member_and_setup_unchanged_is_compared_test_by_test()
    {
        static bool Compares(HistoryEntry e, uint? member = Member, HistoryRoute route = HistoryRoute.Warm,
            string host = "xunit", string setup = "s", string? setups = null) =>
            RunHistory.CanCompareTests(e, member, route, host, setup, setups ?? setup);

        var e = Survivor(1);
        await Assert.That(Compares(e)).IsTrue();
        await Assert.That(Compares(e with { Verdict = HistoryVerdict.Killed })).IsFalse();
        await Assert.That(Compares(e with { Flips = 1 })).IsFalse();
        await Assert.That(Compares(e with { Tests = null })).IsFalse();
        await Assert.That(Compares(e with { Source = Source with { Engine = "epoch-0" } })).IsFalse();
        await Assert.That(Compares(e, member: 78)).IsFalse();
        await Assert.That(Compares(e, member: null)).IsFalse();
        await Assert.That(Compares(e, route: HistoryRoute.Cold)).IsFalse();
        await Assert.That(Compares(e, route: HistoryRoute.WarmFirst)).IsFalse();
        await Assert.That(Compares(e, host: "mtp")).IsFalse();
        await Assert.That(Compares(e, setup: "other")).IsFalse();
        // Another suite decides it too, now or then.
        await Assert.That(Compares(e, setups: "s+t")).IsFalse();
        await Assert.That(Compares(e with { Sources = [Source, Source with { Setup = "t" }] })).IsFalse();
    }

    [Test]
    public async Task A_test_is_left_to_run_when_new_changed_or_not_told_apart()
    {
        var survived = TestSet.Of([Key("a"), Key("b"), Key("gone")]);
        var keys = new Dictionary<string, ulong?>
        {
            ["a"] = Key("a"),
            ["b"] = Key("b", "edited"),
            ["new"] = Key("new"),
            ["twin"] = null,
        };

        await Assert.That(survived.Missing(["twin", "a", "b", "new"], u => keys[u]))
            .IsEquivalentTo(["twin", "b", "new"]);
        // A test that no longer covers it leaves nothing to run.
        await Assert.That(survived.Missing(["a"], u => keys[u])).IsEmpty();
    }

    [Test]
    public async Task Tests_that_share_a_class_and_a_name_are_told_apart_from_nothing()
    {
        var names = new TestNames(new Dictionary<string, string> { ["1"] = "Row", ["2"] = "Row", ["3"] = "Row" });
        var classes = new Dictionary<string, string> { ["1"] = "A", ["2"] = "A", ["3"] = "B" };

        await Assert.That(TestSet.SharedNames(["1", "2", "3", "3"], classes, names)).IsEquivalentTo(["1", "2"]);
    }

    [Test]
    public async Task A_test_key_holds_its_class_its_name_and_its_code()
    {
        await Assert.That(TestSet.KeyOf("A", "T", "c")).IsEqualTo(TestSet.KeyOf("A", "T", "c"));
        await Assert.That(new[]
        {
            TestSet.KeyOf("A", "T", "c"),
            TestSet.KeyOf("B", "T", "c"),
            TestSet.KeyOf("A", "U", "c"),
            TestSet.KeyOf("A", "T", "d"),
            TestSet.KeyOf("AT", "", "c"),
            TestSet.KeyOf("A", "Tc", ""),
        }.Distinct().Count()).IsEqualTo(6);
    }

    [Test]
    public async Task Sets_share_one_table_and_read_back_as_they_were()
    {
        ulong[][] sets = [
            [],
            [9],
            [1, 2, 3, 4, 5],
            [2, 3, 5, 9],
            [.. Enumerable.Range(0, 400).Select(i => (ulong)i * 7)]
        ];
        var table = new TestSetTable(sets.Concat(sets).Select(TestSet.Of));

        // The repeats cost nothing.
        await Assert.That(table.Sets.Count).IsEqualTo(sets.Length);
        await Assert.That(table.Keys.Distinct().Count()).IsEqualTo(table.Keys.Length);
        foreach (var keys in sets)
        {
            var set = TestSet.Of(keys);
            var back = TestSet.Packed(table.Keys, table.Sets[table.IndexOf(set)]);
            await Assert.That(back).IsEqualTo(set);
            await Assert.That(back!.Keys().SequenceEqual(keys.Order())).IsTrue();
        }
    }

    [Test]
    public async Task A_damaged_set_reads_as_none()
    {
        ulong[] table = [1, 2, 3];
        await Assert.That(TestSet.Packed(table, [0, 2])!.Keys().SequenceEqual(table)).IsTrue();
        // Past the table, cut short, and a varint that never ends.
        await Assert.That(TestSet.Packed(table, [0, 3])).IsNull();
        await Assert.That(TestSet.Packed(table, [1])).IsNull();
        await Assert.That(TestSet.Packed(table, [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF])).IsNull();
    }

    /// <summary>What a run that survived mutant 1 records, over a history last fully read on day 100, run 3 of
    /// 9.</summary>
    private static HistoryEntry Observed(IReadOnlySet<int> narrowed, bool wentCold = false) =>
        Next(narrowed, wentCold).Entries[2];

    private static RunHistory Next(IReadOnlySet<int> narrowed, bool wentCold = false, int today = 120, uint later = 0)
    {
        var file = new RunHistory { Runs = 9 };
        file.Entries[2] = Survivor(1) with { SeenDay = 100, SeenRun = 3 };
        var history = new LoadedHistory("", file, new Dictionary<int, ulong> { [1] = 2 }, [], "");
        var ledger = new VerdictLedger();
        ledger.Record(1, MutantStatus.Survived);
        List<Mutant> catalog = [M(1)];
        var observed = HistoryReuse.ObserveVerdicts(history, catalog, ledger.Snapshot(catalog), Names,
            new Dictionary<int, HistoryRoute> { [1] = HistoryRoute.Warm }, _ => 1, new Dictionary<int, byte>(),
            new HashSet<int>(), _ => null, wentCold ? new HashSet<int> { 1 } : new HashSet<int>(), _ => 1,
            new HashSet<int>(), testsOf: _ => TestSet.Of([1, 2]), narrowed: narrowed);
        // Other runs may have saved since this one read the file.
        var saved = new RunHistory { Runs = file.Runs + later };
        saved.Entries[2] = file.Entries[2];
        return saved.Next(observed.ToDictionary(kv => kv.Key, kv => kv.Value.Entry), Source, today);
    }

    [Test]
    public async Task A_survivor_is_recorded_with_all_its_tests_and_the_age_of_its_last_full_read()
    {
        var full = Observed(new HashSet<int>());
        await Assert.That(full.Tests).IsEqualTo(TestSet.Of([1, 2]));
        await Assert.That(full.Member).IsEqualTo(RunHistory.MemberKey("m"));
        await Assert.That(full.SeenDay).IsEqualTo(120);

        var few = Observed(new HashSet<int> { 1 });
        await Assert.That(few.Tests).IsEqualTo(full.Tests);
        await Assert.That(few.SeenDay).IsEqualTo(100);
        await Assert.That(few.SeenRun).IsEqualTo(3u);
        await Assert.That(few.Narrowed).IsFalse();
        await Assert.That(Next(new HashSet<int> { 1 }, later: 4).Entries[2].SeenRun).IsEqualTo(3u);
    }

    [Test]
    public async Task A_narrowed_survivor_does_not_outlive_its_last_full_read()
    {
        const int kept = 100 + RunHistory.RetainDays;
        await Assert.That(Next(new HashSet<int> { 1 }, today: kept).Entries.Keys).Contains(2UL);
        await Assert.That(Next(new HashSet<int> { 1 }, today: kept + 1).Entries).IsEmpty();
        await Assert.That(Next(new HashSet<int>(), today: kept + 1).Entries.Keys).Contains(2UL);
    }

    [Test]
    public async Task A_survivor_the_whole_suite_decided_records_no_tests()
    {
        var cold = Observed(new HashSet<int>(), wentCold: true);

        await Assert.That(cold.Route).IsEqualTo(HistoryRoute.Cold);
        await Assert.That(cold.Tests).IsNull();
        await Assert.That(cold.Member).IsNull();
    }

    [Test]
    public async Task A_few_tests_decide_a_survivor_that_passes_them_or_a_kill_that_needs_the_mutant()
    {
        var passed = new RunResult(1, 2, 0, Cancelled: false);
        var failed = new RunResult(1, 1, 1, Cancelled: false, KilledBy: "T");

        static bool Stands(RunResult? r, bool toCold = false, bool vouched = false) =>
            MutantDecision.NarrowedStands(r, 2, toCold, vouched);

        await Assert.That(Stands(passed)).IsTrue();
        await Assert.That(Stands(failed, vouched: true)).IsTrue();
        await Assert.That(Stands(failed)).IsFalse();
        await Assert.That(Stands(failed with { GuardKill = true }, vouched: true)).IsFalse();
        await Assert.That(Stands(failed with { Detail = nameof(MutationTimeoutException) }, vouched: true)).IsFalse();
        await Assert.That(Stands(passed with { Passed = 1 })).IsFalse();
        await Assert.That(Stands(passed with { Cancelled = true })).IsFalse();
        await Assert.That(Stands(passed, toCold: true)).IsFalse();
        await Assert.That(Stands(null)).IsFalse();
    }

    [Test]
    public async Task A_survivors_reason_says_which_tests_it_left_out()
    {
        var passed = new RunResult(1, 3, 0, Cancelled: false);

        await Assert.That(VerdictReason.Warm("warm lane", passed, 10, leftOut: 44)).IsEqualTo(
            "warm lane: all 3 new or changed covering test(s) passed; it survived the other 44 in an earlier run");
        await Assert.That(VerdictReason.Warm("warm lane", passed, 10)).IsEqualTo(
            "warm lane: all 3 covering test(s) passed");
    }
}
