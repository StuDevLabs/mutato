using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// ColdBudget.For sizes every cold-phase timeout off the measured SUITE WALL — the
/// one number that bounds every legitimate quiet stretch — never off summed per-test
/// time (#172: 12 × 1s parallel tests must budget off their ~1s wall, not 12s; Polly
/// shipped a 110s deadline + 120s hard kill on a 4s suite). The boundary cases here
/// are the fine-grained tier; ColdBudgetTests in Engine.Tests keeps one E2E run
/// pinning that the orchestrator actually FEEDS the wall into this function.
/// </summary>
public class ColdBudgetTests
{
    [Test]
    public async Task Fast_suite_sits_on_the_floor()
    {
        // A ~1s suite: 4×1s + 5s slack = 9s, below the 10s floor — the guard must
        // never fire on ordinary variance, so the floor wins. These are the exact
        // "10 s deadline / 15 s hard kill" numbers the #172 fixture pins end-to-end.
        var b = ColdBudget.For(1_000);
        await Assert.That(b.DeadlineMs).IsEqualTo(10_000);
        await Assert.That(b.HardKillMs).IsEqualTo(15_000);
    }

    [Test]
    public async Task A_hung_cold_run_on_a_small_suite_waits_out_the_wall_based_budget_not_a_fixed_twenty_seconds()
    {
        // Stateless (#566): a 1.2 s coverage pass, and one cold mutant that hangs every async test. It
        // waited out a 20 s floor, half the run. 4 × wall + 5 s is under 10 s, so the floor decides it.
        var b = ColdBudget.For(1_189);
        await Assert.That(b.DeadlineMs).IsEqualTo(10_000);
        await Assert.That(b.HardKillMs).IsEqualTo(15_000);

        // Past the floor the wall decides: a 3.7 s suite (Kevlar's TUnit runs, whose slowest green cold run
        // took 11 s) keeps the ~20 s it always had.
        await Assert.That(ColdBudget.For(3_740).DeadlineMs).IsEqualTo(19_960);
    }

    [Test]
    public async Task Midrange_suite_scales_off_the_wall()
    {
        // 10s wall: 4×10s + 5s slack = 45s — between floor and cap, so the headroom
        // formula is live (this is the case a floor/cap-only implementation would miss).
        var b = ColdBudget.For(10_000);
        await Assert.That(b.DeadlineMs).IsEqualTo(45_000);
        await Assert.That(b.HardKillMs).IsEqualTo(50_000);
    }

    [Test]
    public async Task Slow_suite_hits_the_cap_not_a_runaway_multiple()
    {
        // 30s wall: 4×30s + 5s = 125s uncapped — past the 110s cap, waiting longer is worse than
        // scoring a timeout. The hard kill trails the CAPPED deadline.
        var b = ColdBudget.For(30_000);
        await Assert.That(b.DeadlineMs).IsEqualTo(110_000);
        await Assert.That(b.HardKillMs).IsEqualTo(115_000);
    }

    [Test]
    public async Task A_suite_whose_clean_cold_run_nears_the_cap_gets_three_times_its_estimate()
    {
        // NodaTime (#566): a 163 s coverage pass. A fixed 110 s cap sat BELOW one clean cold run, so
        // 38 of its first 40 cold mutants were hard-killed and scored timeouts whether they survived or
        // not. The cap lifts to 3 × the 164.85 s estimate: the slowest green cold run in this box's
        // traces on suites estimated at 20 s or more took 2.27 × its estimate.
        var b = ColdBudget.For(163_350);
        await Assert.That(b.EstimatedRunMs).IsEqualTo(164_850);
        await Assert.That(b.DeadlineMs).IsEqualTo(494_550);
        await Assert.That(b.HardKillMs).IsEqualTo(499_550);

        // Still under 4 × wall + slack (658 s here): the lifted cap only bounds the big suites.
        await Assert.That(ColdBudget.For(60_000).DeadlineMs).IsEqualTo(184_500);
    }

    [Test]
    public async Task Stall_window_scales_between_its_floor_and_the_deadline()
    {
        // 2×wall, floored at 5s (GC pauses on a loaded box), capped at the deadline
        // (past it the deadline fires first anyway).
        await Assert.That(ColdBudget.For(1_000).StallMs).IsEqualTo(5_000); // floor
        await Assert.That(ColdBudget.For(10_000).StallMs).IsEqualTo(20_000); // 2× wall
        await Assert.That(ColdBudget.For(60_000).StallMs).IsEqualTo(120_000); // under a lifted cap
    }

    [Test]
    public async Task Unknown_wall_leaves_the_stall_guard_off_rather_than_guessing()
    {
        // No measurement -> no window: a guessed window shorter than the suite's own
        // quiet stretches would turn survivors into false kills.
        var b = ColdBudget.For(0);
        await Assert.That(b.StallMs).IsEqualTo(0);
        await Assert.That(b.DeadlineMs).IsEqualTo(10_000); // floor still applies

        var negative = ColdBudget.For(-500); // defensive: clamped to 0, same contract
        await Assert.That(negative.StallMs).IsEqualTo(0);
    }

    [Test]
    public async Task Estimated_run_charges_the_process_start_on_top_of_the_wall()
    {
        await Assert.That(ColdBudget.For(10_000).EstimatedRunMs).IsEqualTo(11_500);
    }

    [Test]
    public async Task A_cold_killed_by_line_is_found_among_the_test_chatter()
    {
        // A cold one-shot has no IPC peer, so it names its killer on stderr (#467); the
        // orchestrator has to find that line in whatever else the suite wrote there.
        var stderr = string.Join("\n",
            "some test logging",
            ColdVerdict.FormatKilledBy("Ns.T.Worlds(n: 2)", "Too many\tconcurrent\nWorlds"),
            "more chatter");
        await Assert.That(ColdVerdict.ParseKilledBy(stderr))
            .IsEqualTo(("Ns.T.Worlds(n: 2)", "Too many concurrent Worlds", null));
        await Assert.That(ColdVerdict.ParseKilledBy("no verdict line here")).IsNull();
    }

    [Test]
    public async Task A_killed_by_line_keeps_a_snapshot_file_named_past_the_detail_cap()
    {
        var detail = new string('x', WorkerProtocol.MaxDetailChars) + " /src/T.Run.received.txt";
        var parsed = ColdVerdict.ParseKilledBy(ColdVerdict.FormatKilledBy("T.Run", detail));

        await Assert.That(parsed!.Value.Detail).DoesNotContain(".received.");
        await Assert.That(parsed.Value.SnapshotFile).IsEqualTo("T.Run.received.txt");
    }
}
