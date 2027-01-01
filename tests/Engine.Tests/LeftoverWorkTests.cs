namespace Engine.Tests;

/// <summary>
/// A loop one test leaves running reaches the targets during the next test, still on the first test's execution
/// context. Its hits are the first test's, and must not stand in for the next test's own: that test checks the code,
/// and a mutant it isn't credited with is never run against it and reads Survived. One C# and one F# target, since each
/// language's instrumented code records coverage through its own copy of the runtime.
/// </summary>
[NotInParallel("fixture:LeftoverWork")]
public class LeftoverWorkTests
{
    [Test]
    public async Task Work_an_earlier_test_left_running_does_not_hide_the_running_tests_coverage()
    {
        Harness.CleanFixture("LeftoverWork");
        var fx = Harness.Fixture("LeftoverWork");
        var report = Path.Combine(Harness.ScratchDir("leftover-work"), "report.json");

        var r = Harness.Mutate("LeftoverWork",
            "--project", Path.Combine(fx, "LeftoverWork", "LeftoverWork.csproj"),
            "--project", Path.Combine(fx, "LeftoverWork.FSharp", "LeftoverWork.FSharp.fsproj"),
            "--test-project", Path.Combine(fx, "LeftoverWork.Tests", "LeftoverWork.Tests.csproj"),
            "--host", "xunit",
            "--json", report,
            "--workers", "1");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(File.Exists(report)).IsTrue()
            .Because($"no JSON report (exit {r.ExitCode}):\n{r.Merged}");
        var mutants = Harness.ParseReport(report);
        foreach (var file in (string[])["Prices.cs", "Weights.fs"])
        {
            var inFile = mutants.Where(m => m.File.EndsWith(file, StringComparison.Ordinal)).ToList();
            await Assert.That(inFile).IsNotEmpty().Because(r.Merged);
            await Assert.That(inFile.All(m => m.Status == "Killed")).IsTrue()
                .Because(Harness.RenderRows(mutants) + r.Merged);
        }

        // Both tests, for every mutant: a later recheck can rescue a verdict that coverage got wrong.
        await Assert.That(Harness.ReportMutantNodes(report).All(m => m["coveredBy"]!.AsArray().Count == 2)).IsTrue()
            .Because(r.Merged);
    }
}
