using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Mutato.Cli.Coverage;
using Mutato.Cli.Model;
using Mutato.Cli.Presentation;
using Mutato.Cli.Setup;
using Mutato.Cli.Tracing;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Sweep;

/// <summary>The passes after the scoring sweep that read some of its mutants again: the isolation audit, the shared-failure
/// and collision rechecks, and the alone re-score of held kills.</summary>
internal static class Rechecks
{
    /// <summary>
    /// The passes that decide again what the sweep left in doubt, once nothing else runs. The order matters. Held kills
    /// have no verdict yet, and reading them can name more kills by a collision. A repeated failure is settled
    /// before the unstable tests are looked for, since those start from the kills that stand. Collision kills go last:
    /// each pass before can add one, or withdraw one.
    /// </summary>
    public static async Task AfterSweepAsync(WarmSweep sweep, SweptSuite suite, AfterSweep after, Activity? run)
    {
        await HeldAloneAsync(sweep, suite, run);
        await SharedFailuresAsync(sweep, suite, after, run);
        await UnstableTestsAsync(sweep, suite, after, run);
        await CollisionKillsAsync(sweep, suite, after, run);
    }

    /// <summary>
    /// Re-decide a deterministic slice of the warm verdicts in a second pass with a different
    /// lane composition, and report any that came out differently — see <see cref="IsolationAudit"/>
    /// for why a disagreement is proof and agreement is not.
    /// <para>
    /// The first pass stays authoritative: a divergence means neither verdict is trustworthy, and
    /// silently adopting the audit's answer would just swap one arbitrary verdict for another while
    /// making the run's output depend on whether the audit was enabled. So the audit sweep records
    /// into its own ledger — the run's ledger is never touched — and the finding is surfaced instead.
    /// </para>
    /// <para>
    /// Needs at least two lanes: with one worker there is only one process, so the second pass
    /// inherits the same frozen state and would agree with the first for the wrong reason.
    /// </para>
    /// </summary>
    /// <returns>The finding, and the audit sweep's own drift-watch counters — its workers come
    /// from the same pool as the primary sweep's, so a claim the report makes about "this run"
    /// (the bind-recurrence banner, which counts pool-wide workers) has to see them too.</returns>
    public static async Task<(IsolationAudit? Audit, WarmRecycles Recycles)> IsolationAuditAsync(
        SweptSuite suite, IReadOnlyList<Mutant> warmCovered, int percent, int lanes, Activity? run,
        long laneCeilingBytes = 0, StrongBox<WarmSweep?>? laneSweep = null)
    {
        var (ui, abort) = (suite.Ui, suite.Abort);
        if (percent <= 0 || warmCovered.Count == 0 || abort.IsCancellationRequested)
        {
            return (null, default);
        }

        if (lanes < 2)
        {
            ui.Note("  isolation audit skipped: needs ≥2 warm lanes to vary lane composition (--workers 1)");
            return (null, default);
        }

        var sample = IsolationAudit.Sample(warmCovered, percent);
        ui.Note($"  isolation audit: re-deciding {sample.Count} of {warmCovered.Count} mutants in a second pass …");

        var auditLedger = new VerdictLedger();
        var auditSweep = new WarmSweep(suite with { Ledger = auditLedger }, sample, SweepKind.Audit);
        using var phase = RunTrace.Phase(run, "audit");
        auditSweep.TracePhase = phase;
        // Its lanes share the memory with the cold runs still going, as the sweep's did.
        auditSweep.LaneCeilingBytes = laneCeilingBytes;
        if (laneSweep is not null)
        {
            laneSweep.Value = auditSweep;
        }

        await auditSweep.RunAsync(lanes);
        return (IsolationAudit.Compare(sample, suite.Ledger, auditLedger), auditSweep.Runs.Recycles);
    }

    private const int ColdRecheckSlots = 4;

    /// <summary>The kills taken as read whose failure turned out suspect (<see cref="SharedFailures{T}"/>), each
    /// decided again in a fresh worker, on no more lanes than the sweep ran. A warm-first mutant that passes there still
    /// owes the cold run its survivors get.</summary>
    private static async Task SharedFailuresAsync(WarmSweep sweep, SweptSuite suite, AfterSweep after, Activity? run)
    {
        var ledger = suite.Ledger;
        var suspects = sweep.Doubts.SharedSuspects
            .Where(m => !sweep.Cold.IsRerouted(m.Id))
            .DistinctBy(m => m.Id)
            .OrderBy(m => m.Id)
            .ToList();
        if (suspects.Count == 0)
        {
            return;
        }

        if (!SharedFailureRecheck.Withdraw(suspects.Select(m => m.Id), ledger, sweep.Doubts.CollisionKills, sweep.Doubts.CollisionWithdrawn,
                suite.Abort))
        {
            return;
        }

        using var phase = RunTrace.Phase(run, "shared-failure");
        sweep.TracePhase = phase;
        var recheck = new WarmSweep(suite with { Coverage = sweep.Doubts.AsRead(suite.Coverage) }, suspects, SweepKind.SharedFailureRecheck,
            new SweepPriors { WarmFirst = after.Priors.WarmFirst })
        { TracePhase = phase };
        await recheck.RunAsync(Math.Clamp(sweep.Runs.LanesMax, 1, suspects.Count));
        // Its kills that could be a collision are decided again with the sweep's, after this.
        foreach (var (id, kill) in recheck.Doubts.CollisionKills)
        {
            sweep.Doubts.CollisionKills[id] = kill;
        }
        // And its timeouts are the run's, for the summary's timeout totals and hard-kill breakdown.
        sweep.TakeTimeouts(recheck);
        await RunOwedColdAsync(recheck, after);
        var survived = suspects.Count(m => ledger.StatusOf(m.Id) == MutantStatus.Survived);
        var left = suspects.Count(m => ledger.StatusOf(m.Id) == MutantStatus.Pending);
        suite.Ui.Note($"  note      : {suspects.Count - left} kill(s) taken as read before their failure turned out suspect, "
            + $"re-decided in a fresh worker; {survived} of them survived there"
            + (left > 0 ? $"; {left} not re-decided (the run stopped first), left unscored." : "."));
    }

    // The cold runs a recheck's warm-first survivors owe, one at a time: a kill there gets no further recheck, so it
    // mustn't be able to collide with another process.
    private static async Task RunOwedColdAsync(WarmSweep recheck, AfterSweep after)
    {
        var owed = new List<Mutant>();
        while (recheck.Cold.Queue.TryRead(out var m))
        {
            owed.Add(m);
        }

        if (owed.Count == 0)
        {
            return;
        }

        var outcome = await after.RunCold(owed, 1, after.Route);
        // A cold run decided these, so the reports don't mark them first touch.
        foreach (var id in outcome.Ran.Keys)
        {
            after.ColdOutcome.Ran[id] = true;
        }
    }

    // How often the unstable tests are run again with a mutant they alone killed, and without it.
    private const int UnstablePairs = 3;

    // How many unstable tests nothing had pointed at yet may fail the whole suite before the one being asked about does.
    private const int OtherUnstableTests = 5;

    // How often a test the sweep had no worker left to ask is run alone: up, then down, is what an unstable one does.
    private const int UnaskedRuns = 2;

    // How often a mutant is decided again after one more test of the class turned out to be in doubt.
    private const int UnstableRounds = 3;

    /// <summary>
    /// The kills that say what a test also said when it failed with no mutant active (<see
    /// cref="UnmutatedRuns.Doubts"/>), as those of a test that calls a live service do once the service stops
    /// answering. Each mutant is decided on its other tests first. When none of them kills it, the tests in doubt run
    /// again in fresh workers, with the mutant and without it in turn: it survived if they pass with it, the kill
    /// stands if they fail only with it every time, and otherwise nothing can tell, and it is left unconfirmed.
    /// <para>
    /// A test that only ever failed alone may instead need what an earlier test sets up, and its kills are sound. It is
    /// tried alone once more, and then as part of the whole suite: it is unstable if it passes the first or fails the
    /// second. All of it stops at <see cref="AfterSweep.PassLimit"/>, but for warm runs already under way.
    /// </para>
    /// </summary>
    private static async Task UnstableTestsAsync(WarmSweep sweep, SweptSuite suite, AfterSweep after, Activity? run)
    {
        var (ui, coverage, ledger, abort) = (suite.Ui, suite.Coverage, suite.Ledger, suite.Abort);
        var limit = after.PassLimit();
        var unmutated = sweep.Unmutated;
        unmutated.SecondPassFailed(
            FirstTouchScan.ReadFailures(after.SecondPassFile), coverage.CaseMs.Keys, coverage.Names.NameOf);
        var kills = after.Warm.Concat(after.Cold).DistinctBy(m => m.Id)
            .Where(m => ledger[m.Id] is { Status: MutantStatus.Killed, Unconfirmed: false, KilledBy: not null }
                && !sweep.Doubts.CollisionKills.ContainsKey(m.Id))
            .OrderBy(m => m.Id).ToList();
        var killedBy = kills.Select(m => ledger[m.Id].KilledBy!).ToHashSet(StringComparer.Ordinal);
        string[] unasked = [.. unmutated.Unasked().Where(killedBy.Contains)];

        string[] OnlyFailed() =>
        [
            .. kills.Where(m => unmutated.FailedTheSameWay(ledger[m.Id].KilledBy!, ledger[m.Id].Reason))
                .Select(m => ledger[m.Id].KilledBy!).Distinct(StringComparer.Ordinal)
                .Where(u => !unmutated.IsUnstable(u)),
        ];

        if (abort.IsCancellationRequested
            || (unasked.Length == 0 && OnlyFailed().Length == 0 && unmutated.Unstable().Count == 0))
        {
            return;
        }

        var began = suite.Time.GetTimestamp();

        bool Stop() => abort.IsCancellationRequested || suite.Time.GetElapsedTime(began) > limit;

        using var phase = RunTrace.Phase(run, "unstable-test");
        sweep.TracePhase = phase;
        foreach (var uid in unasked)
        {
            for (var i = 0; i < UnaskedRuns && !unmutated.IsUnstable(uid) && !Stop(); i++)
            {
                await sweep.PassesUnmutatedAsync([uid]);
            }
        }

        var onlyFailed = OnlyFailed();
        await TellUnstableAsync(sweep, coverage, onlyFailed, Stop);
        var inDoubt = unmutated.Doubts(u => WarmTimeShare.ClassOf(u, coverage));

        bool Doubtful(Verdict v) => v is { Status: MutantStatus.Killed, KilledBy: { } by } && inDoubt(by, v.Reason);

        var doubtful = kills.Where(m => Doubtful(ledger[m.Id])).ToList();
        if (doubtful.Count == 0 || abort.IsCancellationRequested)
        {
            return;
        }

        ui.Note($"  unstable  : {doubtful.Count} kill(s) failed as a test did with no mutant active — re-deciding "
            + "them …");

        // As for the snapshot survivors: a mutant that runs outside any test or under a type initializer, or that a
        // cold run decided, needs the rest of the suite in a worker started with it active.
        var warmIds = after.Warm.Select(m => m.Id).ToHashSet();

        var asRead = sweep.Doubts.AsRead(coverage);

        bool DecidedWarm(Mutant m) => warmIds.Contains(m.Id) && !coverage.Map[m.Id].Contains(CoverageMap.Sentinel)
            && !after.Priors.WarmFirst.Contains(m.Id)
            && !sweep.Cold.WholeSuiteDecides(m.Id) && !sweep.Cold.IsRerouted(m.Id);

        IEnumerable<string> TestsOf(Mutant m) => DecidedWarm(m) ? asRead.Map[m.Id] : coverage.CaseMs.Keys;

        // The verdicts reached so far. A mutant this doesn't reach keeps the reading it had, until it is weighed below.
        var decided = new Dictionary<int, Verdict>();
        var leftOut = doubtful.Select(m => ledger[m.Id].KilledBy!).ToHashSet(StringComparer.Ordinal);
        leftOut.UnionWith(unmutated.Unstable());
        var undecided = doubtful;
        // What no other test kills, each with the tests that were left out when it was read.
        var alone = new List<(Mutant Mutant, string[] Tests)>();
        for (var round = 0; round < UnstableRounds && undecided.Count > 0 && !Stop(); round++)
        {
            var others = await DecideWithoutAsync(undecided, leftOut);
            var again = new List<Mutant>();
            var more = new List<string>();
            foreach (var m in undecided)
            {
                var v = others[m.Id];
                if (Doubtful(v))
                {
                    again.Add(m);
                    more.Add(v.KilledBy!);
                }
                else if (v.Status == MutantStatus.Killed)
                {
                    decided[m.Id] = v;
                }
                else if (v.Status == MutantStatus.Survived)
                {
                    // A file read's in full: the test in doubt may only fail after another of them.
                    var fileRead = DecidedWarm(m) && sweep.Doubts.FileReads.ContainsKey(m.Id);
                    alone.Add((m, [.. TestsOf(m).Where(u => fileRead || leftOut.Contains(u))]));
                }
            }
            undecided = again;
            leftOut.UnionWith(more);
        }

        // Sound only for a mutant whose other tests all passed, which `alone` holds.
        var kept = new ConcurrentDictionary<int, byte>();
        var survived = new ConcurrentDictionary<int, Verdict>();
        await InFreshWorkersAsync(alone, async pair =>
        {
            var (m, tests) = pair;
            for (var i = 0; i < UnstablePairs; i++)
            {
                if (Stop() || await RunAsync(m.Id, tests, SweepTags.UnstableTest) is not { } with)
                {
                    return;
                }
                if (with.Failed == 0)
                {
                    survived[m.Id] = new Verdict(MutantStatus.Survived, 0, null,
                        Reason: VerdictReason.Warm(VerdictReason.UnstableTestPassed, with, 0));
                    return;
                }
                if (await RunAsync(0, tests, SweepTags.UnstableTestControl) is not { Failed: 0 })
                {
                    return;
                }
            }
            kept.TryAdd(m.Id, 0);
        });

        if (abort.IsCancellationRequested)
        {
            // Not all of them were read again, and which weren't can't be told from which survived.
            SharedFailureRecheck.Withdraw(
                doubtful.Select(m => m.Id),
                ledger,
                sweep.Doubts.CollisionKills,
                sweep.Doubts.CollisionWithdrawn,
                abort);
            return;
        }

        int byOthers = 0, survivors = 0, unconfirmed = 0;
        var killers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in doubtful)
        {
            var first = ledger[m.Id];
            killers.Add(first.KilledBy!);
            if (decided.TryGetValue(m.Id, out var other))
            {
                ledger.Record(m.Id, other);
                byOthers++;
            }
            else if (survived.TryGetValue(m.Id, out var passed))
            {
                ledger.Record(m.Id, passed);
                sweep.Doubts.CollisionKills.TryRemove(m.Id, out _);
                survivors++;
            }
            // Failed without the mutant too, or left unread when a limit stopped the passes.
            else if (!kept.ContainsKey(m.Id))
            {
                ledger.Record(m.Id, first with { Unconfirmed = true, Unstable = true });
                sweep.Doubts.CollisionKills.TryRemove(m.Id, out _);
                unconfirmed++;
            }
        }

        var classes = killers.Select(u => WarmTimeShare.ClassOf(u, coverage)).OfType<string>()
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var tally = new UnstableTally([.. killers.Select(coverage.Names.NameOf).Order(StringComparer.Ordinal)], classes,
            doubtful.Count, byOthers, survivors, unconfirmed);
        sweep.UnstableTally = tally;
        ui.Note($"  unstable  : {tally.Outcome} ({suite.Time.GetElapsedTime(began).TotalSeconds:F1}s) — {tally.Named(5)}"
            + (tally.Exclude is { } exclude ? $"; {exclude} leaves them out" : ""));

        // The mutants decided on their tests but for `without`, into a ledger of their own. One not read has no verdict.
        async Task<VerdictLedger> DecideWithoutAsync(IReadOnlyList<Mutant> mutants, IReadOnlySet<string> without)
        {
            var others = new VerdictLedger();
            var rest = coverage with
            {
                Map = asRead.Map.ToDictionary(
                    kv => kv.Key,
                    kv => kv.Value.Where(u => !without.Contains(u)).ToArray()),
            };
            var warm = new List<Mutant>();
            var cold = new List<(Mutant Mutant, string[] Tests)>();
            foreach (var m in mutants)
            {
                string[] tests = [.. TestsOf(m).Where(u => !without.Contains(u))];
                if (tests.Length == 0)
                {
                    others.Record(m.Id, MutantStatus.Survived);
                }
                else if (DecidedWarm(m))
                {
                    warm.Add(m);
                }
                else
                {
                    cold.Add((m, tests));
                }
            }

            if (warm.Count > 0)
            {
                var recheck = new WarmSweep(suite with { Coverage = rest, Ledger = others }, warm,
                    SweepKind.UnstableTestRecheck)
                { TracePhase = phase };
                await recheck.RunAsync(Math.Clamp(sweep.Runs.LanesMax, 1, warm.Count));
                foreach (var (id, kill) in recheck.Doubts.CollisionKills)
                {
                    sweep.Doubts.CollisionKills[id] = kill;
                }
                sweep.TakeTimeouts(recheck);
            }

            await InFreshWorkersAsync(cold, async pair =>
            {
                if (await RunAsync(pair.Mutant.Id, pair.Tests, SweepTags.UnstableTest) is { } r)
                {
                    others.Record(pair.Mutant.Id, r.Failed > 0 ? MutantStatus.Killed : MutantStatus.Survived,
                        killedBy: r.KilledBy, reason: VerdictReason.Warm(VerdictReason.WithoutUnstableTest, r, 0));
                }
            });

            // A test can need what the ones left out set up, and fail without them whatever the mutant does. A kill by
            // tests that may not cover the mutant counts only if the same ones pass with no mutant active.
            var kills = warm.Where(m => sweep.Doubts.FileReads.ContainsKey(m.Id)).Select(
                    m => (Mutant: m, Tests: rest.Map[m.Id]))
                .Concat(cold)
                .Where(k => others.StatusOf(k.Mutant.Id) is MutantStatus.Killed or MutantStatus.Timeout
                    && !Doubtful(others[k.Mutant.Id]))
                .Select(k => (k.Mutant, k.Tests, List: string.Join('\n', k.Tests)))
                .ToList();
            var clean = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
            await InFreshWorkersAsync(kills.DistinctBy(k => k.List).ToList(), async k =>
            {
                if (await RunAsync(0, k.Tests, SweepTags.UnstableTestControl) is { Failed: 0 })
                {
                    clean.TryAdd(k.List, 0);
                }
            });
            foreach (var k in kills.Where(k => !clean.ContainsKey(k.List)))
            {
                others.Record(k.Mutant.Id, MutantStatus.Pending);
            }

            return others;
        }

        async Task InFreshWorkersAsync<T>(IReadOnlyList<T> items, Func<T, Task> read)
        {
            using var slots = new SemaphoreSlim(Math.Max(1, after.FreshSlots));
            await Task.WhenAll(items.Select(async item =>
            {
                await slots.WaitAsync(CancellationToken.None);
                try
                {
                    if (!Stop())
                    {
                        await read(item);
                    }
                }
                finally
                {
                    slots.Release();
                }
            }));
        }

        // A run that answered: a test failed on its own, or every one of them passed.
        async Task<RunResult?> RunAsync(int mutant, string[] tests, string why)
        {
            var (_, run) = await sweep.RunFreshAsync(mutant, tests, why, phase, after.ColdBudget);
            return run.IsCleanKill || run.AllPassed(tests.Length) ? run : null;
        }
    }

    // Which of `failed` are unstable. Each has failed alone with no mutant active, and never passed.
    private static async Task TellUnstableAsync(WarmSweep sweep, CoverageData coverage, IReadOnlyList<string> failed,
        Func<bool> stop)
    {
        foreach (var uid in failed)
        {
            if (stop())
            {
                return;
            }

            await sweep.PassesUnmutatedAsync([uid]);
        }

        // The whole suite passed before the sweep, so one that fails in it now is unstable, and leaves it. The run names
        // the first failure only, which may be another unstable test's, so it goes on until none of `failed` is left to
        // tell, the suite passes, or it has gone on for longer than a few such tests explain.
        for (var left = failed.Count + OtherUnstableTests; left > 0 && failed.Any(
            u => !sweep.Unmutated.IsUnstable(u)) && !stop(); left--)
        {
            var (_, by) = await sweep.PassesUnmutatedAsync(
                [.. coverage.CaseMs.Keys.Where(u => !sweep.Unmutated.IsUnstable(u))]);
            if (by is null)
            {
                return;
            }
        }
    }

    /// <summary>The timeout kills the scoring sweep held back as no verdict (<see cref="AloneRescore"/>),
    /// each read again on one lane now that every lane and cold run is done, which decides it. Not when every warm run
    /// of the sweep was stuck in the suite's set-up: that run gives no score, and reading each again alone would
    /// only spend another set-up allowance apiece, so the held kills are scored as they were read.</summary>
    private static async Task HeldAloneAsync(WarmSweep sweep, SweptSuite suite, Activity? run)
    {
        var (ui, ledger, abort) = (suite.Ui, suite.Ledger, suite.Abort);
        var held = AloneRescore.MostDoubtfulFirst(sweep.Doubts.HeldForAlone.Values, h => h.Spun, h => h.NoTest, h => h.Margin,
                h => h.M.Id)
            .ToList();
        if (held.Count == 0 || abort.IsCancellationRequested)
        {
            // Stopped first: held kills stay unscored, as any mutant the run didn't get to.
            return;
        }

        if (sweep.Systemic)
        {
            foreach (var h in held)
            {
                sweep.ScoreHeld(h, ledger);
            }

            return;
        }

        var began = suite.Time.GetTimestamp();
        using var phase = RunTrace.Phase(run, "alone");
        var noTest = held.Count(h => h.NoTest);
        var timedOut = held.Count(h => !h.Hard);
        var spun = held.Count(h => h.Spun);
        var kinds = new AloneRescoreTally(held.Count, noTest, 0, 0, 0, 0, 0, TimedOut: timedOut, Spun: spun).Kinds;
        ui.Note($"  alone     : re-scoring {held.Count} kill(s) on one lane with nothing else running — {kinds}, "
            + "beside other lanes …");
        // A file read keeps its order, since the test that hung may need what an earlier one left behind.
        var ownTests = held.Where(h => !sweep.Doubts.FileReads.ContainsKey(h.M.Id));
        var rescore = new WarmSweep(suite with { Coverage = sweep.Doubts.AsRead(suite.Coverage) }, held.Select(
            h => h.M).ToList(), SweepKind.AloneRescore,
            new SweepPriors { KnownKillers = AloneTestOrder(ownTests) })
        {
            TracePhase = phase,
            StreakExempt = held.Where(h => h.Spun).Select(h => h.M.Id).ToHashSet(),
        };
        await rescore.RunAsync(1);
        sweep.TakeTimeouts(rescore);
        var untaken = rescore.Untaken.Select(m => m.Id).ToHashSet();
        var unconfirmed = AloneRescore.LeavesUnconfirmed(rescore.StoppedOnHangs, abort.IsCancellationRequested)
            ? LeaveUnconfirmed(held, untaken, ledger)
            : 0;

        // Read: run alone. Not a mutant taken from the queue whose fresh worker didn't start, which never ran.
        var read = held.Where(h => !untaken.Contains(h.M.Id) && !rescore.AloneNotStarted.ContainsKey(h.M.Id)).ToList();
        var status = read.Select(h => ledger.StatusOf(h.M.Id)).ToList();
        // Killed alone by a failing test: not a hang (a deadline guard's kill included), a crash of the worker's own, or
        // an under-run, as the sweep counted them when it read them.
        var killed = status.Count(x => x == MutantStatus.Killed);
        sweep.AloneTally = new AloneRescoreTally(held.Count, noTest,
            Survived: status.Count(x => x == MutantStatus.Survived),
            TestKilled: killed - rescore.Runs.AloneHung - rescore.Runs.AloneCrashed - rescore.Runs.AloneUnderRan,
            HungAgain: rescore.Runs.AloneHung,
            Unscored: status.Count(x => x == MutantStatus.Pending),
            Unconfirmed: unconfirmed,
            NotRead: held.Count - read.Count - unconfirmed,
            Crashed: rescore.Runs.AloneCrashed,
            UnderRan: rescore.Runs.AloneUnderRan,
            TimedOut: timedOut,
            Spun: spun);
        ui.Note(
            $"  alone     : {sweep.AloneTally.Lead} in {suite.Time.GetElapsedTime(began).TotalSeconds:F1}s: {sweep.AloneTally.Outcome}");
    }

    /// <summary>The covering test each held kill overstayed or hit a deadline on, so the alone re-score runs it
    /// first instead of paying for unrelated earlier tests when a hang repeats.</summary>
    internal static Dictionary<int, string[]> AloneTestOrder(IEnumerable<HeldKill> held) =>
        held.Where(h => !string.IsNullOrEmpty(h.TriggerTest))
            .ToDictionary(h => h.M.Id, h => new[] { h.TriggerTest! });

    /// <summary>Records the held kills the alone pass stopped before reading (<paramref name="untaken"/>) as unconfirmed,
    /// and returns how many. They count in none of the sweep's timeout totals, which break down the kills in the score.
    /// </summary>
    internal static int LeaveUnconfirmed(IReadOnlyList<HeldKill> held, IReadOnlySet<int> untaken, VerdictLedger ledger)
    {
        var left = held.Where(h => untaken.Contains(h.M.Id)).ToList();
        foreach (var h in left)
        {
            ledger.Record(h.M.Id, h.Killed with { Unconfirmed = true });
        }

        return left.Count;
    }

    /// <summary>
    /// Decides again, once the sweep is over, every kill whose failure named a snapshot file or a port in use — see
    /// <see cref="Collisions"/>. Unlike the audit this records into the run's own ledger: the first
    /// reading had no claim to be right, and the second has little or nothing to collide with.
    /// <para>
    /// A cold kill can cost a whole suite, so the ones that have to run alone stop once they have taken as long as the
    /// rest of the run (with a minute's allowance for a short one), and any left keep the reading they
    /// have and are counted.
    /// </para>
    /// </summary>
    private static async Task CollisionKillsAsync(WarmSweep sweep, SweptSuite suite, AfterSweep after, Activity? run)
    {
        var (ui, ledger, abort) = (suite.Ui, suite.Ledger, suite.Abort);
        var runSoFar = after.RunSoFar();
        var verifyInMemoryOnly = after.SnapshotsComparedInMemory();
        var warm = sweep.Doubts.CollisionKills.Values.OrderBy(k => k.M.Id).ToList();
        var cold = after.ColdOutcome.CollisionKills.OrderBy(k => k.M.Id).ToList();
        // What withdrawn kills saw still says which tests write which files, so a survivor a collision passed is
        // still looked for, though they are no kills to re-decide.
        var withdrawn = sweep.Doubts.CollisionWithdrawn.ToList();
        if (!Collisions.Enabled || abort.IsCancellationRequested || warm.Count + cold.Count + withdrawn.Count == 0)
        {
            return;
        }
        if (warm.Count + cold.Count == 0)
        {
            if (verifyInMemoryOnly)
            {
                return;
            }
            await SnapshotSurvivorsAsync(sweep, suite, after, withdrawn, new HashSet<int>(),
                TimeSpan.FromSeconds(Math.Max(60, runSoFar.TotalSeconds)));
            return;
        }

        List<CollisionKill> all = [.. warm, .. cold];
        var began = suite.Time.GetTimestamp();
        using var phase = RunTrace.Phase(run, "snapshot");
        sweep.TracePhase = phase;
        ui.Note(
            $"  collisions: {warm.Count + cold.Count} kill(s) failed on {CollidedOn(all)}, which test processes share — re-deciding them after the sweep …");

        var onPort = all.Any(k => k.OnPort);
        var lanes = onPort ? 1 : after.Lanes;
        // Each failing test alone first, in as many lanes as there are different files, so that nothing can collide.
        // When a port was taken, on one lane, since any test may ask for one, and each in a worker of its own: a
        // mutant that leaves its port open would fail the next one there. A failure settles the kill, and most are
        // real. What's left of the warm kills may still fail another covering test, on one lane.
        var warmAlone = await sweep.RunAloneAsync(warm, lanes, freshWorkers: onPort, abort);
        var warmTime = suite.Time.GetElapsedTime(began);
        var warmLeft = warm.Where(k => !warmAlone.Failed.ContainsKey(k.M.Id)).Select(k => k.M).ToList();
        // A warm-first mutant is only through its named tests here. The recheck treats it as the
        // scoring sweep does: unscored until a cold run has replayed what ran outside a test.
        if (warmLeft.Count > 0)
        {
            // An off-flow kill is read a second time in a fresh worker here too, as in the scoring sweep.
            var priors = new SweepPriors { WarmFirst = after.Priors.WarmFirst, OffFlow = after.Priors.OffFlow };
            var asRead = suite with { Coverage = sweep.Doubts.AsRead(suite.Coverage) };
            // A file read needs a fresh worker too: an earlier mutant would have filled the cache it is read for.
            var rechecks = warmLeft.GroupBy(m => onPort || sweep.Doubts.FileReads.ContainsKey(m.Id))
                .Select(g => new WarmSweep(asRead, [.. g], SweepKind.CollisionRecheck, priors)
                {
                    TracePhase = phase,
                    FreshWorkers = g.Key,
                }).ToList();
            foreach (var recheck in rechecks)
            {
                await recheck.RunAsync(1);
                sweep.TakeTimeouts(recheck);
            }

            warmTime = suite.Time.GetElapsedTime(began);
            foreach (var recheck in rechecks)
            {
                await RunOwedColdAsync(recheck, after);
            }
        }

        // Cold kills need a fresh worker, where the mutant is the first thing to touch its code. If a
        // run finished the suite, those failures were all it had against it, so passing alone settles
        // it the other way. A run that stopped early has unanswered tests: it needs a whole suite, a few
        // at a time, where a failure could be another collision and so could a pass, which the survivors'
        // recheck below catches. Whatever is still failing then, or never named a test, runs alone.
        var coldAlone = await sweep.RunAloneAsync(cold, lanes, freshWorkers: true, abort);
        Func<Mutant, string> recheckRoute = x => $"{after.Route(x)}, re-decided after failing on {CollidedOn(all)}";
        var unnamed = cold.Where(k => k.Failures.Count == 0).Select(k => k.M).ToList();
        var unsettled = cold.Where(k => k.Failures.Count > 0 && !coldAlone.Failed.ContainsKey(k.M.Id)).ToList();

        bool Answered(CollisionKill k) => k.SuiteFinished && !coldAlone.NoAnswer.ContainsKey(k.M.Id);

        foreach (var k in unsettled.Where(k => Answered(k) && !abort.IsCancellationRequested))
        {
            ledger.Record(
                k.M.Id,
                MutantStatus.Survived,
                reason: $"{recheckRoute(k.M)}: the rest of the suite passed, and {string.Join(", ", k.Failures.Select(f => f.Uid))} passed alone");
        }

        var named = unsettled.Where(k => !Answered(k)).Select(k => k.M).ToList();
        await after.RunCold(named, Math.Min(ColdRecheckSlots, after.ColdSlots), recheckRoute);

        var unclear = unnamed.Concat(named.Where(m => ledger.StatusOf(m.Id) == MutantStatus.Killed)).ToList();
        var coldLimit = TimeSpan.FromSeconds(Math.Max(60, runSoFar.TotalSeconds));
        var coldStart = suite.Time.GetElapsedTime(began);
        var left = 0;
        foreach (var m in unclear)
        {
            if (abort.IsCancellationRequested || suite.Time.GetElapsedTime(began) - coldStart > coldLimit)
            {
                left++;
                continue;
            }

            await after.RunCold([m], 1, recheckRoute);
        }

        var overturned = warm.Concat(cold).Count(k => ledger.StatusOf(k.M.Id) == MutantStatus.Survived);
        ui.Note($"  collisions: {overturned} of {warm.Count + cold.Count} survived, so another process caused those kills ({warmTime.TotalSeconds:F1}s warm, {(suite.Time.GetElapsedTime(began) - warmTime).TotalSeconds:F1}s cold)"
            + (left > 0
                ? $"; {left} cold kill(s) kept their reading, past the {coldLimit.TotalSeconds:F0}s limit"
                : ""));

        // Finding a port taken only ever fails a test, so nothing survives by it: the rest is for snapshot files.
        if (!all.Concat(withdrawn).Any(k => k.OnFile))
        {
            return;
        }

        if (verifyInMemoryOnly)
        {
            ui.Note(
                "  snapshots : skipped survivor re-reads (Verify compares in memory before writing .received., so collisions cannot pass a failing mutant)");
            return;
        }

        // The warm kills and the cold ones run alone above were decided with nothing else running. A cold kill
        // overturned because its failing tests passed alone wasn't: the rest of its suite ran beside other lanes,
        // and a collision there could have passed the test that should kill it. Nor was a pass among the cold
        // suites run side by side.
        var settledAlone = warm.Select(k => k.M.Id).Concat(unclear.Select(m => m.Id)).ToHashSet();
        await SnapshotSurvivorsAsync(sweep, suite, after, [.. all, .. withdrawn], settledAlone, coldLimit);
    }

    /// <summary>What <paramref name="kills"/> failed on, for the console.</summary>
    private static string CollidedOn(IReadOnlyList<CollisionKill> kills) =>
        (kills.Any(k => k.OnFile), kills.Any(k => k.OnPort)) switch
        {
            (true, false) => "a .received. file",
            (false, true) => Collisions.Port,
            _ => $"a .received. file or {Collisions.Port}",
        };

    /// <summary>
    /// A collision on a snapshot file passes tests as well as failing them. A run under a mutant that changes what a
    /// test writes can read back what another process wrote over it, and when that is the approved text the test
    /// passes. Nothing in
    /// that pass names a snapshot file, so the survivor looks settled. Once the kills are re-decided, each survivor
    /// covered by a snapshot test (one that failed on a <c>.received.</c> file this run) runs those tests again
    /// alone: a warm one in a lane worker, a cold one in a fresh worker started with the mutant active. A failure
    /// there is a kill, and a pass keeps the survivor.
    /// <para>
    /// Only tests that pass alone with no mutant decide anything. A cold mutant's coverage can't say which tests
    /// reach static initialization, nor can a warm-first one's say which reach what runs outside a test, so each such
    /// survivor runs every snapshot test in a fresh worker started with it active, and stops at
    /// <paramref name="limit"/> like the cold kills above. Up to <see cref="AfterSweep.FreshSlots"/> of those workers start
    /// at once, since starting each in turn would be most of the pass, and their tests run one worker at a time.
    /// <see cref="AfterSweep.Eta"/> counts the pass.
    /// </para>
    /// </summary>
    private static async Task SnapshotSurvivorsAsync(WarmSweep sweep, SweptSuite suite, AfterSweep after,
        IReadOnlyList<CollisionKill> kills, IReadOnlySet<int> settledAlone, TimeSpan limit)
    {
        var (ui, coverage, ledger, abort) = (suite.Ui, suite.Coverage, suite.Ledger, suite.Abort);
        // One file per test, standing for every file it or any test sharing one with it was seen to write: a mutant
        // can change the name a test writes to, and tests that overlap anywhere mustn't run at once.
        var parent = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        string Root(string x)
        {
            while (parent.GetValueOrDefault(x, x) is var up && !string.Equals(up, x, StringComparison.OrdinalIgnoreCase))
            {
                x = up;
            }
            return x;
        }

        var seen = kills.SelectMany(k => k.Failures).Where(f => f.On != Collisions.Port).ToList();
        foreach (var (uid, file) in seen)
        {
            if (Root("test:" + uid) is var a && Root("file:" + file) is var b
                && !string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
            {
                parent[a] = b;
            }
        }

        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (uid, _) in seen)
        {
            files.TryAdd(uid, Root("test:" + uid));
        }

        bool Open(Mutant m) => ledger.StatusOf(m.Id) == MutantStatus.Survived && !settledAlone.Contains(m.Id);

        // A warm-first mutant's survival was a cold run's verdict, which replayed what runs outside any test.
        // Its named tests don't cover that, so it rechecks as a cold mutant does.
        bool OutsideTests(Mutant m) => coverage.Map[m.Id].Contains(CoverageMap.Sentinel);

        // So does a mutant a fresh read sent on to a cold full-suite run: its survival is that run's.
        bool DecidedCold(Mutant m) => OutsideTests(m) || sweep.Cold.WholeSuiteDecides(m.Id);

        var warm = after.Warm
            .Where(m => Open(m) && !DecidedCold(m) && coverage.Map[m.Id].Any(files.ContainsKey))
            .ToList();
        var cold = after.Cold.Concat(after.Warm.Where(DecidedCold)).Where(Open).ToList();
        if (files.Count == 0 || warm.Count + cold.Count == 0 || abort.IsCancellationRequested)
        {
            return;
        }

        var began = suite.Time.GetTimestamp();
        var (trusted, everyTest) = await sweep.PassingAloneAsync(
            [.. files.Keys.Order(StringComparer.Ordinal)], files, after.Lanes, abort);
        if (trusted.Count == 0)
        {
            return;
        }

        // A cold survivor runs them all in one worker, so only a set that passed that way unmutated decides it.
        var untried = everyTest.Length == 0 ? cold.Count : 0;
        if (untried > 0)
        {
            cold = [];
        }

        Func<Mutant, string> why = m => after.Route(
                m) + ", run again alone after passing a test that writes a snapshot file";
        var killed = 0;
        var warmRuns = warm
            .Select(m => new CollisionKill(
                m,
                coverage.Map[m.Id].Where(trusted.Contains).Select(u => (u, files[u])).ToList(),
                SuiteFinished: false))
            .Where(k => k.Failures.Count > 0)
            .ToList();
        var byId = warmRuns.ToDictionary(k => k.M.Id, k => k.M);
        var warmAlone = await sweep.RunAloneAsync(warmRuns, after.Lanes, freshWorkers: false, abort);
        foreach (var (id, (uid, _)) in warmAlone.Killers)
        {
            ledger.Record(id, MutantStatus.Killed, killedBy: uid, reason: $"{why(byId[id])}: {uid} failed alone");
            killed++;
        }

        var left = 0;
        var unsafeLeft = 0;
        if (cold.Count > 0)
        {
            // Every one of them runs every snapshot test, so no two runs may overlap; their workers' start-up may.
            using var oneRun = new SnapshotRunGate();
            using var starting = new SemaphoreSlim(Math.Max(1, after.FreshSlots));
            after.Eta.PassStarted("snapshot rechecks", cold.Count, sweep.FreshStartMs, after.FreshSlots);
            try
            {
                bool Stop() => abort.IsCancellationRequested || suite.Time.GetElapsedTime(began) > limit;

                await Task.WhenAll(cold.Select(async m =>
                {
                    await starting.WaitAsync(CancellationToken.None);
                    try
                    {
                        if (Stop())
                        {
                            Interlocked.Increment(ref left);
                            return;
                        }

                        var (skipped, kill) = await sweep.FailsFreshAsync(m, everyTest, after.ColdBudget, oneRun, Stop);
                        if (skipped)
                        {
                            Interlocked.Increment(ref left);
                        }
                        else if (kill is { } hit)
                        {
                            ledger.Record(
                                m.Id,
                                MutantStatus.Killed,
                                killedBy: hit.Uid,
                                reason: $"{why(m)}: {hit.Uid} failed alone");
                            Interlocked.Increment(ref killed);
                        }
                    }
                    finally
                    {
                        starting.Release();
                        after.Eta.PassFinishedOne();
                    }
                }));
            }
            finally
            {
                after.Eta.PassEnded();
            }

            unsafeLeft = oneRun.Unsafe;
        }

        var pastLimit = left - unsafeLeft;
        ui.Note($"  snapshots : {warmRuns.Count + cold.Count - left} survivor(s) ran their snapshot tests again alone; "
            + $"{killed} failed there, so a collision had passed them ({suite.Time.GetElapsedTime(began).TotalSeconds:F1}s)"
            + (pastLimit > 0
                ? $"; {pastLimit} cold survivor(s) kept their reading, past the {limit.TotalSeconds:F0}s limit"
                : "")
            + (unsafeLeft > 0
                ? $"; {unsafeLeft} cold survivor(s) kept their reading, as a worker outlived its kill and could still "
                + "write the snapshot files"
                : "")
            + (untried > 0
                ? $"; {untried} cold survivor(s) kept their reading, as the snapshot tests fail together with no mutant"
                : ""));
    }
}
