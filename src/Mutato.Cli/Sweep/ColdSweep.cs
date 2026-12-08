using System.Diagnostics;
using System.Threading.Channels;
using Mutato.Cli.History;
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
        CancellationToken abort,
        bool quiet = false,
        Activity? trace = null,
        Func<Mutant, Activity?, Func<Task<FreshKill?>>?>? freshKill = null,
        Func<string, string?>? uidOfPrinted = null)
    {
        var outcome = new ColdPhaseOutcome();
        // Cold cooperative deadline: a one-shot subprocess has no host to call ArmDeadline, so pass
        // the budget via env and let MutantContext's cctor arm it (woven checkpoints +
        // MutationTesting.CancellationToken then work cold too). See ColdBudget for the sizing.
        //
        // Bound on draining a child's stdout/stderr after the tree-kill (see below).
        const int PipeDrainGraceMs = 5_000;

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
            : TestHostRegistry.ColdExecFilterArgs(testDir, selection, TestSelection.CandidateClasses(tests));

        var coldGate = new SemaphoreSlim(slots);
        // Fresh workers trying a cold mutant's likely killers at once, a quarter of the cold slots: enough to keep
        // the probes inside the warm phase, few enough to add no more than a lane or so of CPU each.
        var probeGate = new SemaphoreSlim(Math.Max(2, slots / 4));

        async Task RunOneMutantAsync(Mutant m)
        {
            var coldSpan = RunTrace.ColdMutant(trace, m, route);
            var admissionSpan = RunTrace.ColdAdmission(coldSpan);
            var queuedAt = Stopwatch.GetTimestamp();
            await coldGate.WaitAsync();
            var slotWait = Stopwatch.GetElapsedTime(queuedAt);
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
                        ledger.Record(m.Id, MutantStatus.Killed, killedBy: known.Uid,
                            reason: $"{route(m)}: {known.Detail ?? "a test failed"} ({known.How}, alone in a fresh process)");
                        coldSpan?.SetTag("status", nameof(MutantStatus.Killed));
                        RunTrace.EndColdAdmission(admissionSpan, slotWait, default);
                        if (!quiet)
                        {
                            ui.ColdFinished(m, MutantStatus.Killed);
                        }
                        return;
                    }
                }

                var admissionWait = await admission.AdmitAsync(abort);
                admitted = true;
                RunTrace.EndColdAdmission(admissionSpan, slotWait, admissionWait);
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
                // The limit that ended the last attempt, for a hang: the stall window, the deadline or the hard
                // kill. 0 when none did.
                var hangLimitMs = 0;
                // One cold attempt. Factored out because an apparent SURVIVOR from a bailing run
                // cannot be believed until its count or a plain re-run says so — see the confirmation below.
                async Task<(MutantStatus Status, string? Inferred, string? KilledBy, string? Evidence, SnapshotKill? Snapshot)> RunOneAsync(
                    bool withBail)
                {
                    hangLimitMs = 0;
                    // A copy of the tests' folder no other process has run in, removed once the attempt
                    // is over (after its process, which is disposed first).
                    using var folder = pool.Folder.Fresh();
                    ProcessStartInfo psi;
                    if (TestHostRegistry.Info(effHost).ColdViaWorker)
                    {
                        // Run the suite through a fresh mutato cold worker (the test selection rides along
                        // inside the recipe) rather than `dotnet exec tests.dll`. Required for VSTest,
                        // whose test app has an EMPTY auto-generated Main — a bare exec would run
                        // nothing, exit 0, and score every cold mutant Survived. Preferred everywhere
                        // else because a bare exec keeps mutato out of the loop: it cannot stop at the
                        // first failure, and it cannot tell a hung suite from a slow one.
                        psi = pool.ColdRunPsi(folder);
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
                    (string Uid, string? Detail, string? SnapshotFile)? killer = null;
                    var snapshotFailures = new List<(string Uid, string File)>();
                    var suiteFinished = false;
                    (int Passed, int Failed)? testsRun = null;
                    string? stallLine = null;
                    var se = Task.Run(async () =>
                    {
                        try
                        {
                            string? line;
                            while ((line = await cp.StandardError.ReadLineAsync()) is not null)
                            {
                                if (ColdVerdict.ParseKilledBy(line) is { } k)
                                {
                                    lock (killerGate)
                                    {
                                        killer ??= k;
                                        if (k.SnapshotFile is { } file)
                                        {
                                            snapshotFailures.Add((k.Uid, file));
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
                    using var killAt = CancellationTokenSource.CreateLinkedTokenSource(abort);
                    killAt.CancelAfter(budget.HardKillMs);
                    MutantStatus status;
                    string? inferred = null, evidence = null;
                    var hardKilled = false;
                    try
                    {
                        await cp.WaitForExitAsync(killAt.Token);
                        // A non-zero exit during an abort is ambiguous — a terminal-delivered
                        // Ctrl-C SIGINTs the subprocess too — so it stays Pending, never a
                        // claimed kill. Exit 0 (the full suite ran green) is still trustworthy.
                        status = cp.ExitCode != 0
                            ? abort.IsCancellationRequested ? MutantStatus.Pending : MutantStatus.Killed
                            : MutantStatus.Survived;
                        // A mutant that hung and gave up on itself is a HANG, not a plain kill. Same
                        // verdict either way, but the report should say which — an anonymous cold kill
                        // would make a slow cold tail unreadable.
                        if (status == MutantStatus.Killed)
                        {
                            if (cp.ExitCode == ColdVerdict.Stalled)
                            {
                                outcome.CountStalled();
                                inferred = "stalled (no test completed inside the stall window)";
                                hangLimitMs = budget.StallMs;
                                evidence = $"stalled — no test completed inside the {budget.StallMs} ms stall window";
                            }
                            else if (cp.ExitCode == ColdVerdict.Incomplete)
                            {
                                outcome.CountDeadline();
                                inferred = "ran past the cold deadline";
                                hangLimitMs = budget.DeadlineMs;
                                evidence = $"ran past the {budget.DeadlineMs} ms cold deadline";
                            }
                            else
                            {
                                // The exit-code contract is our cold worker's; a bare exec's runner has
                                // its own (MTP's 3 is an aborted session, not empty discovery), so only
                                // the code both agree on — 2, a failed test — is read for one.
                                evidence = cp.ExitCode switch
                                {
                                    ColdVerdict.TestFailed => "a test failed",
                                    ColdVerdict.DiscoveryEmpty when TestHostRegistry.Info(effHost).ColdViaWorker =>
                                        "discovery found no tests",
                                    _ => $"the test run exited {cp.ExitCode}",
                                };
                            }
                        }
                        else if (status == MutantStatus.Survived)
                        {
                            evidence = "the full suite passed";
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        hardKilled = true;
                        status = abort.IsCancellationRequested ? MutantStatus.Pending : MutantStatus.Killed;
                        if (status == MutantStatus.Killed)
                        {
                            inferred = "hard-killed at the cold budget";
                            hangLimitMs = budget.HardKillMs;
                            evidence = $"hard-killed at the {budget.HardKillMs} ms cold budget";
                        }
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
                    await Task.WhenAny(Task.WhenAll(so, se), Task.Delay(PipeDrainGraceMs));
                    // Only a green run is read, and only all of it: a drain cut short by the grace above
                    // may have lost the summary, and then there is nothing to read.
                    lastOutput = null;
                    if (!viaWorker && status == MutantStatus.Survived && so.IsCompletedSuccessfully)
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
                    (string Uid, string? Detail, string? SnapshotFile)? named;
                    SnapshotKill? namedSnapshots;
                    lock (killerGate)
                    {
                        named = killer;
                        namedSnapshots = snapshotFailures.Count > 0
                            ? new SnapshotKill(m, snapshotFailures.ToList(), suiteFinished)
                            : null;
                        if (attempt is not null)
                        {
                            RunTrace.EndColdAttempt(attempt, status, hardKilled, hardKilled ? null : cp.ExitCode, abort.IsCancellationRequested,
                                testsRun, named?.Uid, named?.Detail, stallLine,
                                !viaWorker && so.IsCompletedSuccessfully ? so.Result : null);
                        }
                    }
                    if (status == MutantStatus.Killed && inferred is null && named is { } by)
                    {
                        return (status, null, by.Uid, by.Detail ?? "a test failed", namedSnapshots);
                    }
                    // A bare exec names no test, but its runner prints the failure.
                    var printed = status == MutantStatus.Killed && inferred is null && so.IsCompletedSuccessfully
                        && SnapshotFiles.NameIn(so.Result) is not null;
                    // ... and the test it failed on, which names the kill when it resolves to one of this run's tests.
                    // Read apart from lastOutput, which is only ever a green run's.
                    string? printedKiller = null;
                    if (!viaWorker && status == MutantStatus.Killed && inferred is null && uidOfPrinted is not null
                        && so.IsCompletedSuccessfully)
                    {
                        try
                        {
                            printedKiller = ColdOutput.Parse(so.Result).FirstFailed is { } ff ? uidOfPrinted(ff) : null;
                        }
                        catch (Exception)
                        {
                            // Unreadable output names nobody; the kill stands on the exit code.
                        }
                    }
                    return (status, inferred, printedKiller, evidence, printed
                        ? new SnapshotKill(m, [], SuiteFinished: false)
                        : null);
                }

                var (status, inferred, killedBy, evidence, snapshot) = await RunOneAsync(withBail: execBail.Length > 0);
                // The warm loop's invariant, spelled for a process (WarmHostLoop's fail-fast rerun,
                // MtpHost.FailFastMayDropFailure): a fail-fast abort can tear the session down before
                // the failing result reaches the consumer AND before the EXIT CODE reflects it, which
                // reads here as a clean green — a spurious SURVIVED. The warm path notices via
                // `Passed < requested`; here the runner's own summary gives the same count, and a run
                // that passed as many tests as the baseline, failing none, dropped nothing. Anything
                // less certain (no summary, a short or different count) is re-run exhaustively. Kills
                // (non-zero) are never ambiguous — a bail cannot invent a failure — so they are never
                // re-run.
                if (execBail.Length > 0 && status == MutantStatus.Survived && !abort.IsCancellationRequested)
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
                        (status, inferred, killedBy, evidence, snapshot) = await RunOneAsync(withBail: false);
                    }
                }

                // A hang's limit against what a clean cold run is expected to take.
                ledger.Record(m.Id, status, inferredReason: inferred, killedBy: killedBy,
                    reason: evidence is null ? null : $"{route(m)}: {evidence}",
                    overrun: inferred is null ? 0 : RunHistory.Overrun(hangLimitMs, budget.ExpectedRunMs));
                coldSpan?.SetTag("status", status.ToString());
                coldSpan?.SetTag("inferred", inferred);
                if (snapshot is not null)
                {
                    outcome.SnapshotKills.Add(snapshot);
                }
                if (!quiet)
                {
                    ui.ColdFinished(m, status);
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
        await foreach (var m in cold.ReadAllAsync())
        {
            outcome.Ran[m.Id] = true;
            running.Add(RunOneMutantAsync(m));
        }

        await Task.WhenAll(running);
        return outcome;
    }
}
