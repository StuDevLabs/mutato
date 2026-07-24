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

    [Test]
    public async Task Eligible_TUnit_suite_on_the_auto_host_gets_the_hint()
    {
        // KnownVerdicts is a plain TUnit suite (no lifecycle hooks / injection) → eligible.
        var r = RunAuto("KnownVerdicts",
            "KnownVerdicts/KnownVerdicts.csproj",
            "KnownVerdicts.Tests/KnownVerdicts.Tests.csproj");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("tip:");
        await Assert.That(r.StdOut).Contains(Tip);
        await Assert.That(r.StdOut).Contains("fast direct host");
    }

    [Test]
    public async Task Ineligible_TUnit_suite_does_not_get_the_hint()
    {
        // TUnitHooks registers a [Before(Test)] lifecycle hook → the direct host feature-detects
        // it and falls back to MTP, so the hint MUST NOT fire (it would point at a silent fallback).
        var r = RunAuto("TUnitHooks",
            "TUnitHooks/TUnitHooks.csproj",
            "TUnitHooks.Tests/TUnitHooks.Tests.csproj");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green");   // the suite really ran (probe wasn't skipped for another reason)
        await Assert.That(r.StdOut).DoesNotContain(Tip);
    }

    [Test]
    public async Task Explicit_host_choice_suppresses_the_hint()
    {
        // The user already picked the direct host — no discoverability gap, so no nag.
        Harness.CleanFixture("KnownVerdicts");
        var fx = Harness.Fixture("KnownVerdicts");
        var r = Harness.Mutate("KnownVerdicts",
            "--project", Path.Combine(fx, "KnownVerdicts/KnownVerdicts.csproj"),
            "--tests-project", Path.Combine(fx, "KnownVerdicts.Tests/KnownVerdicts.Tests.csproj"),
            "--host", "tunit-direct",
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("score");        // the run completed
        await Assert.That(r.StdOut).DoesNotContain(Tip);
    }

    [Test]
    public async Task Property_injection_suite_does_not_get_the_hint()
    {
        // TUnitPropertyInjection has a [ClassDataSource<T>] data-source PROPERTY (the
        // JustSaying IntegrationTestBase shape). Newer TUnit registers it in
        // PropertySourceRegistry — NOT the legacy Sources.PropertySources queue — so a
        // bag-only probe wrongly declares the suite eligible and the hint points at a
        // host that would fail every test with an NRE. It must fall back / stay quiet.
        var r = RunAuto("TUnitPropertyInjection",
            "TUnitPropertyInjection/TUnitPropertyInjection.csproj",
            "TUnitPropertyInjection.Tests/TUnitPropertyInjection.Tests.csproj");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green");   // the suite really ran (probe wasn't skipped for another reason)
        await Assert.That(r.StdOut).DoesNotContain(Tip);
    }

    [Test]
    public async Task Explicit_direct_host_falls_back_and_stays_green_on_property_injection()
    {
        // The user-facing failure shape: `--host tunit-direct` on a property-injection
        // suite must detect and fall back to MTP wholesale — NOT run uninjected
        // instances into a 100%-failed baseline.
        Harness.CleanFixture("TUnitPropertyInjection");
        var fx = Harness.Fixture("TUnitPropertyInjection");
        var r = Harness.Mutate("TUnitPropertyInjection",
            "--project", Path.Combine(fx, "TUnitPropertyInjection/TUnitPropertyInjection.csproj"),
            "--tests-project", Path.Combine(fx, "TUnitPropertyInjection.Tests/TUnitPropertyInjection.Tests.csproj"),
            "--host", "tunit-direct",
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green").Because("the fallback host must run the suite green:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("score");            // the run completed through the fallback host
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
