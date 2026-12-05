namespace Engine.Tests;

/// <summary>
/// The warm worker is `dotnet exec Mutato.Cli.dll`, so it starts under a runtimeconfig mutato writes, not the tests'
/// own. Startup-time settings the suite was built for (InvariantGlobalization, GC settings, a user's
/// RuntimeHostConfigurationOption) must reach it, or a suite that passes under `dotnet test` goes red under mutato
/// (#803: Starling's Intl tests under ICU). The fixture's guard test reads them back; drop the configProperties from
/// WorkerPool.WorkerRuntimeConfig and the baseline goes red. The other half of #803, tests on a newer runtime than
/// mutato's, needs a newer SDK than CI installs and is pinned by Cli.Tests' WorkerRuntimeConfigTests.
/// </summary>
[NotInParallel("fixture:TestRuntimeConfig")]
public class WorkerRuntimeConfigTests
{
    [Test]
    public async Task Worker_runs_under_the_tests_runtimeconfig_properties()
    {
        Harness.CleanFixture("TestRuntimeConfig");
        var fx = Harness.Fixture("TestRuntimeConfig");
        var scratch = Harness.ScratchDir("worker-runtime-config");
        var report = Path.Combine(scratch, "report.json");

        var r = Harness.Mutate("TestRuntimeConfig",
            "--project", Path.Combine(fx, "TestRuntimeConfig", "TestRuntimeConfig.csproj"),
            "--test-project", Path.Combine(fx, "TestRuntimeConfig.Tests", "TestRuntimeConfig.Tests.csproj"),
            "--json", report,
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green");
        await Assert
            .That(r.ExitCode == 0)
            .IsTrue()
            .Because($"expected exit 0 (completed; survivors are not a failure), got {r.ExitCode}:\n" + r.Merged);

        var rows = Harness.ParseReport(report);

        string StatusOf(string replacement) =>
            rows.Single(m => m.File == "Calc.cs" && m.Replacement == replacement).Status;

        await Assert.That(StatusOf("a - b")).IsEqualTo("Killed");
        await Assert.That(StatusOf("n / 2")).IsEqualTo("Survived");
    }
}
