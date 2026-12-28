namespace Mutato.Cli;

/// <summary>Per-host capabilities the orchestrator needs on ITS side of the process seam —
/// exposed as data so the parent never re-branches on the host string.</summary>
/// <param name="Name">The canonical host string (aliases keep their spelling).</param>
/// <param name="ColdViaWorker">The cold one-shot routes through a mutato cold worker
/// (<see cref="HostFactory.RunColdAsync"/>, which runs <see cref="ColdOneShot"/>) rather than a bare
/// `dotnet exec tests.dll`, so it bails at the first failure and honours MUTANT_STALL_MS.</param>
/// <param name="UsesMtpPlatform">The warm host drives Microsoft.Testing.Platform in-process
/// (directly, or as the tunit fallback) — subject to the MTP 2.x floor gate.</param>
/// <param name="RequiresVsTestAdapters">The warm host needs *TestAdapter.dll files beside
/// the tests to exist at all.</param>
/// <param name="StartsInCopies">Each test process starts from its own copy of the tests' output folder: the
/// host's uids name a case the same way from any folder. The MTP host's are the framework's own, which can hash the
/// assembly's path, and it lists no cases before a run to key them by, so its processes share the build output.</param>
internal sealed record TestHostInfo(string Name, bool ColdViaWorker,
    bool UsesMtpPlatform, bool RequiresVsTestAdapters, bool StartsInCopies = true);

/// <summary>
/// The single module that knows the host strings: the auto-selection precedence ladder, the
/// capability table, and the warm/cold factories. Both sides of the process seam consult it —
/// the orchestrator for gating and the cold recipe, the worker for building the actual host —
/// so the selection rule cannot drift between parent and child.
/// </summary>
internal static class TestHostRegistry
{
    /// <summary>Every value `--host` accepts.</summary>
    public static readonly string[] KnownHosts = {
        "xunit",
        "xunit2",
        "mtp",
        "tunit",
        "nunit",
        "mstest",
        "vstest"
    };

    /// <summary>The oldest nunit.framework the in-process NUnit host drives; older suites take the VSTest host.</summary>
    public static readonly Version NUnitFloor = new(3, 14);

    internal static readonly Version MSTestMtpFloor = new(2, 3, 1);

    public static bool IsKnown(string host) => KnownHosts.Contains(host);

    /// <summary>Old --host spellings still accepted, each with the host it now names: <c>tunit-runner</c> was the
    /// TUnit host's name while a second TUnit host existed.</summary>
    public static readonly IReadOnlyDictionary<string, string> HostAliases = new Dictionary<string, string>
    {
        ["tunit-runner"] = "tunit",
    };

    /// <summary>The canonical spelling of a --host value; anything not an alias passes through for the gate to judge.</summary>
    public static string Canonical(string host) => HostAliases.GetValueOrDefault(host, host);

    /// <summary>The effective host: an explicit choice wins verbatim (validated at the CLI
    /// gate — see GateHost), otherwise auto-selection: the in-process TUnit host first for TUnit (TUnit's
    /// own engine without an MTP application per run; MTP when it can't bind the suite's TUnit), then xUnit v3's
    /// native runner (battle-tested, cancels cooperatively), then the MTP host for xunit.v3.mtp-v*, the in-process
    /// NUnit host for NUnit 3.14 and later,
    /// and LAST the in-process VSTest adapter host for
    /// everything the others can't touch (xUnit v2, older NUnit, classic MSTest). A bare
    /// Microsoft.Testing.Platform.dll with no bindable shim and no VSTest adapter still
    /// routes to mtp, so FrameworkShim.Detect can name what's missing.</summary>
    public static string Resolve(string testDir, string? explicitHost, string? testDll = null)
    {
        if ((explicitHost is null or "mtp") && IsNativeMSTest(testDll))
        {
            return explicitHost is null && !MtpCanServeMSTest(testDir) && AdapterFiles(testDir).Length > 0
                ? "vstest"
                : "mstest";
        }

        if (explicitHost is not null)
        {
            return explicitHost;
        }

        // TUnit first: only a TUnit test project deploys its engine, while xunit.v3.core can arrive beside TUnit
        // tests as any referenced library's dependency (mutato's own Cli.Tests reaches it through Mutato.Cli), and
        // the xUnit host would then discover none of the suite's tests.
        if (IsTUnitSuite(testDir))
        {
            // The engine itself, so hooks, injection and conditional skips run and verdicts are TUnit's.
            return "tunit";
        }

        // The in-process xUnit host has a driver per major, and a suite on any other major can use neither: a driver
        // built for another major discovers nothing. Such a suite deploys xunit.v3.mtp-v2.dll and takes the
        // MTP host one rung down.
        if (File.Exists(Path.Combine(testDir, "xunit.v3.core.dll")) && XunitHostCanServe(testDir))
        {
            return "xunit";
        }

        if (File.Exists(Path.Combine(testDir, "xunit.v3.mtp-v2.dll"))
            || File.Exists(Path.Combine(testDir, "xunit.v3.mtp-v1.dll")))
        {
            return "mtp";
        }

        if (NUnitCanServe(testDir))
        {
            return "nunit";
        }

        if (Xunit2CanServe(testDir, testDll))
        {
            return "xunit2";
        }

        return AdapterFiles(testDir).Length > 0 ? "vstest" : "mtp";
    }

    internal static bool IsNativeMSTest(string? testDll) =>
        testDll is not null && AssemblyAttributes.MSTestRegistrationOf(testDll) == MSTestRegistration.Hook;

    /// <summary>The app calls <c>AddMSTest</c> itself: its assembly list is the app's own code, which no host here
    /// runs, so any of them would score a different set of tests than the app's own runner does.</summary>
    internal static bool IsCustomMSTestRegistration(string? testDll) =>
        testDll is not null && AssemblyAttributes.MSTestRegistrationOf(testDll) == MSTestRegistration.Custom;

    internal static Version? DeployedMtp(string testDir) => ReadVersion(testDir, "Microsoft.Testing.Platform");

    internal static bool MtpCanServeMSTest(string testDir) =>
        DeployedMtp(testDir) is { Major: 2 } version && version >= MSTestMtpFloor;

    /// <summary>Whether the in-process NUnit host can take the suite beside the tests: an nunit.framework at or
    /// above <see cref="NUnitFloor"/>, and no VSTest adapter for another framework (a project that mixes NUnit
    /// with, say, MSTest keeps the VSTest host, which runs both).</summary>
    public static bool NUnitCanServe(string testDir) =>
        DeployedNUnit(testDir) is { } v && v >= NUnitFloor
        && AdapterFiles(testDir).All(f => Path.GetFileName(f).StartsWith("NUnit", StringComparison.OrdinalIgnoreCase));

    /// <summary>The nunit.framework deployed beside the tests, or null (absent, or not a readable assembly).</summary>
    public static Version? DeployedNUnit(string testDir) => ReadVersion(testDir, "nunit.framework");

    /// <summary>Whether the in-process xUnit v2 host can take the suite beside the tests: both
    /// <c>xunit.execution.dotnet.dll</c> and <c>xunit.abstractions.dll</c> deployed, no VSTest adapter for another
    /// framework, and no custom <c>[assembly: Xunit.TestFramework(...)]</c> attribute.</summary>
    public static bool Xunit2CanServe(string testDir, string? testDll = null) =>
        File.Exists(Path.Combine(testDir, "xunit.execution.dotnet.dll"))
        && File.Exists(Path.Combine(testDir, "xunit.abstractions.dll"))
        && AdapterFiles(testDir).All(f => Path.GetFileName(f).StartsWith("xunit.", StringComparison.OrdinalIgnoreCase))
        && (testDll is null || !AssemblyAttributes.HasXunitV2CustomFramework(testDll));

    /// <summary>The xunit.execution.dotnet deployed beside the tests, or null.</summary>
    public static Version? DeployedXunitV2(string testDir) => ReadVersion(testDir, "xunit.execution.dotnet");

    /// <summary>Whether the isolated MTP host can take an xUnit v3 suite: the MTP 2 adapter (xunit.v3.mtp-v2)
    /// beside the tests, on an MTP at or above the 2.x floor HostGate enforces (an unreadable MTP is not one).
    /// The v1 adapter is built against MTP 1.x, whose registration types 2.x moved, so it does not count even
    /// beside an MTP 2.</summary>
    public static bool MtpCanServeXunit(string testDir) =>
        File.Exists(Path.Combine(testDir, "xunit.v3.mtp-v2.dll"))
        && ReadVersion(testDir, "Microsoft.Testing.Platform") is { Major: >= 2 };

    /// <summary>The xunit.v3.core deployed beside the tests — null when absent, or when the file
    /// is not a readable assembly (an empty marker).</summary>
    public static Version? DeployedXunitV3Core(string testDir) => ReadXunitV3Core(testDir);

    private static Version? ReadXunitV3Core(string dir) => ReadVersion(dir, "xunit.v3.core");

    /// <summary>The assembly version of <paramref name="name"/>.dll in <paramref name="dir"/> — null when
    /// absent or not a readable assembly (an empty marker).</summary>
    private static Version? ReadVersion(string dir, string name)
    {
        var dll = Path.Combine(dir, name + ".dll");
        try
        {
            return File.Exists(dll) ? System.Reflection.AssemblyName.GetAssemblyName(dll).Version : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The in-process xUnit host's driver for a suite deploying this xunit.v3.core, by major: each is the same
    /// source compiled against that major's oldest release. Null for a major neither serves. An unreadable marker gets
    /// the 3.x driver: it is not evidence of a skew, and the zero-test gate still stands behind this one.</summary>
    public static string? XunitDriverFor(Version? deployed) => deployed?.Major switch
    {
        null or 3 => "Mutato.Xunit3Driver",
        4 => "Mutato.XunitDriver",
        _ => null,
    };

    /// <summary>The majors <see cref="XunitDriverFor"/> serves, for messages.</summary>
    public const string XunitDriverMajors = "3.x and 4.x";

    /// <summary>Whether the in-process xUnit host can take the suite beside the tests: a driver for its major, and the
    /// xunit.v3.runner.common the driver binds (the suite's own copy; mutato ships none).</summary>
    public static bool XunitHostCanServe(string testDir)
    {
        var deployed = DeployedXunitV3Core(testDir);
        return XunitDriverFor(deployed) is not null
            && (deployed is null || File.Exists(Path.Combine(testDir, "xunit.v3.runner.common.dll")));
    }

    public static TestHostInfo Info(string host) => host switch
    {
        "xunit" => new TestHostInfo(
            host,
            ColdViaWorker: true,
            UsesMtpPlatform: false,
            RequiresVsTestAdapters: false),
        "xunit2" => new TestHostInfo(
            host,
            ColdViaWorker: true,
            UsesMtpPlatform: false,
            RequiresVsTestAdapters: false),
        "nunit" => new TestHostInfo(
            host,
            ColdViaWorker: true,
            UsesMtpPlatform: false,
            RequiresVsTestAdapters: false),
        "vstest" => new TestHostInfo(
            host,
            ColdViaWorker: true,
            UsesMtpPlatform: false,
            RequiresVsTestAdapters: true),
        "mstest" => new TestHostInfo(
            host,
            ColdViaWorker: true,
            UsesMtpPlatform: true,
            RequiresVsTestAdapters: false,
            StartsInCopies: false),
        "mtp" or "tunit" =>
            new TestHostInfo(
                host,
                ColdViaWorker: false,
                UsesMtpPlatform: true,
                RequiresVsTestAdapters: false,
                StartsInCopies: host != "mtp"),
        _ => throw new InvalidOperationException(
                $"unknown host '{host}' (expected one of: {string.Join(", ", KnownHosts)})"),
    };

    /// <summary>The *TestAdapter.dll files beside the tests, in name order — the VSTest host's marker and
    /// its load list (xunit.runner.visualstudio.testadapter.dll, NUnit3.TestAdapter.dll,
    /// Microsoft.VisualStudio.TestPlatform.MSTest.TestAdapter.dll, MSTest.TestAdapter.dll, ...). The name must
    /// END in TestAdapter.dll, VSTest's own rule: a name that only contains it is MSTest's
    /// MSTestAdapter.PlatformServices*.dll, a dependency the adapter resolves itself, and loading it ahead of the
    /// adapter crashes MSTest 2.x discovery. Name order, because directory order changes as the build
    /// rewrites the output dir, and the load order must not change with it.</summary>
    public static string[] AdapterFiles(string testDir) =>
        Directory.Exists(testDir)
            ? Directory.GetFiles(testDir, "*.dll")
                .Where(f => Path.GetFileName(f).EndsWith("testadapter.dll", StringComparison.OrdinalIgnoreCase))
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : Array.Empty<string>();

    /// <summary>VSTest adapters, by package and assembly name, that run the tests in a child process of their own:
    /// Fixie's starts the test assembly with `dotnet tests.dll` and reads the results back over a named pipe. mutato's
    /// coverage and mutant switch live in the process that loads the adapter, so they never see one of its tests run,
    /// and every mutant would score NoCoverage behind a green baseline.</summary>
    public static readonly IReadOnlyList<string> OutOfProcessAdapters = ["Fixie.TestAdapter"];

    /// <summary>Whether <paramref name="name"/> (a package, or an assembly without .dll) is one of
    /// <see cref="OutOfProcessAdapters"/>.</summary>
    public static bool IsOutOfProcessAdapter(string name) =>
        OutOfProcessAdapters.Contains(name.Trim(), StringComparer.OrdinalIgnoreCase);

    /// <summary>The out-of-process adapter beside the tests (<see cref="OutOfProcessAdapters"/>), or null.</summary>
    public static string? OutOfProcessAdapterIn(string testDir) => AdapterFiles(testDir)
        .Select(Path.GetFileNameWithoutExtension)
        .FirstOrDefault(n => IsOutOfProcessAdapter(n!));

    /// <summary>The refusal for a suite on an out-of-process adapter, as lines: what it does and why mutato can't run
    /// it, then what to do. The first line's words before " — " are its reason in a few words.</summary>
    /// <param name="suite">The suite's project, when the refusal comes before the build; null beside its tests.</param>
    public static string[] OutOfProcessRefusal(string adapter, string? suite = null) =>
    [
        (suite is null
            ? $"unsupported: {adapter} runs the tests out of process — "
            : $"unsupported: {Path.GetFileName(suite)} runs its tests through {adapter}, out of process — ")
        + "it starts the test assembly as a child process of its own and reads the results back, so mutato's coverage "
        + "and mutant switch never see a test run, and every mutant would score NoCoverage behind a green baseline.",
        "  Fix: mutato runs tests in the process that loads them: through Microsoft.Testing.Platform (TUnit, xUnit v3, "
        + "MSTest, NUnit), xUnit v3's native runner, NUnit 3.14 or later, or the VSTest adapters of xUnit v2, NUnit and "
        + "MSTest. Mutate this code with a suite on one of those.",
    ];

    /// <summary>The filter for a bare cold `dotnet exec tests.dll` that runs exactly
    /// <paramref name="selection"/>, spelled for whatever runner that exec invokes, and naming the classes and methods it
    /// resolved to among <paramref name="tests"/> rather than passing its patterns on (see
    /// <see cref="TestSelection"/>). Passing xUnit's native `-class` to an MTP assembly (TUnit, or xUnit v3 built
    /// for MTP) makes it reject the option and exit non-zero, scoring the mutant Killed spuriously; an unknown
    /// runner gets nothing, which the run refuses before it starts (<see cref="ColdExecCanFilter"/>). A filter too long
    /// for a command line (<see cref="MaxArgumentBytes"/>, <see cref="MaxFilterBytes"/>) is refused too, as the exec
    /// would fail to start on every cold mutant.</summary>
    public static string[] ColdExecFilterArgs(string testDir, TestSelection selection, TestCandidates tests)
    {
        var args = ColdExecFilterSpelling(testDir, selection, tests);
        var longest = args.Length == 0 ? 0 : args.Max(System.Text.Encoding.UTF8.GetByteCount);
        var total = args.Sum(a => System.Text.Encoding.UTF8.GetByteCount(a) + 1);
        if (longest > MaxArgumentBytes || total > MaxFilterBytes)
        {
            throw new InvalidOperationException(
                $"{selection.Describe()} can't be passed to the cold runs: they name the test classes it resolves to on the "
                + $"test runner's command line, here {total:N0} bytes"
                + (longest > MaxArgumentBytes
                    ? $" in one argument, over the {MaxArgumentBytes:N0} an argument can hold"
                    : $", over the {MaxFilterBytes:N0} mutato allows them")
                + ". Select fewer classes, or leave fewer out: the filter names whichever side is shorter");
        }

        return args;
    }

    /// <summary>The longest argument a cold exec is given: Linux's MAX_ARG_STRLEN (32 pages), less the string's
    /// terminating NUL. A longer one fails the process start with E2BIG.</summary>
    public const int MaxArgumentBytes = 128 * 1024 - 1;

    /// <summary>The most the filter may add to a cold exec's command line, NULs counted: half of macOS's ARG_MAX
    /// (1 MiB, the tightest of the platforms), which the environment and the rest of the command share.</summary>
    public const int MaxFilterBytes = 512 * 1024;

    private static string[] ColdExecFilterSpelling(string testDir, TestSelection selection, TestCandidates tests)
    {
        // TUnit first, as in Resolve: its engine means a TUnit entry point, while xunit.v3.core beside it is some
        // reference's dependency (mutato's own Cli.Tests), and TUnit rejects xUnit's `-class`.
        if (IsTUnitSuite(testDir))
        {
            return ["--treenode-filter", selection.TUnitTreeFilter(tests)];
        }

        // Then xUnit v3: even with an mtp-v2 adapter deployed, `dotnet exec tests.dll`
        // enters xunit's native in-proc console runner, which takes `-class` and REJECTS
        // `--filter-class` (exits non-zero -> every cold mutant scored Killed spuriously).
        // The mtp flavour only drives under an MTP host.
        if (File.Exists(Path.Combine(testDir, "xunit.v3.core.dll")))
        {
            return selection.XunitArgs(tests, DeployedXunitV3Core(testDir));
        }

        return []; // unknown runner: don't risk an unrecognized option
    }

    /// <summary>Whether TUnit's engine is beside the tests. Only a TUnit test project deploys it, so it wins over every
    /// other framework's marker, which a referenced library can bring along (Cli.Tests carries xunit.v3.core and
    /// xunit.v3.mtp-v1 through Mutato.Cli).</summary>
    public static bool IsTUnitSuite(string testDir) => File.Exists(Path.Combine(testDir, "TUnit.Engine.dll"));

    /// <summary>The MTP host's spelling of <paramref name="selection"/> for a full pass, in the framework
    /// <c>FrameworkShim.Detect</c> picks from the same markers: xUnit's <c>--filter-class</c> /
    /// <c>--filter-not-class</c>, or TUnit's tree filter, over the exact classes the selection resolved to among
    /// <paramref name="tests"/>.</summary>
    public static string[] MtpFilterArgs(string testDir, TestSelection selection, TestCandidates tests)
    {
        if (IsTUnitSuite(testDir))
        {
            return ["--treenode-filter", selection.TUnitTreeFilter(tests)];
        }

        if (File.Exists(Path.Combine(testDir, "xunit.v3.mtp-v2.dll"))
            || File.Exists(Path.Combine(testDir, "xunit.v3.mtp-v1.dll")))
        {
            return selection.XunitMtpArgs(tests);
        }

        throw new InvalidOperationException(
            $"{selection.Describe()}: the MTP host found no framework beside the tests whose class filter it knows");
    }

    /// <summary>Whether a bare cold exec over this directory can be told which tests to run.</summary>
    public static bool ColdExecCanFilter(string testDir) =>
        IsTUnitSuite(testDir) || File.Exists(Path.Combine(testDir, "xunit.v3.core.dll"));

    /// <summary>Fail-fast args for a bare cold `dotnet exec tests.dll` — the cold half of
    /// bail-on-first-failure, and on a hang-free suite the difference between paying one WHOLE
    /// suite per cold mutant and paying only as far as its first failing test.
    /// <para>
    /// Safe because a cold one-shot is scored on its EXIT CODE alone (see <see cref="ColdVerdict"/>):
    /// stopping early cannot change a kill into a survivor — the session still ends non-zero — and a
    /// genuine survivor has no failure to stop at, so it runs the whole suite either way.
    /// </para>
    /// Spelled per runner, and conservative in exactly the way
    /// <see cref="ColdExecFilterArgs"/> is: an option the runner does not recognise makes it exit
    /// non-zero, which would score every cold mutant Killed spuriously. Silence beats a guess.</summary>
    public static string[] ColdExecBailArgs(string testDir)
    {
        // TUnit first, mirroring ColdExecFilterArgs: TUnit's own "cancel the test run after the first test
        // failure" — the same option the warm TUnit shim passes (TUnitShim.FailFastArgs), verified accepted by a
        // bare exec on 1.66.
        if (IsTUnitSuite(testDir))
        {
            return ["--fail-fast"];
        }

        // xUnit v3: a bare exec enters xunit's native console runner, whose spelling for this differs from MTP's
        // and is not verified here. No option until it is, and none for an unknown runner either.
        return [];
    }
}
