using Mutato.Cli;

namespace Cli.Tests;

/// <summary>The `QUIRK` line (SuiteQuirks → orchestrator): it round-trips, keeps a detail that
/// contains spaces whole, and anything malformed parses to null — never to a quirk the orchestrator
/// would act on.</summary>
public class QuirkNoticeTests
{
    [Test]
    public async Task Round_trips_with_a_detail_containing_spaces()
    {
        var notice = new QuirkNotice(SuiteQuirks.VerifyUniquePrefix, SuiteQuirks.Outcome.Unsupported,
            "Verify 13.0.0 has no public VerifierSettings.DisableRequireUniquePrefix()");

        var line = notice.Format();
        await Assert.That(line).StartsWith("QUIRK verify-unique-prefix unsupported Verify 13.0.0 ");
        await Assert.That(QuirkNotice.Parse(line)).IsEqualTo(notice);
    }

    [Test]
    public async Task Every_outcome_round_trips()
    {
        foreach (var outcome in Enum.GetValues<SuiteQuirks.Outcome>())
        {
            var notice = new QuirkNotice("q", outcome, "d");
            await Assert.That(QuirkNotice.Parse(notice.Format())).IsEqualTo(notice);
        }
    }

    [Test]
    public async Task Malformed_lines_are_not_quirks()
    {
        await Assert.That(QuirkNotice.Parse(null)).IsNull();
        await Assert.That(QuirkNotice.Parse("COVERED 1 2 0")).IsNull();
        await Assert.That(QuirkNotice.Parse("QUIRK verify-unique-prefix applied")).IsNull();     // no detail
        await Assert.That(QuirkNotice.Parse("QUIRK verify-unique-prefix sideways Verify 1")).IsNull();
        await Assert.That(QuirkNotice.Parse("QUIRK verify-unique-prefix 7 Verify 1")).IsNull();   // numeric, undefined
    }
}
