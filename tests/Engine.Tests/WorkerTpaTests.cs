namespace Engine.Tests;

/// <summary>
/// Inside the worker, TRUSTED_PLATFORM_ASSEMBLIES must list what `dotnet test` gives the suite: the framework plus the
/// suite's deps closure (#766). The worker is `dotnet exec Mutato.Cli.dll`, so the host fills TPA from MUTATO's
/// deps.json, and a suite that builds a Roslyn compilation from it (most source-generator and analyzer suites) cannot
/// see its own target: Moq.AutoMocker's generator tests went 96/154 red at baseline. The fixture compiles a snippet
/// against its target through TPA, in the warm worker (baseline) and in a cold one-shot (the .cctor mutant's run).
/// </summary>
[NotInParallel("fixture:TpaCompile")]
public class WorkerTpaTests
{
    [Test]
    public async Task Worker_TPA_is_the_suites_closure_in_warm_and_cold_runs()
    {
        Harness.CleanFixture("TpaCompile");
        var fx = Harness.Fixture("TpaCompile");
        var scratch = Harness.ScratchDir("worker-tpa");
        var report = Path.Combine(scratch, "report.json");

        var r = Harness.Mutate("TpaCompile",
            "--project", Path.Combine(fx, "TpaCompile", "TpaCompile.csproj"),
            "--test-project", Path.Combine(fx, "TpaCompile.Tests", "TpaCompile.Tests.csproj"),
            "--json", report,
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        // The warm worker: the compile test and the no-leak test pass only when the worker hands the suite its own TPA.
        await Assert.That(r.StdOut).Contains("baseline green").Because(r.Merged);
        await Assert
            .That(r.ExitCode == 0)
            .IsTrue()
            .Because($"expected exit 0 (completed; survivors are not a failure), got {r.ExitCode}:\n" + r.Merged);

        var rows = Harness.ParseReport(report);

        string StatusOf(string replacement) =>
            rows.Single(m => m.File == "Greeter.cs" && m.Replacement == replacement).Status;

        await Assert.That(StatusOf("a - b")).IsEqualTo("Killed");
        // The cold one-shot runs the whole covering class, compile test included: with mutato's TPA there it fails and
        // scores this unpinned .cctor mutant Killed.
        await Assert.That(StatusOf("2 - 3")).IsEqualTo("Survived");
    }
}
