namespace Cli.Tests.Scenarios;

/// <summary>The second unmutated pass can land while the warm sweep runs. What it finds is applied to the mutants not
/// read yet, the one being read, and the ones already read.</summary>
public class LateSecondPassTests
{
    private static readonly IReadOnlySet<int> None = new HashSet<int>();

    [Test]
    public async Task Mutants_it_sends_to_a_cold_run_go_there_once_whether_read_being_read_or_not_yet()
    {
        var s = new SweepScenario();
        var read = s.Mutant("Read");
        var reading = s.Mutant("Reading");
        var waiting = s.Mutant("Waiting");
        var plain = s.Mutant("Plain");
        s.Test("Checks").Covers(read, reading, waiting, plain);

        void Lands() => s.Sweep.NotifyRecheck(
            [read.Mutant, reading.Mutant, waiting.Mutant],
            None,
            failedIdempotence: false);

        s.Suite.AfterRun(run => run.Is(reading), () =>
        {
            Lands();
            Lands();
        });

        await s.Reads("""
            worker 1: Read → Checks passed
            worker 1: Reading → Checks passed
            worker 1: Plain → Checks passed
            Read: left to a cold run
            Reading: left to a cold run
            Waiting: left to a cold run
            Plain: survived (warm lane)
            """);
    }

    [Test]
    public async Task Once_the_sweep_stops_listening_it_changes_nothing()
    {
        var s = new SweepScenario();
        var read = s.Mutant("Read");
        s.Test("Checks").Covers(read);
        s.Suite.AfterRun(run => run.Is(read), () =>
        {
            s.Sweep.CloseRecheckNotifications();
            s.Sweep.NotifyRecheck([read.Mutant], None, failedIdempotence: false);
        });

        await s.Reads("""
            worker 1: Read → Checks passed
            Read: survived (warm lane)
            """);
    }

    [Test]
    public async Task A_first_touch_mutant_it_leaves_warm_gets_its_files_read_even_if_it_had_survived()
    {
        var s = new SweepScenario();
        var table = s.Mutant("Table");
        var other = s.Mutant("Other");
        s.Test("Fills_table").Covers(table);
        s.Test("Reads_table").Covers(other).Fails(when: run => run.Is(table));
        await s.Reads("""
            worker 1: Table → Fills_table passed
            worker 1: Other → Reads_table passed
            Table: survived (warm lane)
            Other: survived (warm lane)
            """);

        s.Sweep.SetFirstTouchLeftWarm(new HashSet<int> { table.Id });
        await s.Sweep.ReadLateFirstTouchAsync([table.Mutant], workers: 1);

        await s.Says("""
            worker 1: Table → Fills_table passed
            worker 1: Other → Reads_table passed
            worker 2: Table → Fills_table passed, Reads_table failed
            worker 2: no mutant → Reads_table passed
            worker 3: no mutant → Fills_table passed, Reads_table passed
            Table: killed by Reads_table (fresh worker, a first-touch survivor left warm read a second time with its file's tests)
            Other: survived (warm lane)
            """);
    }

    [Test]
    public async Task When_the_suite_fails_it_a_survivor_is_read_with_all_its_tests()
    {
        var s = new SweepScenario();
        var read = s.Mutant("Read");
        var waiting = s.Mutant("Waiting");
        read.OnlyNewTests = waiting.OnlyNewTests = ["New"];
        s.Test("Old", ms: 1).Covers(read, waiting);
        s.Test("New").Covers(read, waiting);
        s.Suite.AfterRun(run => run.Is(read), () => s.Sweep.NotifyRecheck([], None, failedIdempotence: true));
        await s.Reads("""
            worker 1: Read → New passed
            worker 1: Waiting → Old passed, New passed
            Read: survived (warm lane)
            Waiting: survived (warm lane)
            """);
        await Assert.That(s.Sweep.DecidedNarrowed()).IsEquivalentTo(new[] { read.Id });

        await s.Sweep.RerunWidenedAsync([read.Mutant], workers: 1);

        await s.Says("""
            worker 1: Read → New passed
            worker 1: Waiting → Old passed, New passed
            worker 2: Read → Old passed, New passed
            Read: survived (warm lane)
            Waiting: survived (warm lane)
            """);
        await Assert.That(s.Sweep.DecidedNarrowed()).IsEmpty();
    }

    [Test]
    public async Task A_mutant_only_it_can_route_waits_for_it()
    {
        var s = new SweepScenario();
        var plain = s.Mutant("Plain");
        var waiting = s.Mutant("Waiting");
        waiting.WaitsForSecondPass = true;
        s.Test("Checks").Covers(plain, waiting);
        var secondPass = new TaskCompletionSource();

        var sweep = s.Sweep.RunAsync(1, recheckPending: secondPass.Task);
        await s.Says("""
            worker 1: Plain → Checks passed
            Plain: survived (warm lane)
            Waiting: unscored
            """);
        await Assert.That(sweep.IsCompleted).IsFalse();

        secondPass.SetResult();
        await sweep;
        await s.Says("""
            worker 1: Plain → Checks passed
            worker 1: Waiting → Checks passed
            Plain: survived (warm lane)
            Waiting: survived (warm lane)
            """);
    }

    [Test]
    public async Task A_mutant_that_waits_for_it_is_read_though_every_lane_ended_first()
    {
        var s = new SweepScenario();
        s.Suite.WorkersThatStart = 1;
        var stuck = s.Mutant("Stuck");
        var waiting = s.Mutant("Waiting");
        waiting.WaitsForSecondPass = true;
        s.Test("Waits").Covers(stuck, waiting).Hangs(when: run => run.Is(stuck));
        var secondPass = new TaskCompletionSource();

        var sweep = s.Sweep.RunAsync(1, recheckPending: secondPass.Task);
        s.Suite.WorkersThatStart = 2;
        secondPass.SetResult();
        await sweep;

        await s.Says("""
            worker 1: Stuck → Waits hung
            no worker started
            worker 2: Waiting → Waits passed
            Stuck: killed, hard-killed past its budget (warm lane)
            Waiting: survived (warm lane)
            """);
    }

    [Test]
    public async Task A_first_touch_mutant_whose_verdict_was_reused_gets_its_files_read_too()
    {
        var s = new SweepScenario();
        var table = s.Mutant("Table");
        var other = s.Mutant("Other");
        table.Reused = true;
        s.Test("Fills_table").Covers(table);
        s.Test("Unrelated").Covers(other);
        await s.Sweep.RunAsync(1);

        s.Sweep.SetFirstTouchLeftWarm(new HashSet<int> { table.Id });
        await s.Sweep.ReadLateFirstTouchAsync([table.Mutant], workers: 2);

        await s.Says("""
            worker 1: Other → Unrelated passed
            worker 2: Table → Unrelated passed without running the mutant's code
            Table: survived (fresh worker, a first-touch survivor left warm read a second time with its file's tests)
            Other: survived (warm lane)
            """);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_survivor_it_leaves_nothing_to_read_again_in_is_unscored(bool stopped)
    {
        var s = new SweepScenario();
        s.Suite.WorkersThatStart = 1;
        var guard = s.Mutant("Guard");
        guard.OnlyNewTests = ["New"];
        s.Test("Old", ms: 1).Covers(guard);
        s.Test("New").Covers(guard);
        await s.Sweep.RunAsync(1);
        if (stopped)
        {
            s.Stop();
        }

        await s.Sweep.RerunWidenedAsync([guard.Mutant], workers: 1);

        await Assert.That(s.StatusOf(guard)).IsEqualTo(MutantStatus.Pending);
    }

    [Test]
    public async Task A_cold_run_it_and_the_warm_read_both_asked_for_is_counted_once()
    {
        var s = new SweepScenario();
        var before = s.Mutant("Before");
        var global = s.Mutant("Global");
        var unreached = s.Mutant("Unreached");
        global.WarmFirst = true;
        s.Test("Checks").Covers(before, global, unreached).MissesTheMutant(when: run => run.Is(unreached));
        await s.Sweep.RunAsync(1);
        await Assert.That((s.Sweep.Runs.ColdConfirmations, s.Sweep.Reads.ToCold)).IsEqualTo((1, 1));

        s.Sweep.UncountSentToCold(unreached.Id);

        await Assert.That((s.Sweep.Runs.ColdConfirmations, s.Sweep.Reads.ToCold)).IsEqualTo((1, 0));
    }
}
