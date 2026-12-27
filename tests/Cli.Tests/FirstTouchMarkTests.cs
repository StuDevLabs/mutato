using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// First-touch marks in the run history. On a suite whose coverage pass runs tests in parallel, which test fills
/// a static cache first changes between runs, so the second unmutated pass finds a different first-touch set each time.
/// A mutant one pass found and the next missed would go back to a warm lane, where the cache is already full, and a
/// correct cold kill would become a false survivor. The history keeps a mark per mutant, and a run's
/// first-touch set is its own pass's answer united with the marks that still hold, so a mutant that was first-touch
/// once stays so until its member or the tests change. A kill the history saw that survives in a warm lane anyway is
/// read again in a fresh worker.
/// </summary>
public class FirstTouchMarkTests
{
    private const string Host = "xunit";
    private const string Setup = "tests=T.csproj;tf=;configuration=Debug";
    private const uint Suite = 0x5117E;
    private static readonly HistorySource Source = new("", VerdictEpoch.Engine, Host, Suite, Setup: Setup);

    private static Mutant Mut(int id, string member = "hash-of-M") => new()
    {
        Id = id,
        DeclaringType = "T",
        MethodName = "M",
        Operator = "Equality",
        Symbol = "== -> !=",
        MemberHash = member,
    };

    /// <summary>A clean second pass over <paramref name="pass1"/> whose diff file lists <paramref name="ranAgain"/>, with
    /// every covered mutant queued warm and <paramref name="marked"/> from the history.</summary>
    private static FirstTouchScan Scan(string diff, Dictionary<int, string[]> pass1, int[] ranAgain,
        IReadOnlySet<int>? marked, out List<Mutant> warm, out List<Mutant> cold, int failed = 0)
    {
        File.WriteAllLines(diff, ranAgain.Select(id => $"{id}\tA"));
        warm = pass1.Keys.Select(id => Mut(id)).ToList();
        cold = [];
        return new FirstTouchScan(
            new BaselineOutcomeView(Passed: 10, new RecheckResult(MutantsCovered: pass1.Count, Passed: 10 - failed,
                Failed: failed), diff),
            pass1, warm, cold, workers: 1, coldRunMs: 0, marked: marked);
    }

    /// <summary>A run of part of the target: its second pass ran only the tests that reach its mutants, so a mutant only
    /// the other tests reach is absent from the pass without being first-touch.</summary>
    [Test]
    public async Task A_pass_over_some_of_the_tests_answers_only_for_the_runs_own_mutants()
    {
        var diff = Path.GetTempFileName();
        try
        {
            // The run scores 1, 2 and 4; 3 is another line of the same file, which only C reaches.
            var pass1 = new Dictionary<int, string[]>
            {
                [1] = ["B", "A"],
                [2] = ["A", CoverageMap.Sentinel],
                [3] = ["C"],
            };
            var scope = SecondPassScope.Of(new HashSet<int> { 1, 2, 4 }, pass1);
            await Assert.That(scope.Tests).IsEquivalentTo(new[] { "A", "B" });
            File.WriteAllLines(diff, ["1\tA"]);

            var scan = new FirstTouchScan(
                new BaselineOutcomeView(Passed: 10, new RecheckResult(1, Passed: 2, Failed: 0, Expected: 2), diff,
                    Scope: scope),
                pass1, [Mut(1), Mut(2)], [], workers: 1, coldRunMs: 0);

            await Assert.That(scan.Idempotent).IsTrue();
            await Assert.That(scan.AllFirstTouch).IsEquivalentTo(new[] { 2 });
        }
        finally
        {
            File.Delete(diff);
        }
    }

    [Test]
    public async Task A_run_whose_pass_misses_a_marked_mutant_still_reroutes_it_cold()
    {
        var diff = Path.GetTempFileName();
        try
        {
            // Mutants 1 and 2 sit in a cache's fill; 3 runs on every call. This run's pass saw 1 run again (another test
            // filled the cache first), so its own answer is {2}. The history marked 1 in an earlier run.
            var pass1 = new Dictionary<int, string[]> { [1] = ["A"], [2] = ["B"], [3] = ["A"], [4] = ["A"] };
            var scan = Scan(diff, pass1, ranAgain: [1, 3, 4], marked: new HashSet<int> { 1, 9 }, out var warm,
                out var cold);
            await Assert.That(scan.AllFirstTouch).IsEquivalentTo(new[] { 1, 2 });
            await Assert.That(scan.Found).IsEqualTo(2);
            // 9 is marked but nothing covers it this run: there is nothing to reroute.
            await Assert.That(scan.FromHistory).IsEqualTo(1);

            scan.Apply(new PlainRunUi(TimeProvider.System));
            await Assert.That(cold.Select(m => m.Id)).IsEquivalentTo(new[] { 1, 2 });
            await Assert.That(warm.Select(m => m.Id)).IsEquivalentTo(new[] { 3, 4 });
            // The pass itself was clean, and its answer for the build record now carries the union too.
            await Assert.That(scan.Answer).IsEqualTo(RecheckAnswer.Clean);
        }
        finally
        {
            File.Delete(diff);
        }
    }

    [Test]
    public async Task A_pass_that_failed_reroutes_nothing_however_the_history_marked_it()
    {
        var diff = Path.GetTempFileName();
        try
        {
            // A suite that isn't idempotent invalidates every warm verdict; the marks don't make the run trustworthy.
            var scan = Scan(diff, new() { [1] = ["A"] }, ranAgain: [1], marked: new HashSet<int> { 1 }, out _,
                out var cold, failed: 1);
            scan.Apply(new PlainRunUi(TimeProvider.System));
            await Assert.That(scan.Found).IsEqualTo(0);
            await Assert.That(cold).IsEmpty();
        }
        finally
        {
            File.Delete(diff);
        }
    }

    [Test]
    public async Task A_mark_round_trips_and_carries_through_runs_that_see_it_and_runs_that_dont()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cli-tests", "first-touch-mark", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "history.bin");
            var key = RunHistory.FirstTouchKey(Suite, "hash-of-M");
            var today = RunHistory.Today(TimeProvider.System);
            var h1 = new RunHistory().Next(new Dictionary<ulong, HistoryEntry>
            {
                [1] = new(HistoryVerdict.Killed, Killer: 5, Route: HistoryRoute.Cold, Covering: 3, FirstTouch: key),
                [2] = new(HistoryVerdict.Survived, Route: HistoryRoute.Cold, Covering: 3, FirstTouch: key),
            }, Source, today);
            h1.Write(path);
            var back = RunHistory.Load(path, TextWriter.Null);
            await Assert.That(back.Entries[1].FirstTouch).IsEqualTo(key);
            await Assert.That(back.Entries[1]).IsEqualTo(h1.Entries[1]);

            // Run 2 observes mutant 1 again with the mark and doesn't see mutant 2 at all.
            var h2 = back.Next(new Dictionary<ulong, HistoryEntry>
            {
                [1] = new(HistoryVerdict.Killed, Killer: 5, Route: HistoryRoute.Cold, Covering: 3, FirstTouch: key),
            }, Source, today);
            await Assert.That(h2.Entries[1].FirstTouch).IsEqualTo(key);
            await Assert.That(h2.Entries[1].Streak).IsEqualTo(2);
            await Assert.That(h2.Entries[2].FirstTouch).IsEqualTo(key);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task A_mark_holds_only_under_the_same_member_suite_engine_host_and_setup()
    {
        var key = RunHistory.FirstTouchKey(Suite, "hash-of-M");
        var marked = new HistoryEntry(HistoryVerdict.Killed, Killer: 5, Route: HistoryRoute.Cold, Covering: 3,
            Source: Source, FirstTouch: key);
        await Assert.That(RunHistory.MarkedFirstTouch(marked, key, Host, Setup)).IsTrue();
        // Its own member edited, or any test renamed, added or edited (the suite fingerprint covers their code).
        await Assert.That(RunHistory.MarkedFirstTouch(marked, RunHistory.FirstTouchKey(Suite, "edited"), Host, Setup))
            .IsFalse();
        await Assert.That(RunHistory.MarkedFirstTouch(marked, RunHistory.FirstTouchKey(Suite + 1, "hash-of-M"), Host,
            Setup)).IsFalse();
        await Assert.That(RunHistory.MarkedFirstTouch(marked, key, "nunit", Setup)).IsFalse();
        await Assert.That(RunHistory.MarkedFirstTouch(marked, key, Host, Setup + ";selection=x")).IsFalse();
        await Assert.That(RunHistory.MarkedFirstTouch(marked with { Source = Source with { Engine = "0.0" } }, key,
            Host, Setup)).IsFalse();
        await Assert.That(RunHistory.MarkedFirstTouch(marked with { FirstTouch = null }, key, Host, Setup)).IsFalse();
        // Not a covering key: a first-touch mutant's covering tests are whichever filled the cache first.
        await Assert.That(key).IsNotEqualTo(RunHistory.Covering(["A"], "hash-of-M"));
    }

    [Test]
    public async Task Two_runs_with_different_first_touch_sets_keep_the_union()
    {
        // Run 1's pass found {1, 2}, run 2's finds {2}: the history layer between them, as the orchestrator uses it.
        var mutants = new[] { Mut(1), Mut(2), Mut(3) };
        var keys = new Dictionary<int, ulong> { [1] = 101, [2] = 102, [3] = 103 };
        var pass1 = new Dictionary<int, string[]> { [1] = ["A"], [2] = ["B"], [3] = ["A"] };
        var diff = Path.GetTempFileName();
        try
        {
            var run1 = Scan(diff, pass1, ranAgain: [3], marked: new HashSet<int>(), out _, out _);
            await Assert.That(run1.AllFirstTouch).IsEquivalentTo(new[] { 1, 2 });
            var history = new RunHistory().Next(
                mutants.ToDictionary(m => keys[m.Id], m => new HistoryEntry(
                    run1.AllFirstTouch.Contains(m.Id) ? HistoryVerdict.Killed : HistoryVerdict.Survived,
                    Killer: run1.AllFirstTouch.Contains(m.Id) ? 7u : null,
                    Route: run1.AllFirstTouch.Contains(m.Id) ? HistoryRoute.Cold : HistoryRoute.Warm, Covering: 3,
                    FirstTouch: run1.AllFirstTouch.Contains(m.Id)
                        ? RunHistory.FirstTouchKey(Suite, m.MemberHash)
                        : null)),
                Source, RunHistory.Today(TimeProvider.System));

            var marked = mutants.Where(m => history.Entries.TryGetValue(keys[m.Id], out var e)
                    && RunHistory.MarkedFirstTouch(e, RunHistory.FirstTouchKey(Suite, m.MemberHash), Host, Setup))
                .Select(m => m.Id).ToHashSet();
            var run2 = Scan(diff, pass1, ranAgain: [1, 3], marked, out _, out var cold);
            run2.Apply(new PlainRunUi(TimeProvider.System));
            await Assert.That(cold.Select(m => m.Id)).IsEquivalentTo(new[] { 1, 2 });
            await Assert.That(run2.FromHistory).IsEqualTo(1);
        }
        finally
        {
            File.Delete(diff);
        }
    }

    [Test]
    public async Task A_survivor_contradicts_last_runs_kill_only_under_the_same_code_and_tests()
    {
        const uint covering = 1, coldCovering = 2;
        var warmKill = new HistoryEntry(HistoryVerdict.Killed, Killer: 5, Route: HistoryRoute.Warm, Covering: covering,
            Source: Source);
        await Assert.That(Killed(warmKill)).IsTrue();
        await Assert.That(Killed(warmKill with { Verdict = HistoryVerdict.Hung, Killer = null })).IsTrue();
        await Assert.That(Killed(warmKill with { Verdict = HistoryVerdict.Survived, Killer = null })).IsFalse();
        await Assert.That(Killed(warmKill with { Covering = 9 })).IsFalse();
        await Assert.That(Killed(warmKill with { Source = Source with { Host = "nunit" } })).IsFalse();
        await Assert.That(Killed(warmKill with { Source = Source with { Setup = "other" } })).IsFalse();
        await Assert.That(Killed(warmKill with { Source = Source with { Engine = "0.0" } })).IsFalse();

        // Cold last run (a first-touch mutant this run's pass missed): the same member under the same suite.
        var coldKill = warmKill with { Route = HistoryRoute.Cold, Covering = coldCovering };
        await Assert.That(Killed(coldKill)).IsTrue();
        await Assert.That(Killed(coldKill with { Covering = 9 })).IsFalse();
        await Assert.That(Killed(coldKill with { Source = Source with { Suite = Suite + 1 } })).IsFalse();
        // A warm-first route moves with its outside-any-test coverage: nothing says the same tests decided it.
        await Assert.That(Killed(warmKill with { Route = HistoryRoute.WarmFirst })).IsFalse();

        // A first-touch mutant left warm: its covering tests moved (whichever filled the cache first), but the mark
        // says the same member and suite decided it.
        var mark = RunHistory.FirstTouchKey(Suite, "hash-of-M");
        var firstTouchKill = warmKill with { Covering = 9, FirstTouch = mark };
        await Assert.That(Killed(firstTouchKill)).IsFalse();
        await Assert.That(RunHistory.KilledLastRun(firstTouchKill, covering, HistoryRoute.Warm, coldCovering, Suite,
            Host, Setup, mark)).IsTrue();
        await Assert.That(RunHistory.KilledLastRun(firstTouchKill, covering, HistoryRoute.Warm, coldCovering, Suite,
            Host, Setup, RunHistory.FirstTouchKey(Suite + 1, "hash-of-M"))).IsFalse();
        await Assert.That(RunHistory.KilledLastRun(firstTouchKill with { Source = Source with { Host = "nunit" } },
            covering, HistoryRoute.Warm, coldCovering, Suite, Host, Setup, mark)).IsFalse();

        static bool Killed(HistoryEntry e) =>
            RunHistory.KilledLastRun(e, covering, HistoryRoute.Warm, coldCovering, Suite, Host, Setup);
    }

    [Test]
    public async Task A_fresh_read_kill_stands_only_with_a_run_showing_the_test_needed_the_mutant()
    {
        // The clean replay passed in the fresh worker: the test needed the mutant to fail.
        await Assert.That(MutantDecision.KillRecheckStands(replayPassed: true, passesAloneUnmutated: false)).IsTrue();
        // The replay failed there (the mutant built a cache in that worker), but the test passes alone in a new worker
        // with no mutant: the mutant failed it. The first-touch case the read exists for.
        await Assert.That(MutantDecision.KillRecheckStands(replayPassed: false, passesAloneUnmutated: true)).IsTrue();
        // It fails alone with no mutant too (it needs a sibling's setup): no evidence, so a cold run decides.
        await Assert.That(MutantDecision.KillRecheckStands(replayPassed: false, passesAloneUnmutated: false)).IsFalse();
    }

    [Test]
    public async Task An_aborted_fresh_read_kill_stands_only_with_the_vetting_it_already_has()
    {
        // A passing clean replay vouches for a recheck's kill whatever comes after it.
        await Assert.That(MutantDecision.KillStandsOnAbort(replayPassed: true, controlFails: false, fileRead: false,
            fileControlClean: false)).IsTrue();
        // A first-touch file read also needs its file's tests to have passed with no mutant active: an abort after
        // the replay passed but before that control ran leaves it Pending.
        await Assert.That(MutantDecision.KillStandsOnAbort(replayPassed: true, controlFails: false, fileRead: true,
            fileControlClean: false)).IsFalse();
        await Assert.That(MutantDecision.KillStandsOnAbort(replayPassed: true, controlFails: false, fileRead: true,
            fileControlClean: true)).IsTrue();
        // No passing replay, or a control set to fail: nothing vouches for it on the way out.
        await Assert.That(MutantDecision.KillStandsOnAbort(replayPassed: false, controlFails: false, fileRead: true,
            fileControlClean: true)).IsFalse();
        await Assert.That(MutantDecision.KillStandsOnAbort(replayPassed: true, controlFails: true, fileRead: false,
            fileControlClean: false)).IsFalse();
    }

    [Test]
    public async Task A_mark_another_run_saved_meanwhile_survives_an_observation_without_one()
    {
        // Run B marked mutant 1 after run A read the file; A's observation carries no mark. Saving folds A's
        // observation into the file as it is now, and the mark holds while it still matches A's key for the mutant.
        var key = RunHistory.FirstTouchKey(Suite, "hash-of-M");
        var onDisk = new RunHistory().Next(new Dictionary<ulong, HistoryEntry>
        {
            [1] = new(HistoryVerdict.Killed, Killer: 5, Route: HistoryRoute.Cold, Covering: 3, FirstTouch: key),
        }, Source, RunHistory.Today(TimeProvider.System));
        var unmarked = new Dictionary<ulong, HistoryEntry>
        {
            [1] = new(HistoryVerdict.Survived, Route: HistoryRoute.Warm, Covering: 4),
        };

        var kept = onDisk.Next(unmarked, Source, RunHistory.Today(TimeProvider.System), firstTouchKeys: new Dictionary<ulong, uint>
        {
            [1] = key,
        });
        await Assert.That(kept.Entries[1].FirstTouch).IsEqualTo(key);
        await Assert.That(kept.Entries[1].Verdict).IsEqualTo(HistoryVerdict.Survived);

        // The member or a test changed since (another key), or another host or setup: the mark no longer holds.
        var moved = onDisk.Next(unmarked, Source, RunHistory.Today(TimeProvider.System), firstTouchKeys: new Dictionary<ulong, uint>
        {
            [1] = RunHistory.FirstTouchKey(Suite + 1, "hash-of-M"),
        });
        await Assert.That(moved.Entries[1].FirstTouch).IsNull();
        var otherHost = onDisk.Next(unmarked, Source with { Host = "nunit" }, RunHistory.Today(TimeProvider.System),
            firstTouchKeys: new Dictionary<ulong, uint> { [1] = key });
        await Assert.That(otherHost.Entries[1].FirstTouch).IsNull();
        await Assert.That(
            onDisk.Next(unmarked, Source, RunHistory.Today(TimeProvider.System)).Entries[1].FirstTouch).IsNull();
    }

    [Test]
    public async Task Only_a_named_kill_of_a_fresh_read_can_stand_and_only_a_clean_pass_survives()
    {
        static FreshReadEnd Read(int failed = 0, bool cancelled = false, bool underRan = false, bool named = false) =>
            MutantDecision.FreshRead(
                new RunResult(1, underRan ? 1 : 2, failed, cancelled, KilledBy: named ? "T.Kills" : null), tests: 2);

        await Assert.That(Read()).IsEqualTo(FreshReadEnd.Passed);
        // A named test failed: the clean replay, or its vet, decides whether the kill stands.
        await Assert.That(Read(failed: 1, named: true)).IsEqualTo(FreshReadEnd.NamedKill);
        // Nothing to vouch for a kill, so none is taken from the read: a cold full-suite run decides.
        await Assert.That(Read(failed: 1)).IsEqualTo(FreshReadEnd.Unvouched);
        await Assert.That(Read(cancelled: true)).IsEqualTo(FreshReadEnd.Unvouched);
        await Assert.That(Read(failed: 1, cancelled: true, named: true)).IsEqualTo(FreshReadEnd.Unvouched);
        await Assert.That(Read(underRan: true)).IsEqualTo(FreshReadEnd.Unvouched);
        await Assert.That(MutantDecision.FreshRead(null, tests: 2)).IsEqualTo(FreshReadEnd.Unvouched);
    }

    [Test]
    public async Task A_fresh_read_sent_cold_is_recorded_as_a_cold_verdict_and_reused_only_under_the_same_suite()
    {
        const uint warmCovering = 1, coldCovering = 2;
        await Assert.That(RunHistory.ObservedAs(HistoryRoute.Warm, warmCovering, wentCold: false, coldCovering))
            .IsEqualTo((HistoryRoute.Warm, warmCovering));
        var (route, covering) = RunHistory.ObservedAs(HistoryRoute.Warm, warmCovering, wentCold: true, coldCovering);
        await Assert.That((route, covering)).IsEqualTo((HistoryRoute.Cold, coldCovering));

        // Why it matters: the whole suite decided the survivor, so a change to any test must re-run it. Kept as warm, it
        // would be reused next run after a test outside its covering set changed.
        var asCold = new HistoryEntry(HistoryVerdict.Survived, Route: route, Covering: covering, Source: Source);
        var asWarm = asCold with { Route = HistoryRoute.Warm, Covering = warmCovering };
        var history = new RunHistory();
        await Assert.That(
            history.CanReuse(asCold, coldCovering, HistoryRoute.Cold, Host, Suite, setup: Setup)).IsTrue();
        await Assert.That(history.CanReuse(asCold, coldCovering, HistoryRoute.Cold, Host, Suite + 1, setup: Setup))
            .IsFalse();
        await Assert.That(history.CanReuse(asWarm, warmCovering, HistoryRoute.Warm, Host, Suite + 1, setup: Setup))
            .IsTrue();
    }

    [Test]
    public async Task A_mark_found_for_a_reused_verdict_is_saved_on_its_entry()
    {
        var key = RunHistory.FirstTouchKey(Suite, "hash-of-M");
        var before = new RunHistory().Next(new Dictionary<ulong, HistoryEntry>
        {
            [1] = new(HistoryVerdict.Survived, Route: HistoryRoute.Warm, Covering: 4),
            [2] = new(HistoryVerdict.Survived, Route: HistoryRoute.Warm, Covering: 4),
        }, Source, RunHistory.Today(TimeProvider.System) - 1);

        // This run reused both verdicts (observed nothing) and its pass found mutant 1 first-touch only.
        var next = before.Next(new Dictionary<ulong, HistoryEntry>(), Source, RunHistory.Today(TimeProvider.System),
            reusedMarks: new Dictionary<ulong, uint> { [1] = key, [9] = key });
        await Assert.That(next.Entries[1]).IsEqualTo(before.Entries[1] with { FirstTouch = key });
        await Assert.That(next.Entries[2]).IsEqualTo(before.Entries[2]);
        // A mark for a mutant the history has no entry for makes none.
        await Assert.That(next.Entries.ContainsKey(9)).IsFalse();
        await Assert.That(RunHistory.MarkedFirstTouch(next.Entries[1], key, Host, Setup)).IsTrue();
    }

    [Test]
    public async Task A_reused_mark_goes_only_on_an_entry_from_this_runs_engine_host_and_setup()
    {
        var key = RunHistory.FirstTouchKey(Suite, "hash-of-M");
        // Another worktree's run, under another setup or host, wrote entries 2 and 3 after this run read the file; 4 has no
        // source at all.
        var before = new RunHistory().Next(new Dictionary<ulong, HistoryEntry>
        {
            [1] = new(HistoryVerdict.Survived, Route: HistoryRoute.Warm, Covering: 4),
        }, Source, RunHistory.Today(TimeProvider.System) - 1);
        before = before.Next(new Dictionary<ulong, HistoryEntry>
        {
            [2] = new(HistoryVerdict.Survived, Route: HistoryRoute.Warm, Covering: 4),
        }, Source with { Setup = Setup + ";selection=x" }, RunHistory.Today(TimeProvider.System) - 1);
        before = before.Next(new Dictionary<ulong, HistoryEntry>
        {
            [3] = new(HistoryVerdict.Survived, Route: HistoryRoute.Warm, Covering: 4),
        }, Source with { Host = "nunit" }, RunHistory.Today(TimeProvider.System) - 1);
        before.Entries[4] = new HistoryEntry(HistoryVerdict.Survived, Route: HistoryRoute.Warm, Covering: 4,
            SeenDay: RunHistory.Today(TimeProvider.System) - 1);

        var next = before.Next(new Dictionary<ulong, HistoryEntry>(), Source, RunHistory.Today(TimeProvider.System),
            reusedMarks: new Dictionary<ulong, uint> { [1] = key, [2] = key, [3] = key, [4] = key });
        await Assert.That(next.Entries[1].FirstTouch).IsEqualTo(key);
        await Assert.That(next.Entries[2]).IsEqualTo(before.Entries[2]);
        await Assert.That(next.Entries[3]).IsEqualTo(before.Entries[3]);
        await Assert.That(next.Entries[4]).IsEqualTo(before.Entries[4]);
    }

    [Test]
    public async Task A_fresh_reads_timeout_sent_cold_is_not_also_requeued_warm()
    {
        // A warm timeout is re-run once later in the sweep.
        await Assert.That(MutantDecision.RequeuesTimeout(cancelled: true, deferredCold: false, requeuedBefore: false))
            .IsTrue();
        await Assert.That(MutantDecision.RequeuesTimeout(cancelled: true, deferredCold: false, requeuedBefore: true))
            .IsFalse();
        // A fresh read's timeout went on to a cold run, which decides it; a warm rerun as well would race it.
        await Assert.That(MutantDecision.RequeuesTimeout(cancelled: true, deferredCold: true, requeuedBefore: false))
            .IsFalse();
        await Assert.That(MutantDecision.RequeuesTimeout(cancelled: false, deferredCold: false, requeuedBefore: false))
            .IsFalse();
    }
}
