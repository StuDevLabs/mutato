using System.Text.RegularExpressions;

namespace Mutato.Cli;

/// <summary>How much a <see cref="DoctorFinding"/> matters, mildest first.</summary>
internal enum DoctorLevel
{
    /// <summary>Already in good shape for mutation testing.</summary>
    Ok,

    /// <summary>Worth knowing; no change needed.</summary>
    Note,

    /// <summary>Makes runs slower or noisier than they need to be.</summary>
    Warn,

    /// <summary>Stops mutato running the suite, or makes its verdicts untrustworthy.</summary>
    Problem,
}

/// <summary>One thing `mutato doctor` found about a test project.</summary>
/// <param name="Evidence">Where it was found (file:line), at most a few.</param>
internal sealed record DoctorFinding(
    DoctorLevel Level,
    string Message,
    string? Fix = null,
    IReadOnlyList<string>? Evidence = null);

/// <summary>
/// The checks behind `mutato doctor`: what a test project's packages and test code say about how it will fare under
/// mutation testing, read before anything is built or run. Pure functions over what <see cref="DoctorCommand"/> reads
/// from disk, so each rule is testable on its own. The advice they give is the page
/// web/src/content/docs/docs/before-getting-started.md, in short; keep the two in step.
/// </summary>
internal static class Doctor
{
    /// <summary>The findings for one test project's resolved packages (package id → version, from its
    /// project.assets.json): which test framework and host it gets, and the libraries known to matter under mutato.
    /// </summary>
    /// <param name="environment">Reads an environment variable; the process's own by default. The Verify check asks
    /// it whether Verify's assert-only and fail-fast modes are on for the runs that follow.</param>
    public static List<DoctorFinding> PackageFindings(
        IReadOnlyDictionary<string, Version> packages, Func<string, string?>? environment = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        var found = new List<DoctorFinding>();

        Version? Pkg(string id) => packages.TryGetValue(id, out var v) ? v : null;

        // xunit.v3.extensibility.core carries xunit.v3.core.dll under every xUnit v3 flavour (xunit.v3,
        // xunit.v3.core.mtp-v2, ...); xunit.extensibility.core is v2's.
        var xunitV3 = Pkg("xunit.v3.extensibility.core") ?? Pkg("xunit.v3.core") ?? Pkg("xunit.v3");
        var xunitV2 = Pkg("xunit.extensibility.core") ?? Pkg("xunit.core");
        var nunit = Pkg("NUnit");
        var mstest = Pkg("MSTest.TestFramework");
        var tunit = Pkg("TUnit.Core") ?? Pkg("TUnit.Engine") ?? Pkg("TUnit");
        var mtp = Pkg("Microsoft.Testing.Platform");
        var frameworks = 0;

        if (tunit is { } tu)
        {
            frameworks++;
            found.Add(new(DoctorLevel.Ok, $"TUnit {V(tu)}: mutato runs TUnit's own engine in process (--host tunit)"));
        }
        else if (xunitV3 is { } x3)
        {
            frameworks++;
            if (TestHostRegistry.XunitDriverFor(x3) is not null)
            {
                found.Add(new(DoctorLevel.Ok,
                    $"xUnit v3 {V(x3)}: mutato runs it in process (--host xunit), and cancels a stalled test through xUnit's own token"));
            }
            else
            {
                found.Add(new(DoctorLevel.Warn,
                    $"xUnit v3 {V(x3)}: mutato's in-process xUnit host drives {TestHostRegistry.XunitDriverMajors}, so this suite "
                    + "can only run on the slower Microsoft Testing Platform host",
                    Fix: Pkg("xunit.v3.core.mtp-v2") is null
                        ? "move to an xUnit v3 release mutato drives in process, or reference xunit.v3.core.mtp-v2 for the MTP host"
                        : "move to an xUnit v3 release mutato drives in process"));
            }
        }
        else if (xunitV2 is { } x2)
        {
            frameworks++;
            found.Add(Pkg("xunit.runner.visualstudio") is null
                ? new(DoctorLevel.Problem,
                    $"xUnit v2 {V(x2)} with no xunit.runner.visualstudio: mutato has no runner it can drive this suite with",
                    Fix: "migrate to xUnit v3 (mutato runs it in process), or add xunit.runner.visualstudio")
                : new(DoctorLevel.Warn,
                    $"xUnit v2 {V(x2)}: runs on mutato's fallback VSTest adapter host, and xUnit v2 gives a test no "
                    + "cancellation token, so a test a mutant stalls holds its worker until the deadline kills it",
                    Fix: "migrate to xUnit v3: mutato runs it in process and cancels a stalled test through "
                    + "TestContext.Current.CancellationToken"));
        }

        if (nunit is { } nu)
        {
            frameworks++;
            if (nu >= NUnitHost.Floor)
            {
                found.Add(new(DoctorLevel.Ok,
                    $"NUnit {V(nu)}: mutato drives NUnit in process (--host nunit), without the VSTest adapter"));
            }
            else
            {
                found.Add(Pkg("NUnit3TestAdapter") is null
                    ? new(DoctorLevel.Problem,
                        $"NUnit {V(nu)} with no NUnit3TestAdapter: mutato has no runner it can drive this suite with",
                        Fix: $"upgrade NUnit to {NUnitHost.Floor.ToString(2)} or later (4.x preferred)")
                    : new(DoctorLevel.Warn,
                        $"NUnit {V(nu)}: older than {NUnitHost.Floor.ToString(2)}, so it runs through the VSTest adapter, "
                        + "about 50–70 ms per run slower than mutato's in-process NUnit host",
                        Fix: $"upgrade NUnit to {NUnitHost.Floor.ToString(2)} or later (4.x preferred)"));
            }
        }

        if (mstest is { } ms)
        {
            frameworks++;
            found.Add(Pkg("MSTest.TestAdapter") is null
                ? new(DoctorLevel.Problem,
                    $"MSTest {V(ms)} with no MSTest.TestAdapter: mutato has no runner it can drive this suite with",
                    Fix: "add MSTest.TestAdapter (or use MSTest.Sdk, which brings it)")
                : ms.Major < 3
                    ? new(DoctorLevel.Warn,
                        $"MSTest {V(ms)}: mutato runs it, but its MSTest support (cancelling a stalled test included) "
                        + "is measured on MSTest 3.x and 4.x",
                        Fix: "upgrade to MSTest 3.x or later (4.x preferred)")
                    : new(DoctorLevel.Ok,
                        $"MSTest {V(ms)}: mutato runs MSTest's own adapter in process, about 1 ms per run"));
        }

        if (frameworks == 0)
        {
            found.Add(new(DoctorLevel.Problem,
                "no test framework package found (xUnit, NUnit, MSTest or TUnit)",
                Fix: "check this is a test project, and that it restores"));
        }
        else if (frameworks > 1)
        {
            found.Add(new(DoctorLevel.Warn,
                "more than one test framework in one project: mutato drives one host per suite, so the others' tests "
                + "may not run",
                Fix: "keep one test framework per test project"));
        }

        // The MTP host binds the suite's own platform from 2.x (HostGate): TUnit's fallback and xUnit v3's MTP adapter
        // ride it.
        if (mtp is { Major: < 2 } old && (tunit is not null || Pkg("xunit.v3.core.mtp-v1") is not null))
        {
            found.Add(new(DoctorLevel.Problem,
                $"Microsoft.Testing.Platform {V(old)}: mutato's MTP host needs 2.x, and refuses a suite on 1.x",
                Fix: "upgrade the test framework to a release built on Microsoft.Testing.Platform 2.x"));
        }

        // The unique-prefix check came in Verify 11; its switch in 19 (SuiteQuirks). From 33.9 Verify has an
        // assert-only mode (no .received files, so SnapshotFiles has nothing to re-decide) and a fail-fast one,
        // both switched on by environment variables that mutato's workers inherit.
        if (Pkg("Verify") is { Major: >= 11 } verify)
        {
            if (verify >= VerifyModesFloor)
            {
                found.Add(IsTruthy(environment("Verify_AssertOnly")) && IsTruthy(environment("Verify_FailFast"))
                    ? new(DoctorLevel.Ok,
                        $"Verify {V(verify)} with Verify_AssertOnly and Verify_FailFast set: snapshot tests write "
                        + "nothing to disk and stop at the first difference")
                    : new(DoctorLevel.Note,
                        $"Verify {V(verify)} has assert-only and fail-fast modes: with them on, a failing snapshot "
                        + "writes no .received file for the workers to share and fails at its first difference",
                        Fix: "run mutato with Verify_AssertOnly=true and Verify_FailFast=true in its environment"));
            }
            else
            {
                found.Add(verify.Major >= 19
                    ? new(DoctorLevel.Warn,
                        $"Verify {V(verify)}: runs under mutato (it relaxes the unique-prefix check), but a failing "
                        + "snapshot writes a .received file beside the test's source, a path every worker shares, so "
                        + "mutato decides each such kill again alone after the sweep",
                        Fix: $"upgrade Verify to {V(VerifyModesFloor)} or later and run mutato with "
                        + "Verify_AssertOnly=true and Verify_FailFast=true" + MaintenanceFee(verify))
                    : new(DoctorLevel.Problem,
                        $"Verify {V(verify)}: before 19 Verify has no switch for its unique-prefix check, so every "
                        + "rerun of a snapshot test in a warm worker fails, and mutants it covers read as killed",
                        Fix: $"upgrade Verify to {V(VerifyModesFloor)} or later" + MaintenanceFee(verify)));
            }
        }

        // SnapshotFiles: a failure naming a .received. file is decided again after the sweep, one test at a time.
        if (Pkg("ApprovalTests") is not null)
        {
            found.Add(new(DoctorLevel.Note,
                "ApprovalTests writes a .received file beside the test's source when an approval doesn't match, a "
                + "path every worker shares, so mutato decides each such kill again alone after the sweep. Tests that "
                + "fail under many mutants make that tail long"));
        }

        if (packages.Keys.Where(IsBrowserPackage).ToList() is { Count: > 0 } browsers)
        {
            found.Add(new(DoctorLevel.Warn,
                $"browser automation ({string.Join(", ", browsers.Order(StringComparer.OrdinalIgnoreCase))}): browser tests "
                + "are slow and timing-sensitive, and mutation testing runs each one many times, in parallel",
                Fix: "keep browser tests out of mutation runs: a separate test project, or exclude-test-classes"));
        }

        if (packages.Keys.Where(IsIntegrationPackage).ToList() is { Count: > 0 } heavy)
        {
            found.Add(new(DoctorLevel.Note,
                $"integration-test packages ({string.Join(", ", heavy.Order(StringComparer.OrdinalIgnoreCase))}): fine "
                + "in their own tests, but each test that uses them costs its start-up again for every mutant it covers",
                Fix: "keep heavy integration tests out of mutation runs: a separate test project, or exclude-test-classes"));
        }

        if (Pkg("Microsoft.Extensions.TimeProvider.Testing") is not null)
        {
            found.Add(Pkg("Mutato.Testing") is null
                ? new(DoctorLevel.Note,
                    "FakeTimeProvider in use: time-based mutants can hang a fake-clock test until the deadline",
                    Fix: "mutato init --hooks, then wrap the clock in MutationTimeGuard.Wrap (see Cooperative hooks)")
                : new(DoctorLevel.Ok, "FakeTimeProvider with Mutato.Testing: the cooperative hooks can guard the clock"));
        }

        return found;
    }

    /// <summary>The first Verify with assert-only and fail-fast modes (VerifyTests/Verify#2041).</summary>
    internal static readonly Version VerifyModesFloor = new(33, 9, 0);

    // Verify 33 adopted the Open Source Maintenance Fee: an upgrade across it stops the build (SC021) until the
    // project declares a license property, so the advice to upgrade says so.
    private static string MaintenanceFee(Version from) => from.Major < 33
        ? " (from 33, Verify's build asks for a license property, its Open Source Maintenance Fee; error SC021 lists "
          + "the options)"
        : "";

    // Verify's own reading of its mode variables: true, 1, yes or on, any case.
    private static bool IsTruthy(string? value) =>
        value?.Trim().ToLowerInvariant() is "true" or "1" or "yes" or "on";

    /// <summary>Whether the packages hold a test framework <see cref="PackageFindings"/> knows.</summary>
    public static bool HasTestFramework(IReadOnlyDictionary<string, Version> packages) =>
        FrameworkPackages.Any(packages.ContainsKey);

    static readonly string[] FrameworkPackages =
    [
        "xunit.v3.extensibility.core", "xunit.v3.core", "xunit.v3", "xunit.extensibility.core", "xunit.core", "NUnit",
        "MSTest.TestFramework", "TUnit.Core", "TUnit.Engine", "TUnit",
    ];

    static bool IsBrowserPackage(string id) =>
        id.StartsWith("Microsoft.Playwright", StringComparison.OrdinalIgnoreCase)
        || id.StartsWith("Selenium.WebDriver", StringComparison.OrdinalIgnoreCase)
        || id.Equals("PuppeteerSharp", StringComparison.OrdinalIgnoreCase);

    static bool IsIntegrationPackage(string id) =>
        id.Equals("Testcontainers", StringComparison.OrdinalIgnoreCase)
        || id.StartsWith("Testcontainers.", StringComparison.OrdinalIgnoreCase)
        || id.Equals("Docker.DotNet", StringComparison.OrdinalIgnoreCase)
        || id.Equals("Microsoft.AspNetCore.Mvc.Testing", StringComparison.OrdinalIgnoreCase)
        || id.StartsWith("Aspire.Hosting.Testing", StringComparison.OrdinalIgnoreCase);

    /// <summary>A pattern in test code that tends to cost a mutation run time or determinism, with the advice it
    /// earns.</summary>
    internal sealed record CodePattern(string Name, DoctorLevel Level, Regex Regex, string Why, string Fix);

    // Line-based and syntax-blind on purpose: the same patterns read C# and F#, and a false hit costs a reader a glance.
    // Comment lines are skipped (SourceFindings).
    internal static readonly CodePattern[] CodePatterns =
    [
        new("Thread.Sleep", DoctorLevel.Warn, new(@"\bThread\.Sleep\b"),
            "a fixed sleep: every run of the test pays it in full, under every mutant that the test covers",
            "wait on a signal (TaskCompletionSource, SemaphoreSlim, a channel) or advance a fake clock (FakeTimeProvider)"),
        new("Task.Delay", DoctorLevel.Warn, new(@"\bTask\.Delay\b"),
            "a fixed delay or a poll loop: it waits the same whether the code is done or not, and a mutant that "
            + "slows the code turns it into a flaky timeout",
            "await the completion itself (a TaskCompletionSource the code completes, WaitAsync on a token), or advance a fake clock (FakeTimeProvider)"),
        new("spin wait", DoctorLevel.Warn,
            new(@"\bSpinWait\.SpinUntil\s*\(|\bThread\.SpinWait\s*\(|\bwhile\s*\([^)]*\)\s*(;|\{\s*\})"),
            "busy-waiting burns a core: under mutation testing several workers do it at once, and the CPU starvation "
            + "turns into noise and timeouts",
            "block on a signal instead (ManualResetEventSlim.Wait, SemaphoreSlim.WaitAsync, a TaskCompletionSource)"),
        new("disk writes", DoctorLevel.Note,
            new(
                @"\bFile\.(Write|Create|Append|Copy|Move|Delete|Replace)\w*\s*\(|\bDirectory\.(CreateDirectory|Delete|Move)\s*\(|\bPath\.GetTemp(Path|FileName)\s*\(|\bnew\s+FileStream\s*\("),
            "file-system access is slower than memory, and tests that run in parallel workers collide on shared paths",
            "keep test data in memory (MemoryStream, an in-memory IFileSystem), or give each test its own unique folder"),
        new("Process.Start", DoctorLevel.Warn, new(@"\bProcess\.Start\s*\("),
            "starting a process per test costs hundreds of milliseconds, paid again for every mutant the test covers",
            "test the code in process; keep process-level tests out of mutation runs"),
        new("real network", DoctorLevel.Note, new(
            @"\bnew\s+HttpClient\s*\(\s*\)|\bnew\s+(TcpClient|TcpListener|Socket)\s*\("),
            "real network calls are slow and depend on the machine they run on",
            "use an in-memory handler (a stub HttpMessageHandler, TestServer) and keep real network tests out of mutation runs"),
    ];

    /// <summary>The findings for one test project's source files (path → text), each pattern with up to
    /// <paramref name="examples"/> places it was seen. Paths are given as the caller wants them printed.</summary>
    public static List<DoctorFinding> SourceFindings(IEnumerable<(string Path, string Text)> files, int examples = 3)
    {
        var hits = CodePatterns.ToDictionary(p => p, _ => new List<string>());
        var categories = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var tokenUses = 0;
        foreach (var (path, text) in files)
        {
            var lines = text.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                var trimmed = line.TrimStart();
                if (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith(
                        "*",
                        StringComparison.Ordinal)
                    || trimmed.StartsWith("(*", StringComparison.Ordinal))
                {
                    continue;
                }
                foreach (var p in CodePatterns)
                {
                    if (p.Regex.IsMatch(line))
                    {
                        hits[p].Add($"{path}:{i + 1}");
                    }
                }
                foreach (Match m in CategoryAttribute.Matches(line))
                {
                    var name = m.Groups["name"].Value;
                    categories[name] = categories.GetValueOrDefault(name) + 1;
                }
                tokenUses += TestToken.Matches(line).Count;
            }
        }

        var found = new List<DoctorFinding>();
        foreach (var (p, at) in hits.Where(h => h.Value.Count > 0))
        {
            found.Add(new(p.Level, $"{p.Name} ×{at.Count}: {p.Why}", p.Fix, [.. at.Take(examples)]));
        }

        var waits = hits.Where(h => h.Key.Name is "Thread.Sleep" or "Task.Delay" or "spin wait").Sum(
            h => h.Value.Count);
        if (waits > 0 && tokenUses == 0)
        {
            found.Add(new(DoctorLevel.Note,
                "no test cancellation token in use: a test stalled by a mutant runs to its deadline, and a test that "
                + "ignores cancellation costs its worker a restart",
                "flow the framework's token (TestContext.Current.CancellationToken, a TUnit CancellationToken parameter, "
                + "TestContext.CurrentContext.CancellationToken, TestContext.CancellationTokenSource.Token) into waits"));
        }

        if (categories.Count > 0)
        {
            found.Add(new(DoctorLevel.Note,
                $"test categories in use ({string.Join(", ", categories.Take(6).Select(c => $"{c.Key} ×{c.Value}"))}"
                + (categories.Count > 6 ? ", …" : "") + "): mutato selects tests by class, not by category",
                "keep slow categories in classes you can name in exclude-test-classes, or in a test project of their own"));
        }
        return found;
    }

    // [Trait("Category", "Slow")], [Category("Slow")], [TestCategory("Slow")], [Category "Slow"] (F#).
    static readonly Regex CategoryAttribute = new(
        @"\[<?\s*(?:Trait\s*\(\s*""Category""\s*,\s*|Category\s*\(?\s*|TestCategory\s*\(\s*)""(?<name>[^""]+)""");

    static readonly Regex TestToken = new(
        @"\bTestContext\.Current\.CancellationToken\b|\bTestContext\.CurrentContext\.CancellationToken\b"
        + @"|\bCancellationTokenSource\.Token\b|\bMutationTesting\.CancellationToken\b|\bCancellationToken\s+\w+\s*[,)]");

    /// <summary>A test this slow costs a mutation run its time again for every mutant it covers; past the default
    /// per-mutant ceiling (10 s) it also raises that ceiling for every mutant it covers.</summary>
    internal const double SlowTestMs = 1000;

    /// <summary>Past this many seconds of coverage pass, a suite that keeps less than <see cref="WaitingCores"/>
    /// busy is mostly waiting rather than computing.</summary>
    internal const double WaitingWallMs = 5000;

    internal const double WaitingCores = 0.5;

    /// <summary>The findings for one suite's unmutated coverage pass: slow tests and the classes that hold them, a
    /// suite that mostly waits, state that leaks between runs, and memory.</summary>
    public static List<DoctorFinding> RunFindings(BaselineDigest d, int examples = 5)
    {
        var found = new List<DoctorFinding>();
        var cores = d.WallMs > 0 ? d.Cpu.TotalMilliseconds / d.WallMs : 0;
        found.Add(new(DoctorLevel.Ok,
            $"{d.Passed:N0} passed{(d.Failed > 0 ? $", {d.Failed:N0} failed" : "")} in {d.WallMs / 1000:F1} s, "
            + $"{cores:F2} core(s) busy" + (d.PeakBytes > 0
                ? $", peak {d.PeakBytes / (1024.0 * 1024 * 1024):F1} GB"
                : "")));

        if (d.Failed > 0)
        {
            found.Add(new(DoctorLevel.Problem,
                "the unmutated suite is red under mutato: no mutant can be scored against it",
                "fix or exclude the failing tests (listed above); if `dotnet test` is green, the difference is worth a bug report"));
        }

        if (d.Idempotent == false)
        {
            found.Add(new(DoctorLevel.Problem,
                "a second unmutated run in the same process failed tests the first one passed: the tests share state that "
                + "carries over between runs, and mutato reruns them in long-lived workers",
                "reset the shared state (static caches, singletons, files) per test, or exclude those classes (named above)"));
        }

        var measured = d.Cases.Sum(c => c.Ms);
        var slow = d.Cases.Where(c => c.Ms >= SlowTestMs).OrderByDescending(c => c.Ms).ToList();
        if (slow.Count > 0)
        {
            var share = measured > 0 ? slow.Sum(c => c.Ms) / measured : 0;
            var classes = slow.Where(c => c.Class is not null)
                .GroupBy(c => c.Class!, StringComparer.Ordinal)
                .OrderByDescending(g => g.Sum(c => c.Ms))
                .Select(g => g.Key)
                .Take(examples)
                .ToList();
            found.Add(new(DoctorLevel.Warn,
                $"{slow.Count:N0} test(s) take over {SlowTestMs / 1000:F0} s each, {share:P0} of the suite's measured time: "
                + "each costs that again for every mutant it covers",
                classes.Count > 0
                    ? "make them faster, or keep them out of mutation runs in .mutato/config.json: \"exclude-test-classes\": ["
                    + string.Join(", ", classes.Select(c => $"\"{c}\"")) + "]"
                    : "make them faster, or keep them out of mutation runs (exclude-test-classes)",
                [.. slow.Take(examples).Select(c => $"{c.Ms / 1000,6:F1} s  {c.Name}")]));
        }

        if (d.WallMs >= WaitingWallMs && cores < WaitingCores)
        {
            found.Add(new(DoctorLevel.Warn,
                $"the suite mostly waits: {cores:F2} core(s) busy over {d.WallMs / 1000:F0} s. Sleeps, fixed delays, "
                + "timeouts and I/O cost wall time without doing work",
                "replace fixed waits with signals or a fake clock (see the source findings above)"));
        }

        if (d.PeakBytes >= 2L * 1024 * 1024 * 1024)
        {
            found.Add(new(DoctorLevel.Note,
                $"one test process peaked at {d.PeakBytes / (1024.0 * 1024 * 1024):F1} GB: mutato runs fewer workers at "
                + "once so they fit in memory"));
        }
        return found;
    }

    /// <summary>A version as a package spells it: no trailing .0 revision.</summary>
    internal static string V(Version v) => v.Revision > 0
        ? v.ToString(4)
        : v.Build >= 0 ? v.ToString(3) : v.ToString(2);
}

/// <summary>One test case's time in the coverage pass, as the reports name it.</summary>
internal sealed record CaseTime(string Name, string? Class, double Ms);

/// <summary>A suite's coverage pass in brief (`mutato doctor --run`): what ran, what it cost, each case's time, and
/// whether a second unmutated run agreed (null when no second run was made, or the host can't make one).</summary>
internal sealed record BaselineDigest(
    string Suite,
    int Passed,
    int Failed,
    double WallMs,
    TimeSpan Cpu,
    long PeakBytes,
    IReadOnlyList<CaseTime> Cases,
    bool? Idempotent);
