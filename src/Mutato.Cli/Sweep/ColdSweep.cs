using System.Diagnostics;
using System.Threading.Channels;
using Mutato.Cli.History;
using Mutato.Cli.Infra;
using Mutato.Cli.Model;
using Mutato.Cli.Presentation;
using Mutato.Cli.Tracing;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Sweep;

/// <summary>A cold mutant killed by a test alone in a fresh worker started with it active: the test, what it said,
/// and how the test was chosen, for the status reason.</summary>
internal sealed record FreshKill(string Uid, string? Detail, string How);

// The cold phase: .cctor mutants each in a fresh test process (the warm hosts can't
// re-run a static ctor), overlapping the warm phase, up to `slots` at once as ColdAdmission allows.
internal static class ColdSweep
{
    public static Task<ColdPhaseOutcome> RunAsync(List<Mutant> cold, RunUi ui, WorkerPool pool, string effHost,
        string tests, string testDir, TestSelection? selection, int baselinePassed, int slots, ColdAdmission admission,
        ColdBudget budget, VerdictLedger ledger, Func<Mutant, string> route, CancellationToken abort, bool quiet = false,
        Activity? trace = null)
    {
        var queue = Channel.CreateUnbounded<Mutant>();
        foreach (var m in cold)
        {
            queue.Writer.TryWrite(m);
        }

        queue.Writer.Complete();
        return RunAsync(queue.Reader, ui, pool, effHost, tests, testDir, selection, baselinePassed, slots,
            admission, budget,
            ledger, route, abort, quiet, trace);
    }

    public static async Task<ColdPhaseOutcome> RunAsync(ChannelReader<Mutant> cold, RunUi ui, WorkerPool pool, string effHost,
        string tests, string testDir, TestSelection? selection, int baselinePassed, int slots, ColdAdmission admission, ColdBudget budget,
        VerdictLedger ledger,
        Func<Mutant, string> route,
        CancellationToken runAbort,
        bool quiet = false,
        Activity? trace = null,
        Func<Mutant, Activity?, Func<Task<FreshKill?>>?>? freshKill = null,
        Func<string, string?>? uidOfPrinted = null)
    {
        var outcome = new ColdPhaseOutcome();
        // A worker whose test runner refused to run stops the phase as an abort does: no new cold run starts, the
        // ones running are killed and left unscored, and the refusal is what the phase ends with.
        using var refused = new CancellationTokenSource();
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(runAbort, refused.Token);
        var abort = stopping.Token;
        // Cold cooperative deadline: a one-shot subprocess has no host to call ArmDeadline, so pass
        // the budget via env and let MutantContext's cctor arm it (woven checkpoints +
        // MutationTesting.CancellationToken then work cold too). See ColdBudget for the sizing.
        //
        // Bound on draining a child's stdout/stderr after the tree-kill (see below).
        const int PipeDrainGraceMs = 5_000;
        // How long a killed process gets to exit before its slot is given up on.
        const int ExitWaitMs = 10_000;

        // Fail-fast for the bare cold exec, resolved once. Empty for a ColdViaWorker host: that path
        // launches our own cold worker and never sees these args, so asking the directory would
        // advertise a bail the process could not perform (a `--host vstest` run whose test dir also
        // carries TUnit.Engine.dll).
        var execBail = TestHostRegistry.Info(effHost).ColdViaWorker
            ? Array.Empty<string>()
            : TestHostRegistry.ColdExecBailArgs(testDir);
        // The selection for the bare cold exec, resolved once: the exact classes it names (see TestSelection). A
        // ColdViaWorker host takes the selection inside its recipe instead.
        var execFilter = selection is null || TestHostRegistry.Info(effHost).ColdViaWorker
            ? Array.Empty<string>()
            : TestHostRegistry.ColdExecFilterArgs(testDir, selection, TestCandidates.Of(tests));

        var coldGate = new SemaphoreSlim(slots);
        // Fresh workers trying a cold mutant's likely killers at once, a quarter of the cold slots: enough to keep
        // the probes inside the warm phase, few enough to add no more than a lane or so of CPU each.
        var probeGate = new SemaphoreSlim(Math.Max(2, slots / 4));

        async Task RunOneMutantAsync(Mutant m)
        {
            var coldSpan = RunTrace.ColdMutant(trace, m, route);
            var admissionSpan = RunTrace.ColdAdmission(coldSpan);
            var queuedAt = pool.Time.GetTimestamp();
            await coldGate.WaitAsync();
            var slotWait = pool.Time.GetElapsedTime(queuedAt);
            var admitted = false;
            try
            {
                // Last run's killer, or a likely one (the cold probe), alone in a fresh process: a kill there is
                // observed like any other, and costs a test or a few where the run below costs the suite. Anything else
                // falls through to that run. A fresh worker runs one test at a time, as a lane does, so it waits for a
                // probe slot and not for the admission below, which prices every process as a whole-suite run and would
                // run the probes one at a time. Only where
                // the lanes don't fit at their expected size does it also wait for memory, as one more lane. A
                // mutant that gets no try waits for neither.
                var started = false;
                if (freshKill is not null && !abort.IsCancellationRequested)
                {
                    FreshKill? known = null;
                    try
                    {
                        if (freshKill(m, coldSpan) is { } attempt)
                        {
                            await probeGate.WaitAsync(abort);
                            var freshAdmitted = false;
                            try
                            {
                                var freshWait = await admission.AdmitFreshAsync(abort);
                                freshAdmitted = true;
                                if (freshWait >= TimeSpan.FromMilliseconds(1))
                                {
                                    coldSpan?.SetTag("fresh_memory_ms", freshWait.TotalMilliseconds);
                                }
                                if (!quiet)
                                {
                                    ui.ColdStarted(m);
                                }
                                started = true;
                                known = await attempt();
                            }
                            finally
                            {
                                if (freshAdmitted)
                                {
                                    admission.FreshFinished();
                                }
                                probeGate.Release();
                            }
                        }
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        // A try in a fresh worker can only spare the cold run, never replace its verdict: whatever
                        // went wrong, the cold run below decides, as it would have without the try.
                        coldSpan?.SetTag("fresh_error", $"{e.GetType().Name}: {e.Message}");
                        known = null;
                    }
                    if (known is not null)
                    {
                        var fresh = ColdDecision.FreshKill(known.Uid, known.Detail, known.How);
                        ledger.Record(m.Id, fresh.Status, killedBy: fresh.KilledBy, reason: fresh.Reason(route(m)));
                        coldSpan?.SetTag("status", nameof(MutantStatus.Killed));
                        RunTrace.EndColdAdmission(admissionSpan, slotWait, default, default, default);
                        if (!quiet)
                        {
                            ui.ColdFinished(m, MutantStatus.Killed);
                        }
                        return;
                    }
                }

                var admissionWait = await admission.AdmitAsync(abort);
                admitted = true;
                RunTrace.EndColdAdmission(admissionSpan, slotWait, admissionWait.Turn, admissionWait.Cpu,
                    admissionWait.Memory);
                if (abort.IsCancellationRequested)
                {
                    return; // not started — stays Pending (unscored)
                }
                if (!quiet && !started)
                {
                    ui.ColdStarted(m);
                }
                else if (!quiet)
                {
                    // The fresh-worker try missed: the suite run starts its own hard-kill clock now.
                    ui.ColdSuiteStarted(m);
                }

                // What the last bare exec printed about itself, for the confirmation below.
                ColdOutput? lastOutput = null;
                // One cold attempt: what its process did, settled into a verdict. Factored out because an apparent
                // SURVIVOR from a bailing run cannot be believed until its count or a plain re-run says so — see the
                // confirmation below.
                async Task<(ColdSettlement Verdict, CollisionKill? Collision)> RunOneAsync(bool withBail)
                {
                    // A copy of the tests' folder no other process has run in, removed once the attempt
                    // is over (after its process, which is disposed first).
                    using var folder = pool.Folder.Fresh();
                    using var slot = TestSlot.Take();
                    ProcessStartInfo psi;
                    if (TestHostRegistry.Info(effHost).ColdViaWorker)
                    {
                        // Run the suite through a fresh mutato cold worker (the test selection rides along
                        // inside the recipe) rather than `dotnet exec tests.dll`. Required for VSTest,
                        // whose test app has an EMPTY auto-generated Main — a bare exec would run
                        // nothing, exit 0, and score every cold mutant Survived. Preferred everywhere
                        // else because a bare exec keeps mutato out of the loop: it cannot stop at the
                        // first failure, and it cannot tell a hung suite from a slow one.
                        psi = pool.ColdRunPsi(folder, slot);
                    }
                    else
                    {
                        // From its folder, as a worker starts: a test that writes beside itself writes into the copy.
                        psi = new ProcessStartInfo("dotnet")
                        {
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            UseShellExecute = false,
                            WorkingDirectory = folder.Dir,
                        };
                        slot.ApplyTo(psi);
                        psi.ArgumentList.Add("exec");
                        psi.ArgumentList.Add(folder.Tests);
                        foreach (var a in execFilter)
                        {
                            psi.ArgumentList.Add(a);
                        }

                        // Bail on the first failure. The bare exec cannot be stopped by us mid-suite, but
                        // the runner can stop itself, and everything after the first failing test is time
                        // spent to learn nothing. On a suite whose cold mutants mostly die this is the
                        // difference between a full suite each and a couple of
                        // seconds each. Dropped on the confirmation pass, which must be exhaustive.
                        if (withBail)
                        {
                            foreach (var a in execBail)
                            {
                                psi.ArgumentList.Add(a);
                            }
                        }
                    }

                    psi.Environment["MUTANT_ACTIVE_ID"] = m.Id.ToString();
                    psi.Environment["MUTANT_DEADLINE_MS"] = budget.DeadlineMs.ToString();
                    TestHostEnv.Scrub(psi);
                    IdBases.ApplyTo(psi, pool.IdBases);
                    var viaWorker = TestHostRegistry.Info(effHost).ColdViaWorker;
                    // Only our cold worker acts on this (a bare exec has nothing watching), and only when the
                    // baseline had timings to size the window from.
                    if (budget.StallMs > 0 && viaWorker)
                    {
                        psi.Environment["MUTANT_STALL_MS"] = budget.StallMs.ToString();
                    }

                    var attempt = RunTrace.ColdAttempt(
                        coldSpan,
                        m.Id,
                        // Our cold worker always stops at the first failure; a bare exec only when it was
                        // handed the fail-fast arguments.
                        viaWorker || (withBail && execBail.Length > 0),
                        viaWorker);
                    using var cp = Process.Start(psi)!;
                    attempt?.SetTag("pid", cp.Id);
                    pool.Cpu.Track(cp, cold: true);
                    var so = cp.StandardOutput.ReadToEndAsync();
                    // Stderr is read line by line so our cold worker's killed-by line is caught
                    // the moment it is written: a descendant still holding the pipe open past the
                    // bounded drain below would otherwise take the attribution down with the drain.
                    var killerGate = new object();
                    (string Uid, string? Detail, string? Collision)? killer = null;
                    var collisions = new List<(string Uid, string On)>();
                    var suiteFinished = false;
                    var portTaken = false;
                    (int Passed, int Failed)? testsRun = null;
                    string? stallLine = null;
                    string? hostError = null;
                    var se = Task.Run(async () =>
                    {
                        try
                        {
                            string? line;
                            while ((line = await cp.StandardError.ReadLineAsync()) is not null)
                            {
                                if (Collisions.IsPort(line))
                                {
                                    lock (killerGate)
                                    {
                                        portTaken = true;
                                    }
                                }
                                if (ColdVerdict.ParseKilledBy(line) is { } k)
                                {
                                    lock (killerGate)
                                    {
                                        killer ??= k;
                                        if (k.Collision is { } file)
                                        {
                                            collisions.Add((k.Uid, file));
                                        }
                                    }
                                }
                                else if (line == ColdVerdict.SuiteFinishedLine)
                                {
                                    lock (killerGate)
                                    {
                                        suiteFinished = true;
                                    }
                                }
                                else if (ColdVerdict.ParseTestsRun(line) is { } count)
                                {
                                    lock (killerGate)
                                    {
                                        testsRun = count;
                                    }
                                }
                                else if (line.StartsWith(ColdVerdict.StallLinePrefix, StringComparison.Ordinal))
                                {
                                    lock (killerGate)
                                    {
                                        stallLine = line;
                                    }
                                }
                                else if (line.StartsWith(WorkerExit.HostErrorLine, StringComparison.Ordinal))
                                {
                                    lock (killerGate)
                                    {
                                        hostError = line[WorkerExit.HostErrorLine.Length..];
                                    }
                                }
                            }
                        }
                        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
                        {
                            // The process was disposed under a reader the drain stopped waiting for.
                        }
                    });
                    // Async wait — a blocking WaitForExit here would run INLINE on the spawning
                    // thread (the async lambda has not yielded yet) and serialize the whole pool.
                    // The backstop CTS is linked to the abort token so a Ctrl-C kills in-flight
                    // cold subprocesses NOW instead of letting them run out their suites; an
                    // abort-triggered kill stays Pending — the exit was ours, not a verdict.
                    using var budgetSpent = new CancellationTokenSource(TimeSpan.FromMilliseconds(budget.HardKillMs),
                        pool.Time);
                    using var killAt = CancellationTokenSource.CreateLinkedTokenSource(abort, budgetSpent.Token);
                    // A non-zero exit during an abort is ambiguous — a terminal-delivered Ctrl-C SIGINTs the
                    // subprocess too — and so is a kill the abort caused; ColdDecision reads both as no verdict.
                    ColdReading reading;
                    var hardKilled = false;
                    try
                    {
                        await cp.WaitForExitAsync(killAt.Token);
                        reading = new ColdReading(cp.ExitCode, abort.IsCancellationRequested, viaWorker, null);
                    }
                    catch (OperationCanceledException)
                    {
                        hardKilled = true;
                        reading = new ColdReading(null, abort.IsCancellationRequested, viaWorker, null);
                    }
                    // The attempt is decided. Kill the whole tree (best-effort) and BOUND the
                    // stdout/stderr drain: a child that outlived the one-shot still holding the
                    // pipe open — e.g. an ASP.NET in-memory host a mutant kept from disposing —
                    // would otherwise hang `ReadToEnd` forever and stall the entire cold phase. Tree-kill
                    // reaps a still-attached child; the bounded drain covers one already reparented past it.
                    try
                    {
                        cp.Kill(entireProcessTree: true);
                    }
                    catch { }
                    // The kill is a signal: until the process exits, its slot and its ports are still in use.
                    try
                    {
                        using var exitWait = new CancellationTokenSource(
                            TimeSpan.FromMilliseconds(ExitWaitMs),
                            pool.Time);
                        await cp.WaitForExitAsync(exitWait.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        slot.Keep();
                    }
                    await Task.WhenAny(
                        Task.WhenAll(so, se),
                        Task.Delay(TimeSpan.FromMilliseconds(PipeDrainGraceMs), pool.Time));
                    // Only a green run is read, and only all of it: a drain cut short by the grace above
                    // may have lost the summary, and then there is nothing to read.
                    lastOutput = null;
                    if (!viaWorker && reading.ExitCode == 0 && so.IsCompletedSuccessfully)
                    {
                        try
                        {
                            lastOutput = ColdOutput.Parse(so.Result);
                        }
                        catch (Exception)
                        {
                            // This reads whatever a suite printed; unreadable is the same as absent.
                        }
                    }
                    // Our own cold workers name the test that failed; a bare exec cannot, and
                    // its kill stays attributed to the exit code alone.
                    (string Uid, string? Detail, string? Collision)? named;
                    CollisionKill? namedCollisions;
                    bool portCrash;
                    (int Passed, int Failed)? ran;
                    string? stalled;
                    lock (killerGate)
                    {
                        named = killer;
                        portCrash = portTaken && killer is null && Collisions.Enabled;
                        (ran, stalled) = (testsRun, stallLine);
                        namedCollisions = collisions.Count > 0
                            ? new CollisionKill(m, collisions.ToList(), suiteFinished)
                            : null;
                    }
                    if (viaWorker && reading.ExitCode == WorkerExit.HostError && !abort.IsCancellationRequested)
                    {
                        string? reason;
                        lock (killerGate)
                        {
                            reason = hostError;
                        }

                        refused.Cancel();
                        throw ExitException.Refused(WorkerExit.HostErrorRefusal(reason));
                    }

                    var verdict = ColdDecision.Settle(
                        reading with { Killer = named is { } k ? (k.Uid, k.Detail) : null },
                        budget);
                    if (verdict.Hang == ColdHang.Stalled)
                    {
                        outcome.CountStalled();
                    }
                    else if (verdict.Hang == ColdHang.Deadline)
                    {
                        outcome.CountDeadline();
                    }
                    if (attempt is not null)
                    {
                        RunTrace.EndColdAttempt(attempt, verdict.Status, hardKilled, hardKilled ? null : cp.ExitCode,
                            abort.IsCancellationRequested, ran, named?.Uid, named?.Detail, stalled,
                            ColdOutput.ForTrace(!viaWorker && so.IsCompletedSuccessfully ? so.Result : null));
                    }
                    if (verdict.KilledBy is not null)
                    {
                        return (verdict, namedCollisions);
                    }
                    // A bare exec names no test, but its runner prints the failure.
                    var printed = verdict.Unnamed && so.IsCompletedSuccessfully
                        && Collisions.NameIn(so.Result) is not null;
                    // ... and the test it failed on, which names the kill when it resolves to one of this run's tests.
                    // Read apart from lastOutput, which is only ever a green run's.
                    if (!viaWorker && verdict.Unnamed && uidOfPrinted is not null && so.IsCompletedSuccessfully)
                    {
                        try
                        {
                            verdict = verdict with
                            {
                                KilledBy = ColdOutput.Parse(so.Result).FirstFailed is { } ff ? uidOfPrinted(ff) : null,
                            };
                        }
                        catch (Exception)
                        {
                            // Unreadable output names nobody; the kill stands on the exit code.
                        }
                    }
                    return (verdict, printed || (portCrash && verdict.Unnamed)
                        ? new CollisionKill(m, [], SuiteFinished: false, PortCrash: portCrash)
                        : null);
                }

                var (verdict, collision) = await RunOneAsync(withBail: execBail.Length > 0);
                // The warm loop's invariant, spelled for a process (WarmHostLoop's fail-fast rerun,
                // MtpHost.FailFastMayDropFailure): in process, a fail-fast abort can tear the session down
                // before the failing result reaches the consumer. An exit code that missed the failure the
                // same way would read here as a clean green — a spurious SURVIVED. The warm path notices via
                // `Passed < requested`; here the runner's own summary gives the same count, and a run
                // that passed as many tests as the baseline, failing none, dropped nothing. Anything
                // less certain (no summary, a short or different count) is re-run exhaustively. Kills
                // (non-zero) are never ambiguous — a bail cannot invent a failure — so they are never
                // re-run.
                if (execBail.Length > 0 && verdict.Status == MutantStatus.Survived && !abort.IsCancellationRequested)
                {
                    var why = lastOutput is null ? "no test summary" : lastOutput.WhyRerun(baselinePassed);
                    coldSpan?.SetTag("bail_recheck", why ?? "skipped: the whole suite passed");
                    if (why is null)
                    {
                        outcome.CountCountConfirmed();
                    }
                    else
                    {
                        outcome.CountBailRecheck(why);
                        (verdict, collision) = await RunOneAsync(withBail: false);
                    }
                }

                // A hang's limit against what a clean cold run is expected to take.
                ledger.Record(m.Id, verdict.Status, inferredReason: verdict.Inferred, killedBy: verdict.KilledBy,
                    reason: verdict.Reason(route(m)),
                    overrun: verdict.Inferred is null
                        ? 0
                        : RunHistory.Overrun(verdict.HangLimitMs(budget), budget.ExpectedRunMs));
                coldSpan?.SetTag("status", verdict.Status.ToString());
                coldSpan?.SetTag("inferred", verdict.Inferred);
                if (collision is not null)
                {
                    outcome.CollisionKills.Add(collision);
                }
                if (!quiet)
                {
                    ui.ColdFinished(m, verdict.Status);
                }
            }
            catch (OperationCanceledException) when (abort.IsCancellationRequested)
            {
                // Aborted while waiting for a probe slot: not started, so it stays Pending (unscored).
            }
            finally
            {
                coldSpan?.Stop();
                if (admitted)
                {
                    admission.Finished();
                }
                coldGate.Release();
            }
        }

        var running = new List<Task>();
        try
        {
            await foreach (var m in cold.ReadAllAsync(refused.Token))
            {
                outcome.Ran[m.Id] = true;
                running.Add(RunOneMutantAsync(m));
            }
        }
        catch (OperationCanceledException) when (refused.IsCancellationRequested)
        {
            // Refused: the mutants still queued stay Pending.
        }

        await Task.WhenAll(running);
        return outcome;
    }
}
