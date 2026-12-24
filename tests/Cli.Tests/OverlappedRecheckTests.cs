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
            // for post-warm reconciliation so reuse is withdrawn first. Mutant 3 is narrowed -> widened on failed
            // idempotence.
            sweep.NotifyRecheck([m1, reused], new HashSet<int> { 2 }, failedIdempotence: true);
            // Calling a second time must not double-queue mutant 1.
            sweep.NotifyRecheck([m1], new HashSet<int> { 2 }, failedIdempotence: false);

            await Assert.That(sweep.QueuedByRecheck.ContainsKey(1)).IsTrue();
            await Assert.That(sweep.QueuedByRecheck.ContainsKey(4)).IsFalse();
            await Assert.That(sweep.ReroutedCold.ContainsKey(1)).IsTrue();
            await Assert.That(sweep.ReroutedCold.ContainsKey(4)).IsTrue();
            await Assert.That(sweep.FirstTouchLeftWarm).IsEquivalentTo(new[] { 2 });
            await Assert.That(sweep.DecidedNarrowed()).IsEmpty();
            await Assert.That(ui.ColdQueuedIds).IsEquivalentTo(new[] { 1 });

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
}
