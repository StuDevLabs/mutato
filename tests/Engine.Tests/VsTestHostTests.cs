namespace Engine.Tests;

/// <summary>
/// The in-process VSTest adapter host (E33; supersedes the #50 fail-fast). VSTest-only
/// suites — xUnit v2 here — are mutated through the LAST-RESORT vstest host, auto-selected
/// only when neither an MTP shim nor xUnit v3's native runner can bind. Pins: host routing,
/// a green baseline, exact warm verdicts (kill + covered-survivor), theory-row handling,
/// --test-class scoping (tripwire), and BOTH cold verdicts — the cold path must run through
/// the host's one-shot worker, because a VSTest app's auto-generated Main is empty
/// (`dotnet exec tests.dll` exits 0, which would score every cold mutant Survived).
/// </summary>
public class VsTestHostTests
{
    [Fact]
    public void Xunit_v2_suite_runs_through_the_vstest_host_with_exact_verdicts()
    {
        Harness.CleanFixture("VsTestOnly");
        var fx = Harness.Fixture("VsTestOnly");
        var scratch = Harness.ScratchDir("vstest-host");
        var report = Path.Combine(scratch, "report.json");

        var r = Harness.Mutate("VsTestOnly",
            "--project", Path.Combine(fx, "VsTestOnly", "VsTestOnly.csproj"),
            "--tests-project", Path.Combine(fx, "VsTestOnly.Tests", "VsTestOnly.Tests.csproj"),
            "--test-class", "VsTestOnly.Tests.CalcTests",
            "--json", report,
            "--workers", "2");

        Assert.False(r.TimedOut, "mutato timed out:\n" + r.Merged);
        // Survivors exist by design -> exit 2; 1 would be an engine error or a red baseline
        // (e.g. the Tripwire leaking past the --test-class scope).
        Assert.True(r.ExitCode == 2, $"expected exit 2 (survivors), got {r.ExitCode}:\n" + r.Merged);
        Assert.Contains("host: vstest", r.StdOut);
        Assert.Contains("baseline green", r.StdOut);

        var rows = Harness.ParseReport(report);
        string StatusOf(string replacement) =>
            Assert.Single(rows, m => m.File == "Calc.cs" && m.Replacement == replacement).Status;

        Assert.Equal("Killed", StatusOf("a - b"));      // warm kill: Adds + both theory rows
        Assert.Equal("Survived", StatusOf("n - n"));    // warm covered-survivor: pinned only at 0
        Assert.Equal("Killed", StatusOf("10 - 5"));     // cold .cctor kill — via the one-shot worker
        Assert.Equal("Survived", StatusOf("2 - 3"));    // cold survivor: scope never inits Untouched
    }

    [Fact]
    public void NUnit_suite_routes_to_the_vstest_host_despite_the_stray_MTP_marker()
    {
        // NUnit3TestAdapter 5.x deploys Microsoft.Testing.Platform.dll (its VSTestBridge)
        // beside the tests even in VSTest mode, but no shim FrameworkShim can bind — the MTP
        // marker alone must NOT route to the MTP host (the worker would die at startup).
        // Also covers the NUnit adapter shape: separate discoverer/executor classes.
        Harness.CleanFixture("NUnitVsTest");
        var fx = Harness.Fixture("NUnitVsTest");
        var scratch = Harness.ScratchDir("nunit-vstest-host");
        var report = Path.Combine(scratch, "report.json");

        var r = Harness.Mutate("NUnitVsTest",
            "--project", Path.Combine(fx, "NUnitVsTest", "NUnitVsTest.csproj"),
            "--tests-project", Path.Combine(fx, "NUnitVsTest.Tests", "NUnitVsTest.Tests.csproj"),
            "--json", report,
            "--workers", "2");

        Assert.False(r.TimedOut, "mutato timed out:\n" + r.Merged);
        Assert.True(r.ExitCode == 2, $"expected exit 2 (survivors), got {r.ExitCode}:\n" + r.Merged);
        Assert.Contains("host: vstest", r.StdOut);
        Assert.Contains("NUnit3.TestAdapter.dll", r.StdOut);
        Assert.Contains("baseline green", r.StdOut);

        var rows = Harness.ParseReport(report);
        string StatusOf(string replacement) =>
            Assert.Single(rows, m => m.File == "Calc.cs" && m.Replacement == replacement).Status;

        Assert.Equal("Killed", StatusOf("a - b"));      // warm kill: Adds + both TestCase rows
        Assert.Equal("Survived", StatusOf("n - n"));    // warm covered-survivor: pinned only at 0
        Assert.Equal("Killed", StatusOf("10 - 5"));     // cold .cctor kill — NUnit one-shot
    }

    [Fact]
    public void Runnerless_xunit_v2_project_fails_fast_with_a_clear_message()
    {
        Harness.CleanFixture("VsTestOnly");
        var fx = Harness.Fixture("VsTestOnly");
        var mutate = Harness.Mutate("VsTestOnly",
            "--project", Path.Combine(fx, "VsTestOnly", "VsTestOnly.csproj"),
            "--tests-project", Path.Combine(fx, "VsTestOnly.NoRunner.Tests", "VsTestOnly.NoRunner.Tests.csproj"));

        Assert.False(mutate.TimedOut, "mutato timed out:\n" + mutate.Merged);
        // Precondition failure, not a crash and not a run: exit 1, never 0/2 (clean/survivors).
        Assert.Equal(1, mutate.ExitCode);
        // The diagnostic names the framework and every runner mutato can bind…
        Assert.Contains("xUnit v2", mutate.StdErr);
        Assert.Contains("no test runner", mutate.StdErr);
        Assert.Contains("VSTest adapter", mutate.StdErr);
        // …followed by an actionable fix (the VSTest adapter package is the cheapest way in).
        Assert.Contains("Fix:", mutate.StdErr);
        Assert.Contains("xunit.runner.visualstudio", mutate.StdErr);
        // The gate fires before any suite run — no baseline was attempted.
        Assert.DoesNotContain("baseline green", mutate.StdOut);
    }
}
