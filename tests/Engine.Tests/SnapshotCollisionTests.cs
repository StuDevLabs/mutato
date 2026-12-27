namespace Engine.Tests;

/// <summary>
/// Lanes colliding on an approval library's fixed <c>.received.</c> file (SnapshotFiles). The fixture's
/// one test covers every mutant and pauses between writing the file and reading it back, so any two
/// lanes that run it together fail it for each other. The right answer is that only the mutants the
/// approved text can see die.
/// </summary>
[NotInParallel("fixture:SnapshotCollision")]
public class SnapshotCollisionTests
{
    // The boundaries the test never reaches, at n = 5.
    private static readonly string[] Equivalent =
        ["n >= 100", "n >= 200", "n >= 300", "n >= 400", "n >= 500", "n >= 600", "n >= 700"];

    private static string TestsDir => Path.Combine(Harness.Fixture("SnapshotCollision"), "SnapshotCollision.Tests");

    private static string[] Leftovers() => Directory.GetFiles(TestsDir, "*.received.*");

    private static (ProcResult Run, List<ReportMutant> Mutants) Mutate(string key, IReadOnlyDictionary<string, string>? env,
        params string[] extra)
    {
        Harness.CleanFixture("SnapshotCollision");
        foreach (var leftover in Leftovers())
        {
            File.Delete(leftover);
        }

        var fx = Harness.Fixture("SnapshotCollision");
        var report = Path.Combine(Harness.ScratchDir(key), "report.json");
        var r = Harness.Mutate("SnapshotCollision", env,
            [
                "--project", Path.Combine(fx, "SnapshotCollision", "SnapshotCollision.csproj"),
                "--test-project", Path.Combine(TestsDir, "SnapshotCollision.Tests.csproj"),
                "--json", report,
                "--workers", "4",
                .. extra,
            ]);
        return (r, File.Exists(report) ? Harness.ParseReport(report) : []);
    }

    [Test]
    [Arguments("xunit")] // cold kills name their test on stderr
    [Arguments("mtp")] // cold kills come from a bare exec, known only by what the runner printed
    public async Task Kills_caused_by_another_lane_are_overturned_and_real_ones_stand(string host)
    {
        var (r, mutants) = Mutate("snapshot-collision-" + host, null, "--host", host);
        var all = string.Join("\n", mutants.Select(m => m.ToString())) + "\n" + r.Merged;

        await Assert.That(r.TimedOut).IsFalse().Because(all);
        await Assert.That(r.ExitCode).IsEqualTo(0).Because(all);
        await Assert.That(r.StdOut).Contains("re-deciding them after the sweep").Because(all);

        var falselyKilled = mutants.Where(m => Equivalent.Contains(m.Replacement) && m.Status != "Survived").ToList();
        await Assert.That(falselyKilled).IsEmpty().Because(all);

        // Every boundary the test reaches is a real kill, warm (n <= 100 to 600) and cold (n <= 700, built during
        // discovery). A collision can pass one as well as fail it, by reading back another lane's approved text, so
        // each survivor a snapshot test covers runs it again alone.
        var reached = mutants.Where(m => m.Replacement.StartsWith("n <= ", StringComparison.Ordinal)).ToList();
        await Assert.That(reached.Count).IsEqualTo(7).Because(all);
        await Assert.That(reached.Where(m => m.Status != "Killed")).IsEmpty().Because(all);
        await Assert.That(Leftovers()).IsEmpty().Because("a run removes the snapshot files it left\n" + all);
    }

    // The control that proves the fixture bites. If nothing is falsely killed here, the test above has
    // stopped exercising a collision.
    [Test]
    public async Task Without_the_recheck_a_collision_falsely_kills_an_equivalent_mutant()
    {
        var (r, mutants) = Mutate("snapshot-collision-off",
            new Dictionary<string, string> { ["MUTATO_NO_QUIRKS"] = "1" });
        var all = string.Join("\n", mutants.Select(m => m.ToString())) + "\n" + r.Merged;

        await Assert.That(r.TimedOut).IsFalse().Because(all);
        await Assert.That(r.StdOut).DoesNotContain("snapshots :").And.DoesNotContain("collisions:");
        await Assert.That(mutants.Count(m => Equivalent.Contains(m.Replacement) && m.Status == "Killed"))
            .IsGreaterThan(0)
            .Because(all);

        foreach (var leftover in Leftovers())
        {
            File.Delete(leftover);
        }
    }
}
