namespace Engine.Tests;

/// <summary>
/// tunit-direct discoverability (#51). The fast direct host (`--host tunit-direct`) is opt-in
/// and 5–15× faster per mutant on eligible TUnit suites, but a TUnit suite auto-selects the MTP
/// host and never learns the direct host exists. mutato probes eligibility on the coverage worker
/// and prints a one-line end-of-run hint — but ONLY when the fast host would genuinely be eligible
/// (so the hint never points at a run that would silently fall back) and ONLY when the host was
/// auto-selected (an explicit --host is an informed choice). It is a hint, never auto-selection:
/// the direct host can hang async-heavy suites, so surfacing-not-switching keeps every run safe.
///
/// Only the INELIGIBLE directions run here (each needs its own fixture). The positive
/// directions piggyback existing KnownVerdicts runs instead of paying their own sweeps:
/// hint-fires-on-auto rides KnownVerdictsTests; explicit-host-suppresses rides the
/// isolated-host parity run in IsolatedMtpHostTests.
/// </summary>
public class TUnitDirectHintTests
{
    private const string Tip = "--host tunit-direct";

    [Test, NotInParallel("fixture:TUnitHooks")]
    public async Task Ineligible_TUnit_suite_does_not_get_the_hint()
    {
        // TUnitHooks registers a [Before(Test)] lifecycle hook → the direct host feature-detects
        // it and falls back to MTP, so the hint MUST NOT fire (it would point at a silent fallback).
        var r = RunAuto("TUnitHooks",
            "TUnitHooks/TUnitHooks.csproj",
            "TUnitHooks.Tests/TUnitHooks.Tests.csproj");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains(
            "baseline green"); // the suite really ran (probe wasn't skipped for another reason)
        await Assert.That(r.StdOut).DoesNotContain(Tip);
    }

    [Test, NotInParallel("fixture:TUnitPropertyInjection")]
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
        await Assert.That(r.StdOut).Contains(
            "baseline green"); // the suite really ran (probe wasn't skipped for another reason)
        await Assert.That(r.StdOut).DoesNotContain(Tip);
    }

    [Test, NotInParallel("fixture:TUnitPropertyInjection")]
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
        await Assert
            .That(r.StdOut)
            .Contains("baseline green")
            .Because("the fallback host must run the suite green:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("score"); // the run completed through the fallback host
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
