namespace Engine.Tests;

/// <summary>
/// VSTest-only fail-fast (#50). mutato binds a suite only through Microsoft.Testing.Platform
/// (marker: Microsoft.Testing.Platform.dll) or xUnit v3's native runner (marker:
/// xunit.v3.core.dll). A VSTest-only project — xUnit v2 here — deploys neither. Rather than
/// defaulting to the MTP host and dying mid-run against a non-MTP assembly, the host-selection
/// gate must reject it up front with a comprehensible, framework-named message and a fix.
/// </summary>
public class VsTestFailFastTests
{
    const string Target = "VsTestOnly/VsTestOnly.csproj";
    const string Tests = "VsTestOnly.Tests/VsTestOnly.Tests.csproj";

    [Fact]
    public void Xunit_v2_suite_fails_fast_with_a_clear_message()
    {
        Harness.CleanFixture("VsTestOnly");
        var fx = Harness.Fixture("VsTestOnly");
        var mutate = Harness.Mutate("VsTestOnly",
            "--project", Path.Combine(fx, Target),
            "--tests-project", Path.Combine(fx, Tests));

        Assert.False(mutate.TimedOut, "mutato timed out:\n" + mutate.Merged);
        // Precondition failure, not a crash and not a run: exit 1, never 0/2 (clean/survivors).
        Assert.Equal(1, mutate.ExitCode);
        // The diagnostic names the framework and the platform requirement…
        Assert.Contains("VSTest-only", mutate.StdErr);
        Assert.Contains("xUnit v2", mutate.StdErr);
        Assert.Contains("Microsoft.Testing.Platform", mutate.StdErr);
        // …followed by an actionable fix.
        Assert.Contains("Fix:", mutate.StdErr);
        Assert.Contains("xUnit v3", mutate.StdErr);
        // The gate fires before any suite run — no baseline was attempted.
        Assert.DoesNotContain("baseline green", mutate.StdOut);
    }
}
