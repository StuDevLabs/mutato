using System.Text.Json.Nodes;

namespace Engine.Tests;

/// <summary>
/// xunit.v3 major skew. Mutato's own xunit.v3.core is pinned to the 3.x line; a host on that copy
/// loads a second xunit.v3.core for a 4.x suite and discovers none of its [Fact]s. So 4.x gets its own driver, loaded
/// beside the suite's own xUnit. The fixture is ColdCctor rebuilt on xunit.v3 4.x: auto-selection
/// must pick that driver and score it exactly as ColdCctor scores, and MTP must stay available.
/// </summary>
[NotInParallel("fixture:XunitV3Four")]
public class XunitV3FourTests
{
    private static readonly string XunitVersion =
        Harness.PackageVersion("XunitV3Four", "XunitV3Four.Tests", "xunit.v3.core.mtp-v2");

    [Test]
    public async Task Auto_selection_runs_a_4x_suite_in_process_and_scores_it()
    {
        var (r, report) = Run("xunit-v3-four");

        // The choice and the way out are announced.
        await Assert.That(r.StdOut).Contains($"host: xunit — xunit.v3 {XunitVersion} beside the tests");
        await Assert.That(r.StdOut).Contains("--host mtp runs it through MTP instead");
        // The suite actually RAN (a host on the wrong xUnit reads "ran NO tests").
        await Assert.That(r.StdOut).Contains("baseline green (2 tests)");
        await AssertScored(r, report);
    }

    [Test]
    public async Task Explicit_host_mtp_is_still_the_fallback_for_a_4x_suite()
    {
        var (r, report) = Run("xunit-v3-four-mtp", "--host", "mtp");

        await Assert.That(r.StdOut).DoesNotContain("host: xunit");
        await Assert.That(r.StdOut).Contains("baseline green (2 tests)");
        await AssertScored(r, report);
    }

    [Test]
    public async Task Staged_execution_preserves_ordered_fixture_classes_and_kills_with_fast_test_first()
    {
        Harness.CleanFixture("XunitV3Four");
        var fx = Harness.Fixture("XunitV3Four");
        var report = Path.Combine(Harness.ScratchDir("xunit-v3-four-staged"), "report.json");

        var r = Harness.Mutate("XunitV3Four",
            [
                "--project", Path.Combine(fx, "XunitV3Four", "XunitV3Four.csproj"),
                "--test-project", Path.Combine(fx, "XunitV3Four.Tests", "XunitV3Four.Tests.csproj"),
                "--filter", "XunitV3Four.Staged",
                "--exclude-test-class", "XunitV3Four.Tests.OtherTests",
                "--json", report,
                "--workers", "2",
                "--no-history",
            ]);

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(0).Because($"exit {r.ExitCode}:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains($"host: xunit — xunit.v3 {XunitVersion} beside the tests");

        var rows = Harness.ParseReport(report);
        // OrderedFixtureTests stays intact: the unchecked mutant survives rather than failing B_Check out of order.
        await Assert.That(rows).Contains(m => m.Replacement == "x - 1" && m.Status == "Survived").Because(r.StdOut);
        await Assert.That(rows).Contains(m => m.Replacement == "x / 2" && m.Status == "Killed").Because(r.StdOut);
        await Assert.That(rows).Contains(m => m.Replacement == "x / 3" && m.Status == "Killed").Because(r.StdOut);

        // Staged execution runs the 0ms test before the 250ms sibling, so Fast_kills scores the kill.
        var json = JsonNode.Parse(File.ReadAllText(report))!;
        var names = json["testFiles"]!.AsObject()
            .SelectMany(f => f.Value!["tests"]!.AsArray())
            .ToDictionary(t => t!["id"]!.GetValue<string>(), t => t!["name"]!.GetValue<string>());
        var fastMutant = json["files"]!.AsObject()
            .SelectMany(f => f.Value!["mutants"]!.AsArray())
            .Single(m => m!["replacement"]!.GetValue<string>() == "x / 3")!;
        var killers = fastMutant["killedBy"]!.AsArray().Select(id => names[id!.GetValue<string>()]).ToArray();
        await Assert.That(killers).IsEquivalentTo(["XunitV3Four.Tests.FastKillerTests.Fast_kills"]).Because(r.StdOut);
    }

    private static async Task AssertScored(ProcResult r, string report)
    {
        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert
            .That(r.ExitCode == 0)
            .IsTrue()
            .Because($"expected exit 0 (completed; survivors are not a failure), got {r.ExitCode}:\n" + r.Merged);

        var rows = Harness.ParseReport(report);
        // Same verdicts as ColdCctor: the --test-class scope holds on 4.x too, warm and cold.
        await Assert.That(rows).Contains(m => m.Replacement == "10 - 5" && m.Status == "Killed");
        await Assert.That(rows).Contains(m => m.Replacement == "2 - 3" && m.Status == "Survived");
    }

    private static (ProcResult Result, string Report) Run(string scratch, params string[] extra)
    {
        Harness.CleanFixture("XunitV3Four");
        var fx = Harness.Fixture("XunitV3Four");
        var report = Path.Combine(Harness.ScratchDir(scratch), "report.json");

        return (Harness.Mutate("XunitV3Four",
            [
                "--project", Path.Combine(fx, "XunitV3Four", "XunitV3Four.csproj"),
                "--test-project", Path.Combine(fx, "XunitV3Four.Tests", "XunitV3Four.Tests.csproj"),
                "--test-class", "XunitV3Four.Tests.ConfigTests",
                "--json", report,
                "--workers", "2",
                .. extra,
            ]), report);
    }
}
