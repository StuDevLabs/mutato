namespace Engine.Tests;

/// <summary>
/// Two suites reach one target whose build writes a build-info file before every compile, so the target is never up to
/// date: the second suite's build compiles it again, and the first suite's copy is another build of it. The compile
/// instrumented the same sources into the same catalog, so the first suite is given the second's build and the run
/// scores both, each killing the mutants only its own tests reach.
///
/// Revert check: without ShareLatestBuilds every run refuses with "loads another build of Lib.dll", rerun or not.
/// </summary>
[NotInParallel("fixture:RegeneratedTarget")]
public class RegeneratedTargetTests
{
    private static readonly string Fx = Harness.Fixture("RegeneratedTarget");
    private static readonly string Lib = Path.Combine(Fx, "Lib", "Lib.csproj");
    private static readonly string Unit = Path.Combine(Fx, "Lib.Tests", "Lib.Tests.csproj");
    private static readonly string Integration = Path.Combine(
        Fx,
        "Lib.Integration.Tests",
        "Lib.Integration.Tests.csproj");

    [Test]
    public async Task Suites_load_the_latest_build_of_a_target_each_build_compiles_again()
    {
        Harness.CleanFixture("RegeneratedTarget");
        var scratch = Harness.ScratchDir("regenerated-target");

        // Twice: the second run's builds find the stamp current and still compile the target again.
        for (var run = 1; run <= 2; run++)
        {
            var report = Path.Combine(scratch, $"run{run}.json");
            var r = Harness.Mutate("RegeneratedTarget",
                "--project", Lib, "--test-project", Unit, "--test-project", Integration,
                "--json", report, "--workers", "2", "--no-history");

            await Assert.That(r.TimedOut).IsFalse().Because(r.Merged);
            await Assert.That(r.ExitCode).IsEqualTo(0).Because(r.Merged);
            await Assert.That(r.Merged).DoesNotContain("loads another build").Because(r.Merged);
            await Assert.That(r.StdOut)
                .Contains("Lib.Integration.Tests.csproj's build compiled Lib.dll again")
                .Because(r.Merged);

            var nodes = Harness.ReportMutantNodes(report);
            var rows = Harness.RenderRows(Harness.ParseReport(report));
            await Assert.That(nodes.Count).IsGreaterThan(0).Because(rows);
            await Assert.That(nodes.All(n => n["status"]!.GetValue<string>() == "Killed")).IsTrue().Because(rows);
            // Each suite killed what only its tests reach: the first suite ran on the instrumented build it was given.
            string[] killers = [.. nodes.Select(n => n["killedBy"]?[0]?.GetValue<string>() ?? "")];
            await Assert.That(killers.Any(k => k.StartsWith("Lib.Tests: "))).IsTrue().Because(rows);
            await Assert.That(killers.Any(k => k.StartsWith("Lib.Integration.Tests: "))).IsTrue().Because(rows);
        }
    }
}
