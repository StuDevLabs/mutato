using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;
using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// Overlapping the second unmutated pass (RECHECK) with the warm sweep: idempotent split scan planning/reporting,
/// lock-free mid-sweep notification and notification closing on <see cref="WarmSweep"/>, cancellation of
/// <see cref="PendingRecheck"/>, and overlapped phase events in <see cref="GuiRunUi"/>.
/// </summary>
public class OverlappedRecheckTests
{
    private static Mutant Mut(int id, string file = "A.cs") => new()
    {
        Id = id,
        DeclaringType = "T",
        MethodName = "M",
        Operator = "Arithmetic",
        Symbol = "+ -> -",
        Source = new SourceInfo(file, id, 1, id, 2, "x + 1"),
    };

    private sealed class CapturingUi : RunUi
    {
        public readonly List<string> Notes = [];
        public readonly List<int> ColdQueuedIds = [];
        public int RecheckFinishedCalls;

        public override void CatalogReady(string target, int total, int sourceMapped, string scope, int warm, int cold,
            int workers)
        {
        }

        public override void BaselineStarted()
        {
        }

        public override void BaselineProgress(int done, int total)
        {
        }

        public override void BaselineResult(bool green, int passed, int failed, int cases)
        {
        }

        public override void Note(string line) => Notes.Add(line);
        public override void RecheckFinished() => RecheckFinishedCalls++;

        public override void SweepStarted(int warmCovered, int noCoverage, int coldCount, int coldHardKillMs,
            SweepEta eta)
        {
        }

        public override void WarmStarted(int lane, Mutant m)
        {
        }

        public override void WarmFinished(int lane, Mutant m, MutantStatus status, bool coopTimeout, bool hardKill,
            bool guardKill)
        {
        }

        public override void WarmRequeued(int lane, Mutant m)
        {
        }

        public override void Respawn(int lane)
        {
        }

        public override void ColdQueued(Mutant m) => ColdQueuedIds.Add(m.Id);

        public override void ColdStarted(Mutant m)
        {
        }

        public override void ColdFinished(Mutant m, MutantStatus status)
        {
        }

        public override void WarmPhaseDone()
        {
        }

        public override Task SweepDone() => Task.CompletedTask;

        public override void Summary(RunSummary summary)
        {
        }

        public override void Report(string text)
        {
        }

        public override Task StopAsync() => Task.CompletedTask;
    }

    [Test]
    public async Task FirstTouchScan_Plan_is_idempotent_and_Report_matches_Apply()
    {
        var recheckFile = Path.GetTempFileName();
        try
        {
            // Pass 1 covered mutants 1, 2, 3; pass 2 only covered 3, so 1 and 2 are first-touch.
            File.WriteAllLines(recheckFile, ["3\tTestA"]);
            var view = new BaselineOutcomeView(
                Passed: 2,
                Recheck: new RecheckResult(1, 2, 0),
                RecheckFile: recheckFile);
            var pass1 = new Dictionary<int, string[]>
            {
                [1] = ["TestA"],
                [2] = ["TestA"],
                [3] = ["TestA"],
            };

            // Budget allows 1 cold run (60_000 * 1 / 40_000 = 1): mutant 1 reroutes cold, mutant 2 stays left warm.
            var warmPlan = new List<Mutant> { Mut(1), Mut(2), Mut(3) };
            var coldPlan = new List<Mutant>();
            var split = new FirstTouchScan(view, pass1, warmPlan, coldPlan, workers: 1, coldRunMs: 40_000);
            var first = split.Plan();
            var second = split.Plan();
            var splitUi = new CapturingUi();
            split.Report(splitUi);

            var warmApply = new List<Mutant> { Mut(1), Mut(2), Mut(3) };
            var coldApply = new List<Mutant>();
            var direct = new FirstTouchScan(view, pass1, warmApply, coldApply, workers: 1, coldRunMs: 40_000);
            var directUi = new CapturingUi();
            direct.Apply(directUi);

            await Assert.That(first.Select(m => m.Id)).IsEquivalentTo(new[] { 1 });
            await Assert.That(second).IsEmpty();
            await Assert.That(coldPlan.Select(m => m.Id)).IsEquivalentTo(coldApply.Select(m => m.Id));
            await Assert.That(warmPlan.Select(m => m.Id)).IsEquivalentTo(warmApply.Select(m => m.Id));
            await Assert.That(split.LeftWarm).IsEquivalentTo(direct.LeftWarm);
            await Assert.That(splitUi.Notes).IsEquivalentTo(directUi.Notes);
        }
        finally
        {
            File.Delete(recheckFile);
        }
    }

    [Test]
    public async Task NotifyRecheck_claims_untaken_mutants_once_widens_narrowed_and_stops_after_close()
    {
        var dir = Directory.CreateTempSubdirectory("mutato-overlap-sweep-");
        try
        {
            var fakeTests = Path.Combine(dir.FullName, "Fake.Tests.dll");
            File.WriteAllBytes(fakeTests, []);
            using var pool = new WorkerPool(fakeTests, typeof(WorkerPool).Assembly.Location, host: null,
                selection: null, new FakeTimeProvider());

            var m1 = Mut(1);
            var m2 = Mut(2);
            var m3 = Mut(3);
            var reused = Mut(4);
            var coverage = new CoverageData(
                new Dictionary<int, string[]>
                {
                    [1] = ["T1"],
                    [2] = ["T1"],
                    [3] = ["T1", "T2"],
                    [4] = ["T1"],
                },
                new Dictionary<string, double> { ["T1"] = 10, ["T2"] = 10 },
                new Dictionary<string, double>());
            var coldChannel = Channel.CreateUnbounded<Mutant>();
            var ui = new CapturingUi();
            var sweep = new WarmSweep(pool, ui, coverage, [m1, m2, m3], timeoutSec: 10, suiteWallMs: 100,
                CancellationToken.None, new VerdictLedger(),
                confirmCold: (new HashSet<int>(), coldChannel.Writer),
                narrowed: new Dictionary<int, string[]> { [3] = ["T1"] });

            // Mutant 1 is in warmCovered -> claimed and queued cold. Mutant 4 was reused (not in warmCovered) -> left
            // for post-warm reconciliation so reuse is withdrawn first. Mutant 3 is narrowed -> widening on failed
            // idempotence schedules all covering tests for future reads while keeping 3 in DecidedNarrowed() until a
            // full-covering-test reading actually settles it.
            sweep.NotifyRecheck([m1, reused], new HashSet<int> { 2 }, failedIdempotence: true);
            // Calling a second time must not double-queue mutant 1.
            sweep.NotifyRecheck([m1], new HashSet<int> { 2 }, failedIdempotence: false);

            await Assert.That(sweep.QueuedByRecheck.ContainsKey(1)).IsTrue();
            await Assert.That(sweep.QueuedByRecheck.ContainsKey(4)).IsFalse();
            await Assert.That(sweep.ReroutedCold.ContainsKey(1)).IsTrue();
            await Assert.That(sweep.ReroutedCold.ContainsKey(4)).IsTrue();
            await Assert.That(sweep.FirstTouchLeftWarm).IsEquivalentTo(new[] { 2 });
            await Assert.That(sweep.RunsNarrowed(m3)).IsFalse();
            await Assert.That(sweep.CoveringOf(m3)).IsEquivalentTo(new[] { "T1", "T2" });
            await Assert.That(sweep.DecidedNarrowed()).IsEquivalentTo(new[] { 3 });
            await Assert.That(ui.ColdQueuedIds).IsEquivalentTo(new[] { 1 });

            // Once a full-covering-test reading settles mutant 3, it leaves DecidedNarrowed().
            sweep.MarkDecidedFull(3);
            await Assert.That(sweep.DecidedNarrowed()).IsEmpty();

            // Closing notifications blocks any late notification before coldQueue is completed.
            sweep.CloseRecheckNotifications();
            coldChannel.Writer.Complete();
            sweep.NotifyRecheck([m2], new HashSet<int>(), failedIdempotence: false);

            var queued = new List<int>();
            while (coldChannel.Reader.TryRead(out var m))
            {
                queued.Add(m.Id);
            }
            await Assert.That(queued).IsEquivalentTo(new[] { 1 });
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Test]
    public async Task Rerouted_mutants_settled_warm_enter_cold_queue_immediately_without_waiting_for_warm_drain()
    {
        var dir = Directory.CreateTempSubdirectory("mutato-overlap-early-cold-");
        try
        {
            var fakeTests = Path.Combine(dir.FullName, "Fake.Tests.dll");
            File.WriteAllBytes(fakeTests, []);
            using var pool = new WorkerPool(fakeTests, typeof(WorkerPool).Assembly.Location, host: null,
                selection: null, new FakeTimeProvider());

            var settledBeforeRecheck = Mut(1);
            var settledAfterRecheck = Mut(2);
            var coverage = new CoverageData(
                new Dictionary<int, string[]>
                {
                    [1] = ["T1"],
                    [2] = ["T1"],
                },
                new Dictionary<string, double> { ["T1"] = 10 },
                new Dictionary<string, double>());
            var coldChannel = Channel.CreateUnbounded<Mutant>();
            var ui = new CapturingUi();
            var ledger = new VerdictLedger();
            var sweep = new WarmSweep(pool, ui, coverage, [settledBeforeRecheck, settledAfterRecheck], timeoutSec: 10,
                suiteWallMs: 100, CancellationToken.None, ledger,
                confirmCold: (new HashSet<int>(), coldChannel.Writer));

            // Mutant 1 already finished its warm read before the overlapped recheck landed.
            await Assert.That(sweep.ClaimForWarm(1)).IsTrue();
            ledger.Record(1, MutantStatus.Survived);
            sweep.MarkWarmFinished(settledBeforeRecheck);

            // Mutant 2 is actively claimed warm (in-flight) when the recheck lands: NotifyRecheck must defer it
            // without queueing or overwriting its ledger status, and MarkWarmFinished enqueues it once settled.
            await Assert.That(sweep.ClaimForWarm(2)).IsTrue();
            ledger.Record(2, MutantStatus.Survived);

            sweep.NotifyRecheck([settledBeforeRecheck, settledAfterRecheck], new HashSet<int>(),
                failedIdempotence: false);
            await Assert.That(sweep.QueuedByRecheck.ContainsKey(1)).IsTrue();
            await Assert.That(ledger.StatusOf(1)).IsEqualTo(MutantStatus.Pending);
            await Assert.That(sweep.ReroutedCold.ContainsKey(2)).IsTrue();
            await Assert.That(sweep.QueuedByRecheck.ContainsKey(2)).IsFalse();
            await Assert.That(ledger.StatusOf(2)).IsEqualTo(MutantStatus.Survived);

            sweep.MarkWarmFinished(settledAfterRecheck);
            await Assert.That(sweep.QueuedByRecheck.ContainsKey(2)).IsTrue();
            await Assert.That(ledger.StatusOf(2)).IsEqualTo(MutantStatus.Pending);

            var queued = new List<int>();
            while (coldChannel.Reader.TryRead(out var m))
            {
                queued.Add(m.Id);
            }
            await Assert.That(queued).IsEquivalentTo(new[] { 1, 2 });
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Test]
    public async Task A_cold_run_the_warm_read_and_the_second_pass_both_asked_for_is_counted_once()
    {
        var dir = Directory.CreateTempSubdirectory("mutato-overlap-count-");
        try
        {
            var fakeTests = Path.Combine(dir.FullName, "Fake.Tests.dll");
            File.WriteAllBytes(fakeTests, []);
            using var pool = new WorkerPool(fakeTests, typeof(WorkerPool).Assembly.Location, host: null,
                selection: null, new FakeTimeProvider());
            var coverage = new CoverageData(
                new Dictionary<int, string[]> { [1] = ["T1"], [2] = ["T1"] },
                new Dictionary<string, double> { ["T1"] = 10 },
                new Dictionary<string, double>());
            var sweep = new WarmSweep(pool, new CapturingUi(), coverage, [Mut(1), Mut(2)], timeoutSec: 10,
                suiteWallMs: 100, CancellationToken.None, new VerdictLedger(),
                confirmCold: (new HashSet<int> { 1, 2 }, Channel.CreateUnbounded<Mutant>().Writer));
            sweep.DeferToCold(Mut(1), 5, ColdReason.WarmFirst, coldVerdict: false);
            sweep.DeferToCold(Mut(2), 5, ColdReason.Unreached, coldVerdict: false);

            sweep.UncountSentToCold(2);

            await Assert.That(sweep.Runs.ColdConfirmations).IsEqualTo(1);
            await Assert.That(sweep.Reads.ToCold).IsEqualTo(0);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Test]
    public async Task A_mutant_waiting_for_the_second_pass_is_not_lost_when_every_lane_ends_first()
    {
        var dir = Directory.CreateTempSubdirectory("mutato-overlap-waiting-");
        try
        {
            // An empty test assembly: no worker starts, so the only lane ends at once.
            var fakeTests = Path.Combine(dir.FullName, "Fake.Tests.dll");
            File.WriteAllBytes(fakeTests, []);
            using var pool = new WorkerPool(fakeTests, typeof(WorkerPool).Assembly.Location, host: null,
                selection: null, TimeProvider.System);
            var coverage = new CoverageData(
                new Dictionary<int, string[]> { [1] = ["T1"], [2] = ["T1"] },
                new Dictionary<string, double> { ["T1"] = 10 },
                new Dictionary<string, double>());
            var sweep = new WarmSweep(pool, new CapturingUi(), coverage, [Mut(1), Mut(2)], timeoutSec: 10,
                suiteWallMs: 100, CancellationToken.None, new VerdictLedger(),
                awaitRecheck: new HashSet<int> { 2 });
            var pass = new TaskCompletionSource();

            var running = sweep.RunAsync(1, recheckPending: pass.Task);
            var endedBeforeThePass = await Task.WhenAny(running, Task.Delay(TimeSpan.FromSeconds(2))) == running;
            pass.SetResult();
            await running;

            await Assert.That(endedBeforeThePass).IsFalse();
            await Assert.That(sweep.Untaken.Select(m => m.Id)).Contains(2);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Test]
    public async Task PendingRecheck_cancel_and_dispose_signal_worker_and_track_completion()
    {
        var tcs = new TaskCompletionSource<RecheckOutcome>();
        var cancels = 0;
        var pending = new PendingRecheck("recheck", tcs.Task, () => cancels++);

        await Assert.That(pending.IsCompleted).IsFalse();
        pending.Cancel();
        pending.Dispose();
        await Assert.That(cancels).IsEqualTo(2);

        tcs.SetResult(new RecheckOutcome(new RecheckResult(1, 5, 0), null, 0, null));
        await Assert.That(pending.IsCompleted).IsTrue();
    }

    [Test]
    public async Task OutputFolder_uses_private_copies_while_writes_are_pending_and_shares_once_confirmed_clean()
    {
        var dir = Directory.CreateTempSubdirectory("mutato-overlap-folder-");
        try
        {
            var buildOut = Directory.CreateDirectory(Path.Combine(dir.FullName, "out")).FullName;
            var tests = Path.Combine(buildOut, "Fake.Tests.dll");
            File.WriteAllBytes(tests, [1, 2, 3]);
            using var folder = new OutputFolder(tests, copies: true);

            // While an overlapped recheck is pending, lane workers get distinct private copies.
            folder.WritesPending = true;
            using var pendingA = folder.For(lane: true);
            using var pendingB = folder.For(lane: true);
            await Assert.That(pendingA.Dir).IsNotEqualTo(pendingB.Dir);
            await Assert.That(pendingA.Dir).IsNotEqualTo(buildOut);

            // Once pass 2 confirms no writes, subsequent lane workers share one copy.
            folder.WritesPending = false;
            using var sharedA = folder.For(lane: true);
            using var sharedB = folder.For(lane: true);
            await Assert.That(sharedA.Dir).IsEqualTo(sharedB.Dir);
            await Assert.That(sharedA.Dir).IsNotEqualTo(pendingA.Dir);

            // If pass 2 did report writes before clearing WritesPending, lane workers keep private copies.
            folder.Writes = new OutputFolderWrites([('+', "out.txt")]);
            using var afterWritesA = folder.For(lane: true);
            using var afterWritesB = folder.For(lane: true);
            await Assert.That(afterWritesA.Dir).IsNotEqualTo(afterWritesB.Dir);
            await Assert.That(afterWritesA.Dir).IsNotEqualTo(sharedA.Dir);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Test]
    [Arguments(true, false, false)]
    [Arguments(false, true, false)]
    [Arguments(false, false, true)]
    public async Task RouteAsync_exempts_aborted_pending_recheck_from_RecheckUnanswered(bool routeAborted,
        bool outcomeAborted, bool expectedUnanswered)
    {
        var dir = Directory.CreateTempSubdirectory("mutato-overlap-route-abort-");
        try
        {
            var tests = Path.Combine(dir.FullName, "Fake.Tests.dll");
            File.WriteAllBytes(tests, []);
            var covFile = Path.Combine(dir.FullName, "cov.tsv");
            File.WriteAllLines(covFile, ["1\tTestA"]);

            var time = new FakeTimeProvider();
            var targetProj = Path.Combine(dir.FullName, "Lib.csproj");
            var plan = Plan(dir.FullName, tests, targetProj, time);
            var target = new BuiltTarget(targetProj, "Lib.dll", 0, 10);
            using var suite = new Suite(plan, tests, idBases: null, [target], [0], name: "Fake.Tests");
            var ui = new CapturingUi();
            await suite.SettleHostAsync([], CancellationToken.None, gated: "xunit");
            suite.OpenPool(run: null, ui);
            var history = new SuiteHistory(suite);
            history.Prepare(historyFile: null);
            var coverage = new SuiteCoverage(suite, history);

            var pending = new PendingRecheck("recheck",
                Task.FromResult(new RecheckOutcome(Recheck: null, RecheckFile: null, PeakBytes: 0, LateWrites: null,
                    Aborted: outcomeAborted)),
                () =>
                {
                });
            var baselineProp = typeof(SuiteCoverage).GetProperty(nameof(SuiteCoverage.Baseline))!;
            baselineProp.SetValue(coverage, new BaselineOutcome(Passed: 1, Failed: 0, CovFile: covFile, Recheck: null,
                RecheckFile: null, SuiteWallMs: 50, Quirks: [], PendingRecheck: pending));

            await coverage.RouteAsync(ui, [Mut(1)], historyFile: null, historyKeys: null, runBegan: 0,
                aborted: routeAborted);

            await Assert.That(coverage.RecheckUnanswered).IsEqualTo(expectedUnanswered);
            await Assert.That(ui.Notes.Any(n => n.Contains("did not complete", StringComparison.Ordinal)))
                .IsEqualTo(expectedUnanswered);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    private static RunPlan Plan(string dir, string tests, string targetProj, TimeProvider time) =>
        new(
            new MutationConfig(),
            new BuildTooling(dir, null, true, time, false, "Debug"),
            targetProj,
            [targetProj],
            null,
            tests,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            "xunit",
            2,
            false,
            1,
            10,
            0,
            RecheckMode.On,
            false,
            false,
            new HashSet<GatedOperator>(),
            false,
            true,
            false,
            null,
            null,
            true,
            null,
            null,
            ReuseMode.None,
            true,
            false,
            false)
        { Time = time };

    /// <summary>Where one suite reads its mutants, with its second pass folded in before routing or after it.</summary>
    private static async Task<SuiteCoverage> RoutedAsync(string dir, IReadOnlyList<Mutant> catalog, string[] pass1,
        string[] pass2, bool landsFirst)
    {
        var tests = Path.Combine(dir, "Fake.Tests.dll");
        File.WriteAllBytes(tests, []);
        var covFile = Path.Combine(dir, "cov.tsv");
        File.WriteAllLines(covFile, pass1);
        var recheckFile = Path.Combine(dir, "recheck.tsv");
        File.WriteAllLines(recheckFile, pass2);

        var time = new FakeTimeProvider();
        var targetProj = Path.Combine(dir, "Lib.csproj");
        var plan = Plan(dir, tests, targetProj, time);
        var suite = new Suite(plan, tests, idBases: null, [new BuiltTarget(targetProj, "Lib.dll", 0, 10)], [0],
            name: "Fake.Tests");
        var ui = new CapturingUi();
        await suite.SettleHostAsync([], CancellationToken.None, gated: "xunit");
        suite.OpenPool(run: null, ui);
        var history = new SuiteHistory(suite);
        history.Prepare(historyFile: null);
        var coverage = new SuiteCoverage(suite, history);

        var landed = new TaskCompletionSource<RecheckOutcome>();
        var outcome = new RecheckOutcome(new RecheckResult(1, 1, 0), recheckFile, PeakBytes: 0, LateWrites: null);
        if (landsFirst)
        {
            landed.SetResult(outcome);
        }
        // A suite this slow leaves the reroute budget room for one first-touch mutant.
        typeof(SuiteCoverage).GetProperty(nameof(SuiteCoverage.Baseline))!.SetValue(coverage,
            new BaselineOutcome(Passed: 1, Failed: 0, CovFile: covFile, Recheck: null, RecheckFile: null,
                SuiteWallMs: 600_000, Quirks: [], PendingRecheck: new PendingRecheck("recheck", landed.Task, () =>
                {
                })));
        typeof(SuiteCoverage).GetProperty(nameof(SuiteCoverage.RecheckView))!.SetValue(coverage,
            new BaselineOutcomeView(Passed: 1, Recheck: null, RecheckFile: null));
        await coverage.RouteAsync(ui, catalog, historyFile: null, historyKeys: null, runBegan: 0, aborted: false);
        if (!landsFirst)
        {
            coverage.ApplyRecheck(outcome, ui);
        }
        return coverage;
    }

    [Test]
    public async Task Every_mutant_gets_the_same_route_whether_the_second_pass_lands_before_routing_or_after()
    {
        var first = Directory.CreateTempSubdirectory("mutato-overlap-routes-first-");
        var after = Directory.CreateTempSubdirectory("mutato-overlap-routes-after-");
        try
        {
            // 1-4 and 6 are first-touch, and the budget moves only 1 cold.
            var catalog = Enumerable.Range(1, 7).Select(id => Mut(id)).ToList();
            string[] pass1 =
            [
                "1\tTestA\t" + CoverageMap.Sentinel,
                "2\tTestA\t" + MutantContext.TypeInit,
                "3\tTestA\t" + MutantContext.TypeInit + "\t" + MutantContext.OffFlow,
                "4\tTestA\t" + CoverageMap.Sentinel,
                "5\tTestA\t" + MutantContext.TypeInit,
                "6\tTestA",
                "7\tTestA",
            ];
            string[] pass2 = ["5\tTestA", "7\tTestA"];

            var before = (await RoutedAsync(first.FullName, catalog, pass1, pass2, landsFirst: true)).Routes;
            var late = (await RoutedAsync(after.FullName, catalog, pass1, pass2, landsFirst: false)).Routes;

            await Assert.That(before.FirstTouch.LeftWarm.Order()).IsEquivalentTo(new[] { 2, 3, 4, 6 });
            await Assert.That(before.WarmFirst.Select(m => m.Id)).IsEquivalentTo(new[] { 4, 5 });

            static string Shown(SuiteRoutes r)
            {
                static string Ids(IEnumerable<int> ids) => string.Join(",", ids.Order());

                return $"covered {Ids(r.WarmCovered.Select(m => m.Id))}; cold {Ids(r.Cold.Select(m => m.Id))}; "
                    + $"warm first {Ids(r.WarmFirst.Select(m => m.Id))}, routed so {Ids(r.WarmFirstRouted)}, "
                    + $"under a type initializer {Ids(r.TypeInitFirst)}; off flow {Ids(r.OffFlow.Select(m => m.Id))}; "
                    + $"left warm {Ids(r.FirstTouch.LeftWarm)}; "
                    + string.Join(" ", r.RouteOf.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}:{kv.Value}"));
            }

            await Assert.That(Shown(late)).IsEqualTo(Shown(before));
        }
        finally
        {
            first.Delete(recursive: true);
            after.Delete(recursive: true);
        }
    }

    [Test, NotInParallel("gui-session")]
    public async Task GuiRunUi_closes_overlapped_recheck_phase_separately_from_coverage()
    {
        var dir = Directory.CreateTempSubdirectory("mutato-overlap-gui-");
        try
        {
            var feedPath = Path.Combine(dir.FullName, "run.feed.jsonl");
            var time = new FakeTimeProvider();
            await using var session = GuiSession.Start(window: false, feedPath, "t", lanes: 2, coldSlots: 1, time)!;
            var inner = new CapturingUi();
            var ui = new GuiRunUi(inner, session);

            ui.BaselineStarted();
            time.Advance(TimeSpan.FromSeconds(2));
            ui.BaselineResult(green: true, passed: 10, failed: 0, cases: 10);
            ui.RecheckStarted("  second unmutated pass (recheck; --no-recheck skips it): re-running the suite …",
                overlapped: true);
            var eta = new SweepEta(new Dictionary<int, double> { [1] = 10 }, 0, 100, 1, time);
            ui.SweepStarted(1, 0, 0, 15000, eta);
            time.Advance(TimeSpan.FromSeconds(3));
            ui.RecheckFinished();
            await ui.SweepDone();
            await ui.StopAsync();
            session.End(0);
            await session.DisposeAsync();

            await Assert.That(inner.RecheckFinishedCalls).IsEqualTo(1);
            var phases = File.ReadAllLines(feedPath)
                .Select(l => JsonNode.Parse(l)!)
                .Where(n => n["ev"]!.GetValue<string>() == "phase")
                .Select(n => (Name: n["name"]!.GetValue<string>(), State: n["state"]!.GetValue<string>()))
                .ToList();
            await Assert.That(phases).Contains(("coverage", "start"));
            await Assert.That(phases).Contains(("coverage", "done"));
            await Assert.That(phases).Contains(("recheck", "start"));
            await Assert.That(phases).Contains(("recheck", "done"));
            await Assert.That(phases.IndexOf(("coverage", "done"))).IsLessThan(phases.IndexOf(("recheck", "start")));
            await Assert.That(phases.IndexOf(("sweep", "start"))).IsLessThan(phases.IndexOf(("recheck", "done")));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ReadLateFirstTouchAsync_prepopulates_covTests_for_reused_mutants_before_starting_lanes()
    {
        var dir = Directory.CreateTempSubdirectory("mutato-overlap-late-ft-");
        try
        {
            var fakeTests = Path.Combine(dir.FullName, "Fake.Tests.dll");
            File.WriteAllBytes(fakeTests, []);
            using var pool = new WorkerPool(fakeTests, typeof(WorkerPool).Assembly.Location, host: null,
                selection: null, new FakeTimeProvider());

            var m1 = Mut(1);
            var reusedA = Mut(2);
            var reusedB = Mut(3);
            var reusedC = Mut(4);
            var coverage = new CoverageData(
                new Dictionary<int, string[]>
                {
                    [1] = ["T1"],
                    [2] = ["T1", "T2"],
                    [3] = ["T2"],
                    [4] = ["T1"],
                },
                new Dictionary<string, double> { ["T1"] = 10, ["T2"] = 10 },
                new Dictionary<string, double>());
            var sweep = new WarmSweep(pool, new CapturingUi(), coverage, [m1], timeoutSec: 10, suiteWallMs: 100,
                CancellationToken.None, new VerdictLedger());

            await sweep.ReadLateFirstTouchAsync([reusedA, reusedB, reusedC], workers: 2);

            await Assert.That(sweep.CoveringOf(reusedA)).IsEquivalentTo(new[] { "T1", "T2" });
            await Assert.That(sweep.CoveringOf(reusedB)).IsEquivalentTo(new[] { "T2" });
            await Assert.That(sweep.CoveringOf(reusedC)).IsEquivalentTo(new[] { "T1" });
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task RerunWidenedAsync_clears_narrowed_survivors_to_Pending_when_aborted_or_worker_cannot_start(
        bool aborted)
    {
        var dir = Directory.CreateTempSubdirectory("mutato-overlap-widened-pending-");
        try
        {
            var fakeTests = Path.Combine(dir.FullName, "Fake.Tests.dll");
            File.WriteAllBytes(fakeTests, []);
            using var pool = new WorkerPool(fakeTests, typeof(WorkerPool).Assembly.Location, host: null,
                selection: null, new FakeTimeProvider());

            var m1 = Mut(1);
            var m2 = Mut(2);
            var coverage = new CoverageData(
                new Dictionary<int, string[]>
                {
                    [1] = ["T1", "T2"],
                    [2] = ["T1", "T2"],
                },
                new Dictionary<string, double> { ["T1"] = 10, ["T2"] = 10 },
                new Dictionary<string, double>());
            var ledger = new VerdictLedger();
            ledger.Record(1, MutantStatus.Survived, 10);
            ledger.Record(2, MutantStatus.Survived, 10);

            using var cts = new CancellationTokenSource();
            if (aborted)
            {
                cts.Cancel();
            }

            var sweep = new WarmSweep(pool, new CapturingUi(), coverage, [m1, m2], timeoutSec: 10, suiteWallMs: 100,
                cts.Token, ledger,
                narrowed: new Dictionary<int, string[]> { [1] = ["T1"], [2] = ["T1"] });

            await sweep.RerunWidenedAsync([m1, m2], workers: 2);

            await Assert.That(ledger.StatusOf(1)).IsEqualTo(MutantStatus.Pending);
            await Assert.That(ledger.StatusOf(2)).IsEqualTo(MutantStatus.Pending);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }
}
