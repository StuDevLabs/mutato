using Mutato.Cli.Records;
using Mutato.Cli.Sweep;

namespace Cli.Tests;

/// <summary>What the report says of the kills an off-flow hit had read twice.</summary>
public class OffFlowNoteTests
{
    [Test]
    public async Task The_note_says_how_the_second_reads_ended()
    {
        var runs = new WarmRunStats
        {
            OffFlowRechecks = 12,
            OffFlowSameKiller = 6,
            OffFlowOtherKiller = 3,
            OffFlowNoKiller = 2,
            OffFlowPassed = 1,
        };

        await Assert.That(RunReport.OffFlowNote(40, runs)).Contains("40 mutant(s)")
            .And.Contains("12 kill(s)")
            .And.Contains("6 killed again by the same test, 3 by another, 2 timed out or named no test, 1 passed.");
        await Assert.That(RunReport.OffFlowNote(40, runs.Plus(runs))).Contains("24 kill(s)")
            .And.Contains("12 killed again by the same test, 6 by another, 4 timed out or named no test, 2 passed.");
    }

    [Test]
    public async Task A_run_that_read_none_twice_says_nothing_of_second_reads() =>
        await Assert.That(RunReport.OffFlowNote(3, default)).DoesNotContain("again");
}
