namespace Engine.Tests;

/// <summary>
/// <c>--exclude-test-class</c> on a TUnit suite, end to end: a pattern matches a class by its type, not by the name
/// TUnit gives a class that takes constructor data (<c>SlowTests(SharedFixture)</c>); a type that holds no test has no
/// place in the cold runs' tree filter, where its name could clash with another's; and that filter names a nested
/// test class as TUnit does, <c>FastTests+SeedTests</c>, so the cold runs reach it.
///
/// Revert check: matching TUnit's type name with its data, keeping test-less types in the filter's classes, or naming a
/// nested class by its bare name each fails a row: SlowTests runs and the baseline is red, the run refuses the filter,
/// or Seed's cold mutant survives.
/// </summary>
public class TUnitClassSelectionTests
{
    [Test, NotInParallel("fixture:TUnitClassSelection")]
    // A class with constructor data, by its bare name.
    [Arguments("SlowTests", "bare")]
    // A wildcard over a class whose test-less nested type shares its name with one in a class the selection keeps.
    [Arguments("*Slow*", "wildcard")]
    public async Task Excluding_the_slow_class_leaves_it_out_and_the_cold_runs_reach_every_class_kept(
        string pattern,
        string key)
    {
        Harness.CleanFixture("TUnitClassSelection");
        var fx = Harness.Fixture("TUnitClassSelection");
        var report = Path.Combine(Harness.ScratchDir("tunit-class-selection-" + key), "report.json");
        var r = Harness.Mutate("TUnitClassSelection",
            "--project", Path.Combine(fx, "TUnitClassSelection/TUnitClassSelection.csproj"),
            "--test-project", Path.Combine(fx, "TUnitClassSelection.Tests/TUnitClassSelection.Tests.csproj"),
            "--json", report,
            "--workers", "2",
            "--exclude-test-class", pattern);

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green (2 tests)").Because(r.Merged);
        await Assert.That(r.Merged).DoesNotContain("matches no test class").Because(r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(0).Because(r.Merged);
        var statuses = Harness
            .ParseReport(report)
            .GroupBy(m => m.Replacement)
            .ToDictionary(g => g.Key, g => g.First().Status);
        await Assert.That(statuses["a - b"]).IsEqualTo("Killed").Because(r.Merged);
        // Cold: only FastTests+SeedTests reads Seed.
        await Assert.That(statuses["10 - 5"]).IsEqualTo("Killed").Because(r.Merged);
    }
}
