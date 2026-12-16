namespace Engine.Tests;

/// <summary>
/// Code only an xUnit class or collection fixture runs, while xUnit builds it with no test case running, belongs to the
/// tests that share the fixture: every run of them builds it again. Its mutants are read warm on those tests like any
/// other, and a kill there stands. Credited to no test, each would take a cold one-shot of the whole suite.
/// </summary>
[NotInParallel("fixture:SharedFixtures")]
public class SharedFixturesTests
{
    [Test]
    public async Task Code_a_shared_fixture_runs_is_read_warm_on_the_tests_sharing_it()
    {
        Harness.CleanFixture("SharedFixtures");
        var fx = Harness.Fixture("SharedFixtures");
        var report = Path.Combine(Harness.ScratchDir("shared-fixtures"), "report.json");

        var r = Harness.Mutate("SharedFixtures",
            "--project", Path.Combine(fx, "SharedFixtures", "SharedFixtures.csproj"),
            "--test-project", Path.Combine(fx, "SharedFixtures.Tests", "SharedFixtures.Tests.csproj"),
            "--json", report,
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert
            .That(File.Exists(report))
            .IsTrue()
            .Because("no JSON report (exit " + r.ExitCode + "):\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green");
        await Assert.That(r.StdOut).DoesNotContain("covered outside any test context").Because(r.Merged);

        var rows = Harness.ParseReport(report);

        string StatusOf(string replacement) => rows.Single(m => m.Replacement == replacement).Status;

        // Class fixture: the pinned name dies, the unread flag survives.
        await Assert.That(StatusOf("\"\"")).IsEqualTo("Killed").Because(Harness.RenderRows(rows));
        await Assert.That(StatusOf("false")).IsEqualTo("Survived").Because(Harness.RenderRows(rows));
        // Collection fixture: pinned by a class other than the first to run in the collection.
        await Assert.That(StatusOf("items / 2")).IsEqualTo("Killed").Because(Harness.RenderRows(rows));

        // Every mutant, killed or not, decided by its warm run alone: no cold one-shot, no fresh worker's second read.
        var reasons = Harness.ReportMutantNodes(report).Select(m => m["statusReason"]!.GetValue<string>()).ToList();
        await Assert.That(reasons.All(reason => reason.StartsWith("warm lane", StringComparison.Ordinal))).IsTrue()
            .Because(string.Join("\n", reasons));
    }
}
