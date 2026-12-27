namespace Cli.Tests;

public class ReadingPathTests
{
    private static readonly ReadingPath Warm = new(SweepKind.Scoring);

    [Test]
    public async Task A_warm_verdict_names_the_read_that_decided_it()
    {
        await Assert.That(Warm.Describe()).IsEqualTo("warm lane");
        await Assert.That((Warm with { Reread = KillReread.WarmFirst }).Describe())
            .IsEqualTo("fresh worker, a warm-first kill read a second time");
        await Assert.That((Warm with { AlreadyFresh = KillReread.WarmFirst }).Describe())
            .IsEqualTo("fresh worker, a warm-first kill");
        await Assert.That((Warm with { AlreadyFresh = KillReread.OffFlow }).Describe())
            .IsEqualTo("fresh worker, a kill hit off its test's flow");
        await Assert.That((Warm with { AlreadyFresh = KillReread.Survivor }).Describe())
            .IsEqualTo("fresh worker, a kill of last run's survivor");
        await Assert.That((Warm with { Survivor = SurvivorRead.LastRunKill }).Describe())
            .IsEqualTo("fresh worker, a survivor of last run's kill read a second time");
        await Assert.That((Warm with { CarriedFrom = 12 }).Describe())
            .IsEqualTo("fresh worker, re-decided after a failure carried over from an earlier run of mutant #12");
        await Assert.That(new ReadingPath(SweepKind.AloneRescore).Describe()).StartsWith(
            "warm lane, re-scored alone after a timeout kill");
    }

    [Test]
    public async Task A_re_decision_outranks_the_read_it_followed()
    {
        // The clean replay re-decided a warm-first re-read: that is what decided the verdict.
        await Assert.That((Warm with { Reread = KillReread.WarmFirst, AfterFailedReplay = true }).Describe())
            .StartsWith("fresh worker, re-decided after its failing test failed again");
        await Assert.That((new ReadingPath(SweepKind.SharedFailureRecheck) with { CarriedFrom = 3 }).Describe())
            .StartsWith("fresh worker, re-decided after failing word for word");
        // A survivor's read after a carried failure's is the one that decided it, unless it was voided.
        var carried = Warm with { CarriedFrom = 3, Survivor = SurvivorRead.FirstTouch };
        await Assert.That(carried.Describe()).StartsWith("fresh worker, a first-touch survivor left warm");
        await Assert.That((carried with { FileReadVoided = true }).Describe())
            .StartsWith("fresh worker, re-decided after a failure carried over");
        // A voided file read leaves the warm pass standing, whichever read was planned.
        await Assert.That((Warm with { Survivor = SurvivorRead.FirstTouch, FileReadVoided = true }).Describe())
            .StartsWith("warm lane, a first-touch survivor left warm whose file read failed");
        // A trusted kill or a requeue only names a verdict no read decided.
        var trusted = Warm with { TrustedKill = true, Requeued = true };
        await Assert.That((trusted with { Survivor = SurvivorRead.Unreached }).Describe())
            .StartsWith("fresh worker, a survivor whose own code didn't run");
        await Assert.That(trusted.Describe())
            .IsEqualTo("warm lane, the kill the run history saw last run, by the same test");
    }
}
