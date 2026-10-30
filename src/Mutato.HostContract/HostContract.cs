namespace Mutato.HostContract;

/// <summary>
/// The boundary between the MTP warm host's protocol loop (default load context) and
/// the framework driver (which may live in an isolated, test-rooted
/// AssemblyLoadContext — see IsolatedMtpHost). Both interfaces are deliberately
/// corlib-only: because this assembly resolves to the SAME copy in both contexts,
/// host↔driver calls are ordinary virtual calls — no serialization, no reflection,
/// no remoting — and no MTP type ever crosses the boundary, so the driver can bind
/// whatever MTP version the test suite ships.
/// </summary>
public interface IMutatoRunSink
{
    /// <summary>A test case entered the in-progress state (feeds the per-test
    /// overstay watchdog).</summary>
    void CaseStarting(string uid);

    /// <summary>A test case reached any terminal state (after its
    /// <see cref="Result"/> call).</summary>
    void CaseFinished(string uid);

    /// <summary>A terminal test result. <paramref name="millis"/> is the case's
    /// execution time, negative when the framework reported no timing.
    /// <paramref name="failDetail"/> is non-null only for failures that carry
    /// diagnostic text worth surfacing (never for passes).</summary>
    void Result(string uid, bool passed, double millis, string? failDetail);
}

/// <summary>The test-side half of the MTP warm host: detects and drives the framework
/// adapter (xunit.v3.mtp-v*, TUnit) through Microsoft.Testing.Platform, reporting
/// results to the host's <see cref="IMutatoRunSink"/>. Implemented by
/// Mutato.MtpDriver; constructed either in the default context (--host mtp) or in an
/// isolated test-rooted AssemblyLoadContext (--host mtp-isolated).</summary>
public interface IMutatoDriver
{
    /// <summary>The loaded test assembly (Assembly is corlib, so this is
    /// boundary-safe even when the driver lives in the isolated context). Used by
    /// the host's tunit-direct eligibility probe, whose discovery is pure
    /// reflection and therefore works on a child-context assembly too.</summary>
    System.Reflection.Assembly TestAssembly
    {
        get;
    }

    /// <summary>Bring the framework's static registration into a known-good state
    /// before the first run (TUnit module-ctor priming; no-op for xunit).</summary>
    void Prime();

    /// <summary>A delegate answering "the currently executing test id" for coverage
    /// attribution — created AND invoked on the test side (the woven Hit calls run in
    /// the target's context); only the resulting string crosses. Null when the
    /// framework exposes no ambient test context.</summary>
    Func<string?>? BuildCurrentTestResolver();

    /// <summary>How this framework spells a class-scope filter on the MTP command line.</summary>
    string[] ClassFilterArgs(string testClass);

    /// <summary>Build and run one MTP application over the test assembly. When
    /// <paramref name="failFast"/> is true the driver appends the framework's
    /// stop-on-first-failure option (if it has one). Returns the MTP exit code
    /// (2 = at least one test failed, 3 = session aborted).</summary>
    Task<int> RunAsync(string[] mtpArgs, bool failFast, IMutatoRunSink sink);
}
