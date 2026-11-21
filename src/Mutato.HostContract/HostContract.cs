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
    /// overstay watchdog). <paramref name="displayName"/> is what to call it to a person: on most
    /// frameworks the uid is an opaque hash.</summary>
    void CaseStarting(string uid, string displayName);

    /// <summary>A test case reached any terminal state (after its
    /// <see cref="Result"/> call).</summary>
    void CaseFinished(string uid);

    /// <summary>A terminal test result. <paramref name="millis"/> is the case's
    /// execution time, negative when the framework reported no timing.
    /// <paramref name="failDetail"/> is non-null only for failures that carry
    /// diagnostic text worth surfacing (never for passes).</summary>
    void Result(string uid, bool passed, double millis, string? failDetail);

    /// <summary>A result that is neither a pass nor a failure (skipped or not run). It counts for
    /// timing and the heartbeat, not the verdict.</summary>
    void NonVerdict(string? uid, double millis);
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

/// <summary>What a driver's failure text can say beyond the test's own failure.</summary>
public static class HostFailures
{
    /// <summary>Starts a failure that came from a cleanup, not from the test it is reported on.</summary>
    public const string CleanupPrefix = "cleanup failure — ";
}

/// <summary>The test-side half of the in-process xUnit v3 4.x host: discovers once, then runs selected
/// cases. Implemented by Mutato.XunitDriver, which always loads in a test-rooted
/// AssemblyLoadContext so the suite's own xUnit wins the bind.</summary>
public interface IMutatoXunitDriver
{
    /// <summary>The number of cases <see cref="DiscoverAsync"/> found.</summary>
    int TestCount
    {
        get;
    }

    /// <summary>Discover the suite (or one class of it) once, for every later run to select from.</summary>
    Task DiscoverAsync(string? testClass);

    /// <summary>A delegate answering "the currently executing test id" for coverage attribution.</summary>
    Func<string?> BuildCurrentTestResolver();

    /// <summary>A discovered case's display name; null for a uid discovery did not see.</summary>
    string? DisplayName(string uid);

    /// <summary>One full pass in the runner's canonical order, discovering again as it goes.</summary>
    Task RunAllAsync(IMutatoRunSink sink);

    /// <summary>Run the discovered cases with these uids, or all of them for an empty list. Uids
    /// discovery did not see are skipped. The token stops xUnit scheduling further cases and cancels
    /// the ones running. Returns whether the run was cancelled.</summary>
    Task<bool> RunTestsAsync(IReadOnlyList<string> uids, IMutatoRunSink sink, CancellationToken ct);
}

/// <summary>The test-side half of the in-process TUnit host: discovers once through TUnit's own
/// in-process runner (TUnit.Engine.InProcess), then runs selected tests through TUnit's engine.
/// Implemented by Mutato.TUnitDriver, which loads in a test-rooted AssemblyLoadContext so the suite's
/// own TUnit wins the bind.</summary>
public interface IMutatoTUnitDriver
{
    /// <summary>The number of tests <see cref="DiscoverAsync"/> found.</summary>
    int TestCount
    {
        get;
    }

    /// <summary>Discover the suite (or one class of it) once, for every later run to select from.</summary>
    Task DiscoverAsync(string? testClass);

    /// <summary>A delegate answering "the currently executing test id" on the test's own execution
    /// context, for coverage attribution.</summary>
    Func<string?> BuildCurrentTestResolver();

    /// <summary>A delegate answering "the one test running now" from any thread, or null when none or
    /// several are running: the fallback for code off the test's execution context.</summary>
    Func<string?> BuildRunningTestResolver();

    /// <summary>A discovered test's display name; null for an id discovery did not see.</summary>
    string? DisplayName(string uid);

    /// <summary>Run the discovered tests with these uids, or all of them for an empty list. Uids
    /// discovery did not see are skipped. The token stops the run. Returns whether the run was
    /// cancelled, and whether TUnit reported a failing test.</summary>
    Task<(bool Cancelled, bool SawFailure)> RunTestsAsync(IReadOnlyList<string> uids, bool failFast, bool sequential,
        IMutatoRunSink sink, CancellationToken ct);

    /// <summary>Give up on the run in progress, whose <see cref="RunTestsAsync"/> task is stuck and stays
    /// behind (#534). Its session is never closed, and whatever it still does reaches neither the run's sink
    /// nor the next run: the next <see cref="RunTestsAsync"/> opens a session of its own. A result or a
    /// finished session from the abandoned run calls <paramref name="woke"/> once, from whichever thread
    /// it woke on: the stuck code ran again, under whatever mutant is active by then.</summary>
    void AbandonRun(Action woke);
}
