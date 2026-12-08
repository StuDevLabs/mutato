namespace Engine.Tests;

/// <summary>
/// #297 — the warm phase's drift watch, end to end. #259 measured a reused worker getting
/// ~0.15s slower on every rerun while the per-mutant budget, sized from the coverage pass, had
/// no term for it: past the crossover the engine fabricated `Killed (cooperative timeout)` on
/// mutants doing nothing wrong, and Giraffe read 90.0% against an honest 67.5%. The root cause
/// is fixed (#298/PR #311); this is the map's criterion 4 — the thing that is loud if the class
/// ever comes back.
///
/// The deliberate design choice under test is that NO BUDGET MOVES. The engine does not absorb
/// a slowdown into a bigger allowance (which is what made the original bug invisible for
/// months) — it retires the worker and says so. So the two assertions that matter are that a
/// drifting worker is caught, and that catching it changes no verdict.
///
/// Both faults are injected through the worker's own <c>MUTATO_INJECT_*</c> knobs rather than a
/// fixture that genuinely leaks: a real leak cannot be written down deterministically, and the
/// detector's input is elapsed-vs-predicted either way.
///
/// <para>Each test works on its own copy of the fixture rather than under a fixture lock: locked,
/// this class and its RerunDrift neighbour formed a ~2 min serial chain that outlasted the rest
/// of the suite.</para>
/// </summary>
public class DriftWatchTests
{
    // Two Ops classes of the drift-bench fixture: 24 mutants (16 before the Return family,
    // #412), one lane, so nothing else competes for the clock.
    private const string TwoClasses = "RerunDrift.Ops00,RerunDrift.Ops01";
    // One class: 12 mutants — more than the drift detector's opening run plus its
    // 10-observation window, enough for a couple of timeout bursts, few enough that a suite of
    // deliberate 1.5s hangs still finishes in seconds.
    private const string OneClass = "RerunDrift.Ops00";

    private static ProcResult Run(
        string fx,
        string filter,
        IReadOnlyDictionary<string, string>? env,
        string report,
        string workers)
    {
        return Harness.MutateIn(fx, env,
            "--project", Path.Combine(fx, "RerunDrift", "RerunDrift.csproj"),
            "--test-project", Path.Combine(fx, "RerunDrift.Xunit.Tests", "RerunDrift.Xunit.Tests.csproj"),
            "--filter", filter,
            "--json", report,
            "--workers", workers,
            "--no-html",
            // Pins every mutant to the warm lane, which is what these tests count. The default
            // second pass can reroute first-touch mutants cold depending on load, and then the
            // squeeze arithmetic (every 4th warm run) no longer adds up (#452).
            "--no-recheck");
    }

    [Test]
    public async Task A_drifting_worker_is_recycled_and_no_verdict_moves()
    {
        var fx = Harness.CopyFixture("RerunDrift", "drift-recycle-fixture");
        var scratch = Harness.ScratchDir("drift-watch");
        var control = Path.Combine(scratch, "control.json");
        var drifting = Path.Combine(scratch, "drifting.json");

        // The control, and the no-regression half of this test: a healthy worker on a healthy
        // suite must never trip the watch. A guard that fires on ordinary runs is worse than no
        // guard, because it teaches everyone to ignore it.
        var clean = Run(fx, OneClass, env: null, control, workers: "1");
        await Assert.That(clean.TimedOut).IsFalse().Because("mutato timed out:\n" + clean.Merged);
        await Assert.That(File.Exists(control)).IsTrue().Because($"no report (exit {clean.ExitCode}):\n{clean.Merged}");
        await Assert.That(clean.StdOut).DoesNotContain("drift watch recycled");

        // Now the #259 signature, injected: each successive RUN in the worker costs 120ms more
        // than the last, against covering tests the coverage pass measured in single-digit ms —
        // a MONOTONIC rise, which is what the trend test (#333) fires on and what separates this
        // fault from the flat multiplier of contention.
        //
        // The worker's opening run is excused, so the window holds runs 2–11: at a ~500ms band
        // those score 0.48 … 2.64, first-half median 0.96 against second-half 2.16, a rise of
        // 1.20 > 1. The recycle therefore lands on run 11 (it was run 10 under the level test),
        // and the one mutant after it cannot fill a second window. Exactly one recycle, and it
        // is that arithmetic rather than the wall clock that makes this deterministic. (Two
        // classes, 24 mutants since #412, would let the fresh worker fill a second window.)
        var r = Run(fx, OneClass, new Dictionary<string, string> { ["MUTATO_INJECT_DRIFT_MS"] = "120" },
            drifting, workers: "1");
        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(File.Exists(drifting)).IsTrue().Because($"no report (exit {r.ExitCode}):\n{r.Merged}");

        // 1. It fires, on the right cause, exactly once.
        await Assert.That(r.StdOut).Contains("drift watch recycled 1 warm worker(s)");
        await Assert.That(r.StdOut).Contains("(1 on sustained rerun drift, 0 on a burst");
        // 2. It is loud at the moment it happens, not only in the tail.
        await Assert.That(r.Merged).Contains("worker recycled — its reruns had drifted, getting steadily slower");
        // 3. THE POINT: recycling changed nothing. Every verdict matches the control run's,
        //    because no budget was stretched and no completed run was thrown away. A fix that
        //    absorbed the drift into a bigger allowance would also pass (1) and (2).
        await Assert.That(Harness.ParseReport(drifting).Select(m => m.ToString()))
            .IsEquivalentTo(Harness.ParseReport(control).Select(m => m.ToString()));
    }

    [Test]
    public async Task A_squeezed_budget_is_re_scored_once_and_the_honest_verdict_stands()
    {
        // #320/#326: a budget sized on a quiet machine and spent on a busy one overruns, and a
        // coop-timeout is all the engine sees — identical to a hang on one reading. Requeue-once
        // is what tells them apart, and it fires on EVERY coop-timeout now, with no burst
        // precondition: a squeeze scattered one-per-lane across a big sweep can never reach the
        // burst rule's three-in-a-row, and it is the only remedy that reaches contention mutato
        // did not create (a shared CI runner, where no internal gate can help).
        var fx = Harness.CopyFixture("RerunDrift", "drift-squeeze-fixture");
        var scratch = Harness.ScratchDir("drift-squeeze");
        var control = Path.Combine(scratch, "control.json");
        var squeezed = Path.Combine(scratch, "squeezed.json");

        var clean = Run(fx, TwoClasses, env: null, control, workers: "1");
        await Assert.That(clean.TimedOut).IsFalse().Because("mutato timed out:\n" + clean.Merged);
        await Assert.That(File.Exists(control)).IsTrue().Because($"no report (exit {clean.ExitCode}):\n{clean.Merged}");
        await Assert.That(clean.StdOut).DoesNotContain("re-scored once");

        // Every 4th run this worker is given times out on its first attempt: 24 mutants in one
        // lane, so runs 1/5/9/13/17/21 are squeezed and the three completed runs between each
        // pair clear the burst — 6 requeues, and the burst rule never sees three in a row. One lane,
        // so the requeue and the rerun are the same process, which is deliberate: recycling is
        // NOT the remedy here, and a test that passed only because the worker was replaced would
        // be testing the wrong thing. The clean replay (#568) is off: its runs would take turns in the
        // every-4th count, and a squeezed replay moves its mutant to a fresh worker.
        var r = Run(fx, TwoClasses,
            new Dictionary<string, string> { ["MUTATO_INJECT_SQUEEZE"] = "4", ["MUTATO_CLEAN_REPLAY"] = "0" },
            squeezed, workers: "1");
        await Assert
            .That(r.TimedOut)
            .IsFalse()
            .Because("mutato never finished — requeue-once is not capping:\n" + r.Merged);
        await Assert.That(File.Exists(squeezed)).IsTrue().Because($"no report (exit {r.ExitCode}):\n{r.Merged}");

        // 1. THE POINT: every verdict is the un-injected one. On main a squeezed mutant is scored
        //    `Killed (cooperative timeout)` and stays that way — this is what fabricated kills
        //    look like from the outside, and the control is what they should have read.
        await Assert.That(Harness.ParseReport(squeezed).Select(m => m.ToString()))
            .IsEquivalentTo(Harness.ParseReport(control).Select(m => m.ToString()));
        // 2. ONCE, not repeatedly — a second requeue of the same mutant is what would let a
        //    genuine hang loop forever. The count is the arithmetic above, not the wall clock.
        await Assert.That(r.StdOut).Contains("6 timed-out mutant(s) re-scored once");
        // 3. Loud at the moment it happens, and not laundered into a recycle: a squeeze belongs
        //    to the MACHINE, and retiring a worker spends more of what is already short.
        await Assert.That(r.Merged).Contains("re-scored once later in the sweep");
        await Assert.That(r.StdOut).DoesNotContain("drift watch recycled");
    }

    [Test]
    public async Task A_burst_of_timeouts_requeues_once_and_the_kills_stand()
    {
        // The ceiling-clamped blind spot: where the budget sits near the healthy cost, returning
        // drift shows up only as cooperative timeouts, which the score window never sees. Here
        // EVERY run times out, so the burst rule fires — and the mutants it requeues are
        // genuinely hanging, which is the case that must not loop. Each gets exactly one
        // confirmation rerun in a fresh process, times out again, and keeps its Killed.
        var fx = Harness.CopyFixture("RerunDrift", "drift-timeouts-fixture");
        var report = Path.Combine(Harness.ScratchDir("drift-burst"), "report.json");

        var r = Run(fx, OneClass, new Dictionary<string, string> { ["MUTATO_INJECT_HANG"] = "1" },
            report, workers: "2");

        // Termination IS the requeue-once assertion: without the cap, every requeued mutant
        // would time out, feed the next burst, and be requeued again forever.
        await Assert
            .That(r.TimedOut)
            .IsFalse()
            .Because("mutato never finished — requeue-once is not capping:\n" + r.Merged);
        await Assert.That(File.Exists(report)).IsTrue().Because($"no report (exit {r.ExitCode}):\n{r.Merged}");

        await Assert.That(r.StdOut).Contains("drift watch recycled");
        await Assert.That(r.StdOut).Contains("on a burst of timeouts across distinct mutants");
        await Assert.That(r.Merged).Contains("3 consecutive mutants timed out in it");

        var rows = Harness.ParseReport(report);
        await Assert.That(rows).IsNotEmpty();
        // The second, independent reading agreed: a mutant that hangs is Killed, and the requeue
        // never launders it into a survivor.
        await Assert.That(rows.Select(m => m.Status).Distinct()).IsEquivalentTo(new[] { "Killed" })
            .Because(Harness.RenderRows(rows) + r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(0); // no survivors -> the CI gate is clean
    }
}
