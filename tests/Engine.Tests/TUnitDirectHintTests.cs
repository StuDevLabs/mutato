namespace Engine.Tests;

/// <summary>
/// tunit-direct discoverability (#51). The fast direct host (`--host tunit-direct`) is opt-in
/// and 5–15× faster per mutant on eligible TUnit suites, but a TUnit suite auto-selects the MTP
/// host and never learns the direct host exists. mutato probes eligibility on the coverage worker
/// and prints a one-line end-of-run hint — but ONLY when the fast host would genuinely be eligible
/// (so the hint never points at a run that would silently fall back) and ONLY when the host was
/// auto-selected (an explicit --host is an informed choice). It is a hint, never auto-selection:
/// the direct host can hang async-heavy suites, so surfacing-not-switching keeps every run safe.
/// </summary>
public class TUnitDirectHintTests
{
    private const string Tip = "--host tunit-direct";

    [Fact]
    public void Eligible_TUnit_suite_on_the_auto_host_gets_the_hint()
    {
        // KnownVerdicts is a plain TUnit suite (no lifecycle hooks / injection) → eligible.
        var r = RunAuto("KnownVerdicts",
            "KnownVerdicts/KnownVerdicts.csproj",
            "KnownVerdicts.Tests/KnownVerdicts.Tests.csproj");

        Assert.False(r.TimedOut, "mutato timed out:\n" + r.Merged);
        Assert.Contains("tip:", r.StdOut);
        Assert.Contains(Tip, r.StdOut);
        Assert.Contains("fast direct host", r.StdOut);
    }

    [Fact]
    public void Ineligible_TUnit_suite_does_not_get_the_hint()
    {
        // TUnitHooks registers a [Before(Test)] lifecycle hook → the direct host feature-detects
        // it and falls back to MTP, so the hint MUST NOT fire (it would point at a silent fallback).
        var r = RunAuto("TUnitHooks",
            "TUnitHooks/TUnitHooks.csproj",
            "TUnitHooks.Tests/TUnitHooks.Tests.csproj");

        Assert.False(r.TimedOut, "mutato timed out:\n" + r.Merged);
        Assert.Contains("baseline green", r.StdOut);   // the suite really ran (probe wasn't skipped for another reason)
        Assert.DoesNotContain(Tip, r.StdOut);
    }

    [Fact]
    public void Explicit_host_choice_suppresses_the_hint()
    {
        // The user already picked the direct host — no discoverability gap, so no nag.
        Harness.CleanFixture("KnownVerdicts");
        var fx = Harness.Fixture("KnownVerdicts");
        var r = Harness.Mutate("KnownVerdicts",
            "--project", Path.Combine(fx, "KnownVerdicts/KnownVerdicts.csproj"),
            "--tests-project", Path.Combine(fx, "KnownVerdicts.Tests/KnownVerdicts.Tests.csproj"),
            "--host", "tunit-direct",
            "--workers", "2");

        Assert.False(r.TimedOut, "mutato timed out:\n" + r.Merged);
        Assert.Contains("score", r.StdOut);        // the run completed
        Assert.DoesNotContain(Tip, r.StdOut);
    }

    private static ProcResult RunAuto(string fixture, string project, string tests)
    {
        Harness.CleanFixture(fixture);
        var fx = Harness.Fixture(fixture);
        return Harness.Mutate(fixture,
            "--project", Path.Combine(fx, project),
            "--tests-project", Path.Combine(fx, tests),
            "--workers", "2");
    }
}
