using System.Text.Json.Nodes;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The Stryker-schema JSON carries the run's own thresholds, so a viewer colours the score the way
/// the run summary did. fennecs (high 90, break 80) came out of mutato's JSON as 80 / 60.
/// </summary>
public class ReportThresholdsTests
{
    static (int High, int Low) Thresholds(string json)
    {
        var t = JsonNode.Parse(json)!["thresholds"]!;
        return (t["high"]!.GetValue<int>(), t["low"]!.GetValue<int>());
    }

    [Test]
    public async Task The_configured_high_and_break_are_the_reports_high_and_low()
    {
        await Assert.That(Thresholds(ReportSchema.BuildReport(RunOutcome.Empty, high: 90, low: 80))).IsEqualTo(
            (90, 80));
    }

    [Test]
    public async Task Unset_thresholds_keep_the_schema_defaults_and_low_never_exceeds_high()
    {
        await Assert.That(Thresholds(ReportSchema.BuildReport(RunOutcome.Empty))).IsEqualTo((80, 60));
        await Assert.That(Thresholds(ReportSchema.BuildReport(RunOutcome.Empty, high: 50))).IsEqualTo((50, 50));
    }

    [Test]
    public async Task A_break_above_the_default_high_raises_high_rather_than_being_clamped()
    {
        // Only --threshold-break 90: 85% is below break (exit 2), so it must not read green.
        await Assert.That(Thresholds(ReportSchema.BuildReport(RunOutcome.Empty, low: 90))).IsEqualTo((90, 90));
    }

    [Test]
    public async Task A_break_alone_is_the_only_grade()
    {
        // Only --threshold-break 50: 70% clears the one bar the run was given, so it reads green, as the run summary
        // has it, rather than as a warning below a default high of 80.
        await Assert.That(Thresholds(ReportSchema.BuildReport(RunOutcome.Empty, low: 50))).IsEqualTo((50, 50));
    }

    [Test]
    public async Task A_break_above_high_raises_high_to_it()
    {
        // high 60 in the config, --threshold-break 80: 70% fails the run, so no viewer may read it green.
        await Assert.That(Thresholds(ReportSchema.BuildReport(RunOutcome.Empty, high: 60, low: 80))).IsEqualTo(
            (80, 80));
    }
}
