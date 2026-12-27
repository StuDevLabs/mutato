namespace Cli.Tests;

/// <summary>Each mutant goes to the cold phase once, whoever asks and whoever is first.</summary>
public class ColdHandoverTests
{
    private readonly VerdictLedger ledger = new();
    private readonly SweepDoubts doubts = new();
    private readonly CapturingUi ui = new();
    private readonly CancellationTokenSource stop = new();
    private readonly Dictionary<ColdReason, int> counts = [];
    private readonly ColdHandover cold;

    private static readonly Mutant M = ExitCodeTests.M(1);

    public ColdHandoverTests() => cold = new ColdHandover(ledger, doubts, ui,
        (why, n) => counts[why] = counts.GetValueOrDefault(why) + n, stop.Token);

    private int Queued()
    {
        var n = 0;
        while (cold.Queue.TryRead(out _))
        {
            n++;
        }

        return n;
    }

    private void ReadWarm()
    {
        cold.TakeWarm(M.Id);
        ledger.Record(M.Id, MutantStatus.Survived);
        cold.FinishedWarm(M);
    }

    [Test]
    public async Task A_reroute_before_a_lane_takes_the_mutant_keeps_it_from_the_lanes()
    {
        cold.Reroute(M, readHere: true);

        await Assert.That(cold.TakeWarm(M.Id)).IsFalse();
        await Assert.That(Queued()).IsEqualTo(1);
    }

    [Test]
    public async Task A_reroute_while_a_lane_reads_it_waits_for_the_lane_and_withdraws_its_verdict()
    {
        await Assert.That(cold.TakeWarm(M.Id)).IsTrue();
        cold.Reroute(M, readHere: true);
        await Assert.That(Queued()).IsEqualTo(0);

        ledger.Record(M.Id, MutantStatus.Survived);
        doubts.Unread.TryAdd(M.Id, 0);
        cold.FinishedWarm(M);

        await Assert.That(Queued()).IsEqualTo(1);
        await Assert.That(ledger.StatusOf(M.Id)).IsEqualTo(MutantStatus.Pending);
        await Assert.That(doubts.Unread.ContainsKey(M.Id)).IsFalse();
    }

    [Test]
    public async Task A_reroute_after_its_warm_reading_withdraws_the_verdict_at_once()
    {
        ReadWarm();
        cold.Reroute(M, readHere: true);

        await Assert.That(Queued()).IsEqualTo(1);
        await Assert.That(ledger.StatusOf(M.Id)).IsEqualTo(MutantStatus.Pending);
    }

    [Test]
    public async Task One_the_sweep_does_not_read_goes_once_the_lanes_are_done()
    {
        cold.Reroute(M, readHere: false);
        await Assert.That(Queued()).IsEqualTo(0);

        cold.LanesDone();
        cold.Reroute(M, readHere: false);
        await Assert.That(Queued()).IsEqualTo(1);
    }

    [Test]
    public async Task Going_through_the_reroutes_again_sends_nothing_twice()
    {
        cold.Reroute(M, readHere: true);
        cold.LanesDone();
        cold.Reroute(M, readHere: true);

        await Assert.That(Queued()).IsEqualTo(1);
        await Assert.That(ui.ColdQueuedIds).HasCount(1);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task One_both_a_warm_reading_and_a_reroute_asked_for_goes_once_and_counts_as_the_reroutes(
        bool rerouteFirst)
    {
        cold.TakeWarm(M.Id);
        if (rerouteFirst)
        {
            cold.Reroute(M, readHere: true);
        }

        cold.Send(M, 5, ColdReason.Unreached);
        cold.FinishedWarm(M);
        cold.Reroute(M, readHere: true);
        cold.LanesDone();
        cold.Reroute(M, readHere: true);

        await Assert.That(Queued()).IsEqualTo(1);
        await Assert.That(counts.GetValueOrDefault(ColdReason.Unreached)).IsEqualTo(0);
        await Assert.That(cold.IsRerouted(M.Id)).IsTrue();
    }

    [Test]
    public async Task The_whole_suite_decides_what_a_warm_reading_left_in_doubt_but_not_a_warm_first_survivor()
    {
        var warmFirst = ExitCodeTests.M(2);
        cold.Send(M, 5, ColdReason.CleanReplay);
        cold.Send(warmFirst, 5, ColdReason.WarmFirst);

        await Assert.That(cold.WholeSuiteDecides(M.Id)).IsTrue();
        await Assert.That(cold.WholeSuiteDecides(warmFirst.Id)).IsFalse();
        await Assert.That(cold.DecidedByWholeSuite()).IsEquivalentTo([M.Id]);
    }

    [Test]
    public async Task A_stopped_run_sends_no_reroute_but_drops_what_was_in_doubt_about_it()
    {
        ReadWarm();
        doubts.Unread.TryAdd(M.Id, 0);
        await stop.CancelAsync();
        cold.LanesDone();
        cold.Reroute(M, readHere: true);

        await Assert.That(Queued()).IsEqualTo(0);
        await Assert.That(doubts.Unread.ContainsKey(M.Id)).IsFalse();
    }
}
