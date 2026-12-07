namespace Mutato.Cli;

/// <summary>Everything a run learned about whether its own verdicts can be believed (#170),
/// as plain sentences for the HTML report's trust banner. Empty when nothing is suspect — the
/// banner then never renders, so a clean run looks clean.</summary>
internal static class TrustNotes
{
    public static List<string> For(IsolationAudit? audit, FirstTouchScan firstTouch,
        InstrumentationRecovery? recovery = null, WarmRecycles recycles = default,
        BindRecurrence binds = default, ReuseSummary? reuse = null, IReadOnlySet<int>? leftWarm = null,
        string? linked = null, bool leakSpreads = false, int systemicHardKills = 0, IReadOnlyList<string>? leftOut = null)
    {
        // The mutants the reports mark (#567): the scan's left-warm set, less any a cold run went on to decide.
        var marked = (leftWarm ?? firstTouch.LeftWarm).Count;
        var notes = new List<string>();
        // First, because it voids every warm verdict on the page (#820).
        if (systemicHardKills > 0)
        {
            notes.Add($"Systemic: every warm run was hard-killed with no test running. All {systemicHardKills:N0} were "
                + "stuck in the suite's set-up or teardown (its fixtures, or a container that won't start or stop), not on "
                + "a mutant, so the kills they show are no result and the run gives no score. `dotnet test` on the suite "
                + "shows whether its fixtures run.");
        }
        // Not a verdict problem but a coverage one (#856): the score leaves out what only those suites test.
        if (leftOut is { Count: > 0 })
        {
            notes.Add(leftOut.Count == 1
                ? $"1 suite was left out of this run, its baseline red: {leftOut[0]}. "
                : $"{leftOut.Count} suites were left out of this run, their baselines red: {string.Join(", ", leftOut)}. ");
            var (they, hold) = leftOut.Count == 1 ? ("it", "holds") : ("they", "hold");
            notes[^1] += $"A mutant {they} reach{(they == "it" ? "es" : "")} was scored by the other suites that reach "
                + $"it, so a test only {they} {hold} didn't get a say; a target no other suite reaches is not in the score. "
                + "Fix or exclude the failing tests (--exclude-test-class) to keep a suite in the run.";
        }
        // Not a verdict problem but a reading one (#572): the verdicts on those files are right about the target,
        // and wrong about what the tests check. LinkedSources has the sentence; the console prints the same one.
        if (linked is not null)
        {
            notes.Add(linked);
        }

        // Not suspect, but not observed in this run either, and a reader should know which verdicts those are (#502).
        if (reuse is { } ru && ru.Total > 0)
        {
            notes.Add($"{ru.Survivors:N0} survivor(s), {ru.Kills:N0} kill(s) and {ru.Hangs:N0} hang(s) were taken from the run history rather than "
                + "re-run: each has held that verdict without ever flipping, and its source lines, its covering tests' names "
                + "and code, the engine and the host are all unchanged. A change elsewhere in the code under test, or to a "
                + $"file a test reads, is what would not be caught. {ru.Rechecked:N0} other reusable verdict(s) were re-run as "
                + "this run's re-check, and "
                + (ru.Disagreed == 0 ? "all agreed. " : $"{ru.Disagreed:N0} disagreed (no longer reused). ")
                + "--no-reuse re-scores them all.");
        }
        // Not a verdict problem but a DENOMINATOR problem, and it belongs in the same
        // banner for the same reason: the percentage on the page is not about the library,
        // it is about the part of the library that survived instrumentation (#238).
        if (recovery is { } r && r.Kept < r.Collected)
        {
            var reverted = r.Files.Where(f => f.Revert is not null).OrderByDescending(f => f.Lost).ToList();
            var worst = reverted.Count == 0 ? "" :
                " Reverted whole: " + string.Join(
                    ", ",
                    reverted.Take(5).Select(f => $"{Path.GetFileName(f.File)} ({f.Lost:N0})"))
                + (reverted.Count > 5 ? $", and {reverted.Count - 5} more." : ".");
            notes.Add($"{r.Lost:N0} of {r.Collected:N0} mutation candidates never made it into this report — the "
                + "engine dropped them to keep the target compiling. The score below is a statement about the "
                + $"{100.0 * r.Kept / r.Collected:F1}% that survived instrumentation, not about the whole target.{worst}");
        }

        // Like a reused verdict, an answer this run didn't observe (#549).
        if (firstTouch.Remembered is { } remembered)
        {
            notes.Add("The second unmutated pass wasn't run: this exact build of the tests (every file in their output "
                + $"directory) ran twice clean in each of its last {remembered.CleanStreak} passes, so the run history's answer "
                + "was taken, including which mutants only execute on first touch. A test that fails only sometimes on its "
                + "second run, or a file outside that directory that a test reads, is what would not be caught. The pass "
                + $"runs again within {RecheckMemory.RunEvery} runs; --recheck runs it now.");
        }

        if (firstTouch.Ran && !firstTouch.Unsupported && !firstTouch.Idempotent && !leakSpreads
            && firstTouch.Leak is { } leak)
        {
            notes.Add($"The test suite is not idempotent in-process: run a second time unmutated, its failures were all in "
                + $"{leak.Named()}, so state those tests share accumulates between runs. The {leak.Mutants:N0} of {leak.Covered:N0} covered mutants "
                + "those tests cover are the most at risk: a warm lane can fail the tests on its own, so their verdicts may "
                + "not reproduce. No other test failed that one second run, so the rest are less exposed, though a leak that "
                + "shows only in another order would not have been seen. "
                + $"--exclude-test-class {leak.Exclude} leaves them out.");
        }
        else if (firstTouch.Ran && !firstTouch.Unsupported && !firstTouch.Idempotent)
        {
            notes.Add("The test suite is not idempotent in-process: running it a second time unmutated "
                + "produces failures, so state accumulates between runs. Every warm lane drifts on its own, "
                + "mutants or not, and no verdict in this report is reproducible.");
        }

        if (marked > 0)
        {
            notes.Add($"{marked} mutant(s) that only execute on first touch "
                + "were left in warm lanes (rerouting them all exceeded the wall budget). Their verdicts depend "
                + "on what else ran in the same worker first, and each one is marked \"first touch\". Those that "
                + "survived are left out of the score and the survivors.");
        }

        // #297 drift watch. Not "these verdicts are wrong" — a run that COMPLETED did so inside a
        // budget that never moved, so it stands. It is "this run met the conditions that produced
        // #259's inflated scores, and the engine retired the workers rather than absorbing it".
        if (recycles.Drift > 0)
        {
            notes.Add($"{recycles.Drift} warm worker(s) were recycled mid-run because their reruns had drifted "
                + "— getting steadily slower against what the coverage pass measured — the same shape that inflated scores before the "
                + "rerun-drift fix. No budget was stretched to hide it, so verdicts already scored stand; but "
                + "reruns costing more than they should is worth knowing about, because the mutants behind them "
                + "are the ones a tight budget squeezes first.");
        }

        if (recycles.Burst > 0)
        {
            notes.Add($"{recycles.Burst} warm worker(s) hit {DriftDetector.BurstK} consecutive timeouts on DIFFERENT "
                + "mutants — a hang belongs to a mutant, so that pattern belongs to the worker. Each was recycled and "
                + "its lane continued in a fresh process.");
        }

        // Requeue-once is unconditional on a coop-timeout (#320), so this stands alone: a run can
        // requeue without ever recycling, and a squeezed budget is precisely the case where it
        // does. Worth saying even though the verdicts are the honest ones — a timeout that only
        // showed up under load says something about the machine the score was measured on.
        if (recycles.Requeued > 0)
        {
            notes.Add($"{recycles.Requeued} mutant(s) timed out and were re-scored once later in the run. A budget "
                + "spent under contention looks exactly like a hang, so each got a second, independent reading "
                + "against the same unmoved budget; any that timed out again kept its Killed.");
        }

        // #323/#334 — the field half of #302's CI guard, on the same number. The band this exists
        // for is the quiet one: a worker can pile up ten thousand failed binds while the drift
        // watch's 500 ms tolerance never clears, and before this nothing said a word. So the note
        // also states whether anything was recycled in the same run — accumulating quietly under
        // the tolerance and accumulating loudly enough to retire a worker are different stories,
        // and a reader who cannot tell them apart cannot tell how far along this run got. Which
        // means `recycles` here has to be the RUN's, every sweep included: the bind tally is
        // pool-wide, so scoring it against one sweep's recycles could report "nothing was
        // recycled" over a run that retired an audit worker.
        if (binds.Workers > 0)
        {
            var recycled = recycles.Drift + recycles.Burst;
            notes.Add($"{binds.Workers} warm worker(s) kept asking for an assembly and never getting it — "
                + $"worst: {binds.WorstName}, at least {binds.WorstCount:N0} times in one worker. A failed bind is never "
                + "cached as an answer, so every reflection touch re-fails and the runtime pins a fresh exception "
                + "per attempt; that is the shape that made reruns get slower and slower until the host started "
                + "fabricating timeout kills. Usually a VERSION SKEW — the name above is the version that "
                + "was asked for. "
                + (recycled > 0
                    ? $"{recycled} worker(s) were also recycled for drifting, so this run was already slow enough to notice."
                    : "No worker drifted far enough to be recycled in this run, so verdicts here are not on that account suspect."));
        }

        if (audit is { Clean: false } a)
        {
            notes.Add($"The isolation audit re-decided {a.Sampled} mutants in a second pass and "
                + $"{a.Divergences.Count} changed verdict on execution order alone. Causes seen in the wild: state "
                + "that outlives one mutant, genuinely concurrent code, or a randomized test input. Treat those "
                + "verdicts as unknown.");
        }

        return notes;
    }
}
