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
    public void NUnit_on_MTP_failing_test_is_a_fast_kill_not_a_watchdog_hang()
    {
        // #83: NUnit3TestAdapter 6.x (the MTP-2.0 runner: EnableNUnitRunner + Exe, as NSubstitute
        // ships) hangs RunTests when a covering test FAILS — OnFirstFailure calls
        // ITestExecutor.Cancel(), which maps to MasterTestRunner.StopRun whose
        // WorkItemTracker.WaitForCompletion deadlocks under our serial (NumberOfTestWorkers=0)
        // in-process config. Every kill then degrades to a watchdog timeout + respawn. The fix
        // skips Cancel() for NUnit and lets the run finish. This pins the WARM kill (a failing
        // test) as a FAST kill: verdicts stay exact AND no hard-kill tail appears. Revert the fix
        // and the warm kill still scores Killed (via hard-kill) — but the "hard-kill tail" line
        // returns, so this assertion fails on the pre-fix engine.
        Harness.CleanFixture("NUnitMtp");
        var fx = Harness.Fixture("NUnitMtp");
        var scratch = Harness.ScratchDir("nunit-mtp-host");
        var report = Path.Combine(scratch, "report.json");

        var r = Harness.Mutate("NUnitMtp",
            "--project", Path.Combine(fx, "NUnitMtp", "NUnitMtp.csproj"),
            "--tests-project", Path.Combine(fx, "NUnitMtp.Tests", "NUnitMtp.Tests.csproj"),
            "--json", report,
            "--workers", "2");

        Assert.False(r.TimedOut, "mutato timed out:\n" + r.Merged);
        Assert.True(r.ExitCode == 2, $"expected exit 2 (survivors), got {r.ExitCode}:\n" + r.Merged);
        Assert.Contains("host: vstest", r.StdOut);
        Assert.Contains("NUnit3.TestAdapter.dll", r.StdOut);
        Assert.Contains("baseline green", r.StdOut);

        // The mechanism: the failing-test kill must be a fast in-process fail, not a watchdog
        // timeout + respawn. Pre-fix this fixture reports a "hard-kill tail" (the warm kill hangs);
        // post-fix there is none. This is the assertion that reverts.
        Assert.DoesNotContain("hard-kill tail", r.StdOut);

        var rows = Harness.ParseReport(report);
        string StatusOf(string replacement) =>
            Assert.Single(rows, m => m.File == "Calc.cs" && m.Replacement == replacement).Status;

        Assert.Equal("Killed", StatusOf("a - b"));      // warm kill via a FAILING test (the #83 path)
        Assert.Equal("Survived", StatusOf("n - n"));    // warm covered-survivor: pinned only at 0
        Assert.Equal("Killed", StatusOf("10 - 5"));     // cold .cctor kill — NUnit one-shot
    }

    [Fact]
    public void MSTest_on_MTP_runs_through_the_vstest_host_despite_a_newer_platform_than_ours()
    {
        // MSTest.Sdk deploys MSTest.TestAdapter.dll + MSTestAdapter.PlatformServices.dll and a
        // Microsoft.Testing.Platform NEWER than the copy the worker bundles for its MTP host
        // (#77). The worker can't LoadFromAssemblyPath a TPA-shadowed assembly into Default, so
        // the adapter set + the target's Platform + the test assembly bind in a private
        // AdapterLoadContext — else MSTest's discovery-time GetTypes throws a "manifest does not
        // match" FileLoadException and the worker dies before READY. This pins that the ALC path
        // discovers, baselines green, and produces exact warm + cold verdicts across the boundary.
        Harness.CleanFixture("MsTestMtpHost");
        var fx = Harness.Fixture("MsTestMtpHost");
        var scratch = Harness.ScratchDir("mstest-mtp-host");
        var report = Path.Combine(scratch, "report.json");

        var r = Harness.Mutate("MsTestMtpHost",
            "--project", Path.Combine(fx, "MsTestMtpHost", "MsTestMtpHost.csproj"),
            "--tests-project", Path.Combine(fx, "MsTestMtpHost.Tests", "MsTestMtpHost.Tests.csproj"),
            "--json", report,
            "--workers", "2");

        Assert.False(r.TimedOut, "mutato timed out:\n" + r.Merged);
        Assert.True(r.ExitCode == 2, $"expected exit 2 (survivors), got {r.ExitCode}:\n" + r.Merged);
        Assert.Contains("host: vstest", r.StdOut);
        Assert.Contains("MSTest.TestAdapter.dll", r.StdOut);
        Assert.Contains("baseline green", r.StdOut);

        var rows = Harness.ParseReport(report);
        string StatusOf(string replacement) =>
            Assert.Single(rows, m => m.File == "Calc.cs" && m.Replacement == replacement).Status;

        Assert.Equal("Killed", StatusOf("a - b"));      // warm kill: Adds + both DataRow rows
        Assert.Equal("Survived", StatusOf("n - n"));    // warm covered-survivor: pinned only at 0
        Assert.Equal("Killed", StatusOf("10 - 5"));     // cold .cctor kill — MSTest one-shot
    }

    [Fact]
    public void Classic_MSTest_with_legacy_assembly_names_runs_through_the_vstest_host()
    {
        // Classic MSTest on the VSTest runner (Microsoft.NET.Test.Sdk), pinned to MSTest 3.6.3 —
        // whose adapter/framework/platform-services deploy under the legacy
        // Microsoft.VisualStudio.TestPlatform.* names (4.x renamed them to MSTest.*, which is all
        // MsTestMtpHost covers). Exercises the AdapterLoadContext against the legacy-named
        // framework + platform-services: they aren't shared with Default (only the ObjectModel ABI
        // is), so they must private-load from the test dir. No Microsoft.Testing.Platform is
        // deployed here — this is the plain VSTest runner, not the #77 platform collision.
        Harness.CleanFixture("MsTestClassic");
        var fx = Harness.Fixture("MsTestClassic");
        var scratch = Harness.ScratchDir("mstest-classic-host");
        var report = Path.Combine(scratch, "report.json");

        var r = Harness.Mutate("MsTestClassic",
            "--project", Path.Combine(fx, "MsTestClassic", "MsTestClassic.csproj"),
            "--tests-project", Path.Combine(fx, "MsTestClassic.Tests", "MsTestClassic.Tests.csproj"),
            "--json", report,
            "--workers", "2");

        Assert.False(r.TimedOut, "mutato timed out:\n" + r.Merged);
        Assert.True(r.ExitCode == 2, $"expected exit 2 (survivors), got {r.ExitCode}:\n" + r.Merged);
        Assert.Contains("host: vstest", r.StdOut);
        Assert.Contains("Microsoft.VisualStudio.TestPlatform.MSTest.TestAdapter.dll", r.StdOut);
        Assert.Contains("baseline green", r.StdOut);

        var rows = Harness.ParseReport(report);
        string StatusOf(string replacement) =>
            Assert.Single(rows, m => m.File == "Calc.cs" && m.Replacement == replacement).Status;

        Assert.Equal("Killed", StatusOf("a - b"));      // warm kill: Adds + both DataRow rows
        Assert.Equal("Survived", StatusOf("n - n"));    // warm covered-survivor: pinned only at 0
        Assert.Equal("Killed", StatusOf("10 - 5"));     // cold .cctor kill — MSTest one-shot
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
