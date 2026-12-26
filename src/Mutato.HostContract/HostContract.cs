namespace Mutato.HostContract;

/// <summary>
/// The boundary between the MTP warm host's protocol loop (default load context) and
/// the framework driver (which lives in its own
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

    /// <summary><see cref="CaseStarting(string, string)"/> from a driver that knows the case's class: its full name, or
    /// null when the framework names none. The reports lead a bare method name with it.</summary>
    void CaseStarting(string uid, string displayName, string? className) => CaseStarting(uid, displayName);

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
/// Mutato.MtpDriver; constructed in the agent's suite-bound AssemblyLoadContext (--host mtp).</summary>
public interface IMutatoDriver
{
    /// <summary>Bring the framework's static registration into a known-good state
    /// before the first run (TUnit module-ctor priming; no-op for xunit).</summary>
    void Prime();

    /// <summary>A delegate answering "the currently executing test id" for coverage
    /// attribution — created AND invoked on the test side (the woven Hit calls run in
    /// the target's context); only the resulting string crosses. Null when the
    /// framework exposes no ambient test context.</summary>
    Func<string?>? BuildCurrentTestResolver();

    /// <summary>Build and run one MTP application over the test assembly. When
    /// <paramref name="failFast"/> is true the driver appends the framework's
    /// stop-on-first-failure option (if it has one). Returns the MTP exit code
    /// (2 = at least one test failed, 3 = session aborted).</summary>
    Task<int> RunAsync(string[] mtpArgs, bool failFast, IMutatoRunSink sink);

    /// <summary>Ask the run in progress to start no further test, for a framework that can stop between tests
    /// (MSTest); the test already running finishes. A no-op where the framework can't.</summary>
    void RequestStop()
    {
    }
}

/// <summary>What a driver's failure text can say beyond the test's own failure.</summary>
public static class HostFailures
{
    /// <summary>Starts a failure that came from a cleanup, not from the test it is reported on.</summary>
    public const string CleanupPrefix = "cleanup failure — ";
}

/// <summary>The test-side half of the in-process xUnit v3 host: discovers once, then runs selected
/// cases. Implemented by Mutato.Xunit3Driver (3.x) and Mutato.XunitDriver (4.x), the same source built against each
/// major's floor, which bind the suite's own xUnit.</summary>
public interface IMutatoXunitDriver
{
    /// <summary>The number of cases <see cref="DiscoverAsync"/> found.</summary>
    int TestCount
    {
        get;
    }

    /// <summary>Discover the suite once, for every later run to select from: the cases whose class (its full
    /// name, null when xUnit names none) <paramref name="classFilter"/> accepts, or all of them when it is null.
    /// Full passes keep to the same cases.</summary>
    Task DiscoverAsync(Func<string?, bool>? classFilter);

    /// <summary>A delegate answering "the currently executing test id" for coverage attribution, or a
    /// <see cref="FixtureScope"/> id while a fixture is built.</summary>
    Func<string?> BuildCurrentTestResolver();

    /// <summary>The discovered cases that share the fixture a <see cref="FixtureScope"/> id from the resolver stands
    /// for; null for any other id.</summary>
    IReadOnlyList<string>? TestsSharingFixture(string scope);

    /// <summary>A discovered case's display name; null for a uid discovery did not see.</summary>
    string? DisplayName(string uid);

    /// <summary>One full pass in the runner's canonical order, discovering again as it goes.</summary>
    Task RunAllAsync(IMutatoRunSink sink);

    /// <summary>Notifies the host whenever the runner transitions into or out of running a single test case with
    /// no sibling collection active, so coverage recording can take its process-wide fast path.</summary>
    void PublishSingleTest(Action<bool> publish)
    {
    }

    /// <summary>Run the discovered cases with these uids, or all of them for an empty list. Uids
    /// discovery did not see are skipped. The token stops xUnit scheduling further cases and cancels
    /// the ones running. When <paramref name="failFast"/> is true and more than one case is requested, the
    /// driver may execute cases in stages that follow <paramref name="uids"/>'s priority order (sizing
    /// stages with <paramref name="caseBudgets"/> where available) so early failures stop before slow cases
    /// start. Returns whether the run was cancelled.</summary>
    Task<bool> RunTestsAsync(IReadOnlyList<string> uids, IMutatoRunSink sink, CancellationToken ct,
        bool failFast = false, IReadOnlyDictionary<string, int>? caseBudgets = null);
}

/// <summary>The test-side half of the in-process TUnit host: discovers once through TUnit's own
/// in-process runner (TUnit.Engine.InProcess), then runs selected tests through TUnit's engine.
/// Implemented by Mutato.MtpDriver's TUnitSessionDriver, which binds the suite's own TUnit.</summary>
public interface IMutatoTUnitDriver
{
    /// <summary>The number of tests <see cref="DiscoverAsync"/> found.</summary>
    int TestCount
    {
        get;
    }

    /// <summary>Discover the suite once, for every later run to select from: the tests whose class (its full
    /// name, null when TUnit names none) <paramref name="classFilter"/> accepts, or all of them when it is
    /// null.</summary>
    Task DiscoverAsync(Func<string?, bool>? classFilter);

    /// <summary>A delegate answering "the currently executing test id" on the test's own execution
    /// context, for coverage attribution.</summary>
    Func<string?> BuildCurrentTestResolver();

    /// <summary>Where each run publishes "the one test running now", or null when none or several are running: the
    /// fallback for code off the test's execution context. Called as the running set changes, under the driver's lock
    /// (see <see cref="RunningTests"/>), and with null once the run is over.</summary>
    void PublishRunningTest(Action<string?> publish);

    /// <summary>A discovered test's display name; null for an id discovery did not see.</summary>
    string? DisplayName(string uid);

    /// <summary>Run the discovered tests with these uids, or all of them for an empty list. Uids
    /// discovery did not see are skipped. The token stops the run. Returns whether the run was
    /// cancelled, and whether TUnit reported a failing test.</summary>
    Task<(bool Cancelled, bool SawFailure)> RunTestsAsync(IReadOnlyList<string> uids, bool failFast,
        IMutatoRunSink sink, CancellationToken ct);
}

/// <summary>The test-side half of the in-process VSTest host: loads the suite's VSTest adapters (xUnit v2, classic
/// MSTest, older NUnit, Expecto) and drives them through the suite's own ObjectModel. Implemented by
/// Mutato.VsTestDriver. Execution is serial, and each case is bracketed by the sink's CaseStarting and CaseFinished,
/// which is what coverage attribution rests on: the VSTest ABI has no ambient "current test".</summary>
public interface IMutatoVsTestDriver
{
    /// <summary>The adapter files that contributed a discoverer or executor, for messages.</summary>
    string AdapterNames
    {
        get;
    }

    /// <summary>The number of cases <see cref="Discover"/> found.</summary>
    int TestCount
    {
        get;
    }

    /// <summary>Load <paramref name="adapterFiles"/> and discover once: the cases whose class
    /// <paramref name="classFilter"/> accepts, or all of them when it is null. A case's class is the type its adapter
    /// names, else <paramref name="classOfQualifiedName"/> of its fully qualified name.</summary>
    void Discover(IReadOnlyList<string> adapterFiles, Func<string?, bool>? classFilter,
        Func<string, string?> classOfQualifiedName);

    /// <summary>A discovered case's display name; null for a uid discovery did not see.</summary>
    string? DisplayName(string uid);

    /// <summary>Run the discovered cases with these uids (uids discovery did not see are skipped), or all of them for
    /// null. The token cancels the run through the adapter's own Cancel(); a run returns once its cancel has settled.
    /// <paramref name="quiet"/> drops the adapters' log messages (mutant runs fail tests by design).</summary>
    void Run(IReadOnlyList<string>? uids, IMutatoRunSink sink, bool quiet, CancellationToken ct);
}

/// <summary>The test-side half of the in-process xUnit v2 host: binds the suite's own
/// <c>xunit.execution.dotnet.dll</c>, discovers once, and executes filtered runs in priority-ordered stages
/// (<see cref="TestStagePlanner"/>). Implemented by Mutato.Xunit2Driver.</summary>
public interface IMutatoXunit2Driver
{
    /// <summary>The number of cases <see cref="Discover"/> found.</summary>
    int TestCount
    {
        get;
    }

    /// <summary>Discover once: the cases whose class (full name) <paramref name="classFilter"/> accepts, or all of
    /// them when null.</summary>
    void Discover(Func<string?, bool>? classFilter);

    /// <summary>A discovered case's display name; null for a uid discovery did not see.</summary>
    string? DisplayName(string uid);

    /// <summary>Run the discovered cases with these uids (uids discovery did not see are skipped), or all of them for
    /// null. When <paramref name="failFast"/> is true and more than one case is requested, the driver executes cases
    /// in priority-ordered stages sized with <paramref name="caseBudgets"/>.</summary>
    void Run(IReadOnlyList<string>? uids, IMutatoRunSink sink, CancellationToken ct,
        bool failFast = false, IReadOnlyDictionary<string, int>? caseBudgets = null);
}
