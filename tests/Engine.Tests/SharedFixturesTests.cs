using System.Text.Json.Nodes;

namespace Engine.Tests;

/// <summary>
/// Code only an xUnit class or collection fixture runs, while xUnit builds it with no test case running, belongs to the
/// tests that share the fixture: every run of them builds it again. Its mutants are read warm on those tests like any
/// other, and a kill there stands. Credited to no test, each would take a cold one-shot of the whole suite. Code the
/// fixture reaches through a build kept for the process is still the first-touch scan's to find.
/// </summary>
[NotInParallel("fixture:SharedFixtures")]
public class SharedFixturesTests
{
    private sealed record Mutant(string File, string Replacement, string Status, string Reason);

    [Test]
    [Arguments("SharedFixtures.Tests")]
    [Arguments("SharedFixtures.Xunit3.Tests")]
    public async Task Code_a_shared_fixture_runs_is_read_warm_on_the_tests_sharing_it(string testProject)
    {
        var xunitVersion = Harness.PackageVersion("SharedFixtures", testProject, "xunit.v3.core.mtp-v2");
        Harness.CleanFixture("SharedFixtures");
        var fx = Harness.Fixture("SharedFixtures");
        var report = Path.Combine(Harness.ScratchDir("shared-fixtures-" + xunitVersion), "report.json");

        var r = Harness.Mutate("SharedFixtures",
            "--project", Path.Combine(fx, "SharedFixtures", "SharedFixtures.csproj"),
            "--test-project", Path.Combine(fx, testProject, testProject + ".csproj"),
            "--json", report,
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert
            .That(File.Exists(report))
            .IsTrue()
            .Because("no JSON report (exit " + r.ExitCode + "):\n" + r.Merged);
        await Assert
            .That(r.StdOut)
            .Contains($"host: xunit — xunit.v3 {xunitVersion} beside the tests")
            .Because(r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green");
        await Assert.That(r.StdOut).DoesNotContain("covered outside any test context").Because(r.Merged);

        var mutants = Mutants(report);
        var all = string.Join("\n", mutants);

        Mutant Of(string file, string replacement) => mutants.Single(
            m => m.File == file && m.Replacement == replacement);

        // Class fixture: the pinned name dies, the unread flag survives. Collection fixture: pinned by a class other
        // than the first to run in the collection.
        await Assert.That(Of("Schema.cs", "\"\"").Status).IsEqualTo("Killed").Because(all);
        await Assert.That(Of("Schema.cs", "false").Status).IsEqualTo("Survived").Because(all);
        await Assert.That(Of("Schema.cs", "items / 2").Status).IsEqualTo("Killed").Because(all);

        // Every mutant of a fixture built again for each run is decided by its warm run alone: no cold one-shot, no
        // fresh worker's second read. A survivor reached both while the fixture was built and in a test of its own
        // counts as reached in every test sharing the fixture, or it would be read again as unreached.
        var rebuilt = mutants.Where(m => m.File == "Schema.cs").ToList();
        await Assert.That(rebuilt.All(m => m.Reason.StartsWith("warm lane", StringComparison.Ordinal))).IsTrue()
            .Because(all);
        // Each warm kill's failing test ran again in the same worker with no mutant active and passed, which it can only
        // do if xUnit built the fixture again for that run.
        var warmKills = mutants.Count(
            m => m.Status == "Killed" && m.Reason.StartsWith("warm lane", StringComparison.Ordinal));
        await Assert
            .That(r.StdOut)
            .Contains($"{warmKills} kill(s) replayed their failing test with no mutant active in the same worker")
            .Because(r.Merged);

        // A fixture over a build kept for the process: the second unmutated pass doesn't run it again, so the pinned
        // mutant goes to a fresh process, where it is active before the first build.
        var cached = Of("CachedSchema.cs", "\"\"");
        await Assert.That(cached.Status).IsEqualTo("Killed").Because(all);
        await Assert.That(cached.Reason).StartsWith("cold one-shot (first-touch only)").Because(all);
    }

    private static List<Mutant> Mutants(string report) =>
        JsonNode.Parse(File.ReadAllText(report))!["files"]!.AsObject()
            .SelectMany(f => f.Value!["mutants"]!.AsArray().Select(m => new Mutant(
                Path.GetFileName(f.Key),
                m!["replacement"]!.GetValue<string>(),
                m["status"]!.GetValue<string>(),
                m["statusReason"]!.GetValue<string>())))
            .ToList();
}
