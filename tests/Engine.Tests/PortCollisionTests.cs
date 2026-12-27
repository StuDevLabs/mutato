namespace Engine.Tests;

/// <summary>
/// Test processes colliding on what a machine has one of (Collisions, TestSlot): the fixture's tests cover every
/// mutant, and listen on one fixed port and write one fixed name under the temp directory. The right answer is that
/// only the mutants the tests can see die, the one that leaves the port open among them.
/// </summary>
[NotInParallel("fixture:PortCollision")]
public class PortCollisionTests
{
    // The boundaries the tests never reach, at n = 5.
    private static readonly string[] Equivalent =
        ["n >= 100", "n >= 200", "n >= 300", "n >= 400", "n >= 500", "n >= 700"];

    private static (ProcResult Run, List<ReportMutant> Mutants, string Log) Mutate(string key, string tests,
        IReadOnlyDictionary<string, string>? env, params string[] extra)
    {
        Harness.CleanFixture("PortCollision");
        var fx = Harness.Fixture("PortCollision");
        var scratch = Harness.ScratchDir(key);
        var report = Path.Combine(scratch, "report.json");
        var log = Directory.CreateDirectory(Path.Combine(scratch, "processes")).FullName;
        var r = Harness.Mutate("PortCollision",
            new Dictionary<string, string>(env ?? new Dictionary<string, string>()) { ["PORT_COLLISION_LOG"] = log },
            [
                "--project", Path.Combine(fx, "PortCollision", "PortCollision.csproj"),
                "--test-project", Path.Combine(fx, tests, tests + ".csproj"),
                "--json", report,
                "--workers", "4",
                .. extra,
            ]);
        return (r, File.Exists(report) ? Harness.ParseReport(report) : [], log);
    }

    [Test]
    [Arguments("Xunit.Tests", "xunit")]
    [Arguments("Xunit.Tests", "mtp")] // reports a failure by exit code alone, and its cold kills come from a bare exec
    [Arguments("MSTest.Tests", "mstest")]
    public async Task Kills_caused_by_another_process_are_overturned_and_real_ones_stand(string tests, string host)
    {
        var (r, mutants, log) = Mutate("port-collision-" + host, tests, null, "--host", host);
        var all = string.Join("\n", mutants.Select(m => m.ToString())) + "\n" + r.Merged;

        await Assert.That(r.TimedOut).IsFalse().Because(all);
        await Assert.That(r.ExitCode).IsEqualTo(0).Because(all);

        await Assert.That(mutants.Count(m => Equivalent.Contains(m.Replacement))).IsEqualTo(Equivalent.Length)
            .Because(all);
        await Assert.That(mutants.Where(m => Equivalent.Contains(m.Replacement) && m.Status != "Survived")).IsEmpty()
            .Because(all);
        var reached = mutants.Where(m => m.Replacement.StartsWith("n <= ", StringComparison.Ordinal)).ToList();
        await Assert.That(reached.Count).IsEqualTo(Equivalent.Length).Because(all);
        await Assert.That(reached.Where(m => m.Status != "Killed")).IsEmpty().Because(all);

        // Only the port says so, and in the process that left it open.
        var source = File.ReadAllLines(Path.Combine(Harness.Fixture("PortCollision"), "PortCollision", "Shapes.cs"));
        var stop = Array.FindIndex(source, l => l.Contains("listener.Stop()", StringComparison.Ordinal)) + 1;
        var leaks = mutants.Where(m => m.Line == stop).ToList();
        await Assert.That(leaks).IsNotEmpty().Because(all);
        await Assert.That(leaks.Where(m => m.Status != "Killed")).IsEmpty().Because(all);

        var processes = Directory.GetFiles(log).Select(File.ReadAllLines).ToList();
        await Assert.That(processes.Count).IsGreaterThan(1).Because(all);
        await Assert.That(processes.All(p => int.Parse(p[0]) is >= 1 and < 100)).IsTrue().Because(all);
        await Assert.That(processes.Select(p => p[1]).Distinct().Count()).IsEqualTo(processes.Count)
            .Because("each process has a temp directory of its own\n" + all);
        await Assert.That(processes.Where(p => Directory.Exists(p[1]))).IsEmpty()
            .Because("each one's temp directory goes with it\n" + all);
    }

    // A taken port that crashes the worker names no test and leaves no message but the process's last words.
    [Test]
    public async Task A_worker_another_process_crashed_is_no_kill()
    {
        var (r, mutants, _) = Mutate("port-collision-crash", "Crash.Tests", null, "--host", "xunit");
        var all = string.Join("\n", mutants.Select(m => m.ToString())) + "\n" + r.Merged;

        await Assert.That(r.TimedOut).IsFalse().Because(all);
        await Assert.That(r.ExitCode).IsEqualTo(0).Because(all);
        await Assert.That(r.StdOut).Contains("collisions:").Because("the fixture has to collide\n" + all);
        await Assert.That(mutants.Count(m => Equivalent.Contains(m.Replacement))).IsEqualTo(Equivalent.Length)
            .Because(all);
        await Assert.That(mutants.Where(m => Equivalent.Contains(m.Replacement) && m.Status != "Survived")).IsEmpty()
            .Because(all);
        await Assert.That(mutants.Where(m => m.Replacement.StartsWith("n <= ", StringComparison.Ordinal)
            && m.Status != "Killed")).IsEmpty().Because(all);
    }

    // The control that proves the fixture bites. If nothing is falsely killed here, the test above has
    // stopped exercising a collision.
    [Test]
    public async Task Without_the_retries_and_the_recheck_a_collision_falsely_kills_an_equivalent_mutant()
    {
        var (r, mutants, _) = Mutate("port-collision-off", "Xunit.Tests",
            new Dictionary<string, string> { ["MUTATO_NO_QUIRKS"] = "1", ["MUTATO_SHARED_TEMP"] = "1" });
        var all = string.Join("\n", mutants.Select(m => m.ToString())) + "\n" + r.Merged;

        await Assert.That(r.TimedOut).IsFalse().Because(all);
        await Assert.That(r.StdOut).DoesNotContain("collisions:");
        await Assert.That(mutants.Count(m => Equivalent.Contains(m.Replacement) && m.Status == "Killed"))
            .IsGreaterThan(0)
            .Because(all);
    }
}
