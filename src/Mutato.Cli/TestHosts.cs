namespace Mutato.Cli;

/// <summary>A suite assembly (<paramref name="Consumer"/>) built against <paramref name="Shadowed"/>
/// <paramref name="Wants"/> and granted its internals, where mutato's worker binds its own copy at
/// <paramref name="Gets"/> instead (#565). See <see cref="TestHostRegistry.ShadowedInternals(string)"/>.</summary>
internal sealed record ShadowSplit(string Consumer, string Shadowed, Version Wants, Version Gets);

/// <summary>Per-host capabilities the orchestrator needs on ITS side of the process seam —
/// exposed as data so the parent never re-branches on the host string.</summary>
/// <param name="Name">The canonical host string (aliases keep their spelling).</param>
/// <param name="ColdViaWorker">The cold one-shot routes through a mutato cold worker
/// (<see cref="TestHostRegistry.RunColdAsync"/>, which runs <see cref="ColdOneShot"/>) rather than a bare
/// `dotnet exec tests.dll`, so it bails at the first failure and honours MUTANT_STALL_MS.</param>
/// <param name="UsesMtpPlatform">The warm host drives Microsoft.Testing.Platform in-process
/// (directly, or as the tunit fallback) — subject to the MTP 2.x floor gate.</param>
/// <param name="RequiresVsTestAdapters">The warm host needs *TestAdapter.dll files beside
/// the tests to exist at all.</param>
internal sealed record TestHostInfo(string Name, bool ColdViaWorker,
    bool UsesMtpPlatform, bool RequiresVsTestAdapters);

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
        "mtp",
        "tunit",
        "nunit",
        "vstest"
    };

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
    /// native runner (battle-tested, cancels cooperatively), then the MTP host for xunit.v3.mtp-v*, the in-process NUnit host for NUnit 3.14 and later (#663),
    /// and LAST the in-process VSTest adapter host for
    /// everything the others can't touch (xUnit v2, older NUnit, classic MSTest). A bare
    /// Microsoft.Testing.Platform.dll with no bindable shim and no VSTest adapter still
    /// routes to mtp, so FrameworkShim.Detect can name what's missing.</summary>
    public static string Resolve(string testDir, string? explicitHost)
    {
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

        // The in-process xUnit host comes in two builds, and a suite on any other MAJOR can use
        // neither: a second xunit.v3.core beside the host's own discovers nothing (#363). Such a
        // suite deploys xunit.v3.mtp-v2.dll and takes the MTP host one rung down.
        if (File.Exists(Path.Combine(testDir, "xunit.v3.core.dll")) && XunitV3HostCanServe(testDir))
        {
            // The 3.x host runs the suite in the worker's default load context, where mutato's own copy of
            // an assembly it also deploys wins the bind. A suite assembly that reaches into the internals of
            // ANOTHER version of one then calls methods that are not there (#565: Roslyn scripting). The
            // isolated MTP host binds the suite's own copy; the 4.x driver already runs isolated.
            return !UsesXunitDriver(DeployedXunitV3Core(testDir)) && MtpCanServeXunit(testDir)
                && ShadowedInternals(testDir) is not null
                ? "mtp"
                : "xunit";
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

        return AdapterFiles(testDir).Length > 0 ? "vstest" : "mtp";
    }

    /// <summary>Whether the in-process NUnit host can take the suite beside the tests: an nunit.framework at or
    /// above <see cref="NUnitHost.Floor"/>, and no VSTest adapter for another framework (a project that mixes NUnit
    /// with, say, MSTest keeps the VSTest host, which runs both).</summary>
    public static bool NUnitCanServe(string testDir) =>
        DeployedNUnit(testDir) is { } v && v >= NUnitHost.Floor
        && AdapterFiles(testDir).All(f => Path.GetFileName(f).StartsWith("NUnit", StringComparison.OrdinalIgnoreCase));

    /// <summary>The nunit.framework deployed beside the tests, or null (absent, or not a readable assembly).</summary>
    public static Version? DeployedNUnit(string testDir) => ReadVersion(testDir, "nunit.framework");

    /// <summary>Whether the isolated MTP host can take an xUnit v3 suite: the MTP 2 adapter (xunit.v3.mtp-v2)
    /// beside the tests, on an MTP at or above the 2.x floor HostGate enforces (an unreadable MTP is not one).
    /// The v1 adapter is built against MTP 1.x, whose registration types 2.x moved, so it does not count even
    /// beside an MTP 2.</summary>
    public static bool MtpCanServeXunit(string testDir) =>
        File.Exists(Path.Combine(testDir, "xunit.v3.mtp-v2.dll"))
        && ReadVersion(testDir, "Microsoft.Testing.Platform") is { Major: >= 2 };

    private static readonly string MutatoBin = Path.GetDirectoryName(typeof(TestHostRegistry).Assembly.Location) ?? "";

    /// <summary>The first suite assembly (by file name) that reaches into the internals of an assembly
    /// mutato also deploys, built against a version other than mutato's — or null.
    /// <para>
    /// The in-process 3.x xUnit host runs the suite in the worker's default load context, whose trusted
    /// platform assemblies are mutato's own: there mutato's copy wins every bind of that name, whatever
    /// version the suite ships. A public API mostly rolls forward onto it. Internals do not: a family of
    /// assemblies that share them through InternalsVisibleTo (Roslyn's) is built and shipped as one, and
    /// half of it from the suite with half from mutato fails with MissingMethodException (#565, Pidgin's
    /// DocTest: the suite's Microsoft.CodeAnalysis.Scripting 4.12 on mutato's Microsoft.CodeAnalysis 5).
    /// </para>
    /// The families the xUnit host supplies or bypasses itself (xUnit, MTP, VSTest's object model, mutato's
    /// own) are not counted: the major-skew gate owns xUnit, and the others never run under it.</summary>
    internal static ShadowSplit? ShadowedInternals(string testDir) => ShadowedInternals(
        testDir,
        MutatoBin,
        OurAssemblies.Value);

    /// <summary>What mutato's own deployment would bind in a suite's place, by name, read once.</summary>
    private static readonly Lazy<Dictionary<string, Version>> OurAssemblies = new(() => Deployed(MutatoBin));

    private static Dictionary<string, Version> Deployed(string mutatoBin)
    {
        var ours = new Dictionary<string, Version>(StringComparer.OrdinalIgnoreCase);
        foreach (var dll in Directory.Exists(mutatoBin) ? Directory.GetFiles(mutatoBin, "*.dll") : [])
        {
            var name = Path.GetFileNameWithoutExtension(dll);
            if (!HostSuppliedFamily(name) && ReadVersion(mutatoBin, name) is { } v)
            {
                ours[name] = v;
            }
        }

        return ours;
    }

    private static ShadowSplit? ShadowedInternals(string testDir, string mutatoBin, Dictionary<string, Version> ours)
    {
        if (!Directory.Exists(testDir) || ours.Count == 0)
        {
            return null;
        }

        foreach (var dll in Directory.GetFiles(testDir, "*.dll").Order(StringComparer.Ordinal))
        {
            if (ours.ContainsKey(Path.GetFileNameWithoutExtension(dll)))
            {
                continue; // mutato's copy loads in its place, together with the rest of its family
            }

            foreach (var (consumer, shadowed, wants) in References(dll))
            {
                if (ours.TryGetValue(shadowed, out var gets) && wants != gets)
                {
                    var granting = File.Exists(Path.Combine(testDir, shadowed + ".dll"))
                        ? Path.Combine(testDir, shadowed + ".dll")
                        : Path.Combine(mutatoBin, shadowed + ".dll");
                    if (GrantsInternalsTo(granting, consumer))
                    {
                        return new ShadowSplit(consumer, shadowed, wants, gets);
                    }
                }
            }
        }

        return null;
    }

    private static bool HostSuppliedFamily(string name) =>
        name.StartsWith("xunit.", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Microsoft.Testing.", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Microsoft.TestPlatform.", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Microsoft.VisualStudio.TestPlatform.", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Mutato", StringComparison.OrdinalIgnoreCase);

    /// <summary>The assembly's own name and every assembly reference in its metadata; nothing for a file
    /// that is not a managed assembly (a native library, an empty marker).</summary>
    private static List<(string Consumer, string Shadowed, Version Wants)> References(string dll)
    {
        var refs = new List<(string, string, Version)>();
        try
        {
            using var pe = new System.Reflection.PortableExecutable.PEReader(File.OpenRead(dll));
            if (!pe.HasMetadata)
            {
                return refs;
            }

            var md = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
            if (!md.IsAssembly)
            {
                return refs;
            }

            var self = md.GetString(md.GetAssemblyDefinition().Name);
            foreach (var handle in md.AssemblyReferences)
            {
                var r = md.GetAssemblyReference(handle);
                refs.Add((self, md.GetString(r.Name), r.Version));
            }
        }
        catch (Exception e) when (e is BadImageFormatException or IOException or UnauthorizedAccessException) { }

        return refs;
    }

    /// <summary>Whether <paramref name="dll"/> carries [InternalsVisibleTo] naming <paramref name="consumer"/>.</summary>
    private static bool GrantsInternalsTo(string dll, string consumer) =>
        AssemblyAttributes.ReadStrings(dll, "InternalsVisibleToAttribute").Any(
            friend => string.Equals(friend.Split(',')[0].Trim(), consumer, StringComparison.OrdinalIgnoreCase));

    /// <summary>The xunit.v3.core the in-process host is BUILT against — read off mutato's own
    /// deployed copy (no xUnit type is touched, so nothing JITs xUnit in the parent). Null if
    /// the copy is not beside the entry assembly (a trimmed/single-file layout).</summary>
    public static Version? HostXunitV3Core
    {
        get;
    } = ReadXunitV3Core(Path.GetDirectoryName(typeof(TestHostRegistry).Assembly.Location) ?? "");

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

    /// <summary>The xunit.v3 major Mutato.XunitDriver is built against. It loads in a test-rooted
    /// context, so it needs the suite's own xunit.v3.core and runner.common beside the tests.</summary>
    public const int XunitDriverMajor = 4;

    /// <summary>Whether a suite deploying this xunit.v3.core runs on <see cref="XunitDriverHost"/>
    /// rather than the 3.x <see cref="XunitV3Host"/>.</summary>
    public static bool UsesXunitDriver(Version? deployed) => deployed?.Major == XunitDriverMajor;

    /// <summary>Whether an in-process xUnit v3 host can read a suite deploying
    /// <paramref name="deployed"/>: the driver's major, or the same major as
    /// <see cref="HostXunitV3Core"/>. When either side cannot be read the answer is YES — an
    /// unreadable marker is not evidence of a skew, and the #362 zero-test gate still stands
    /// behind this one.</summary>
    public static bool XunitV3HostCanBind(Version? deployed) =>
        deployed is null || HostXunitV3Core is null || deployed.Major == HostXunitV3Core.Major
        || UsesXunitDriver(deployed);

    /// <summary><see cref="XunitV3HostCanBind"/> for what is beside the tests, including the file the
    /// driver needs that a 3.x host would take from its own deployment.</summary>
    public static bool XunitV3HostCanServe(string testDir)
    {
        var deployed = DeployedXunitV3Core(testDir);
        return XunitV3HostCanBind(deployed)
            && (!UsesXunitDriver(deployed) || File.Exists(Path.Combine(testDir, "xunit.v3.runner.common.dll")));
    }

    public static TestHostInfo Info(string host) => host switch
    {
        "xunit" => new TestHostInfo(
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
        "mtp" or "tunit" =>
            new TestHostInfo(
                host,
                ColdViaWorker: false,
                UsesMtpPlatform: true,
                RequiresVsTestAdapters: false),
        _ => throw new InvalidOperationException(
                $"unknown host '{host}' (expected one of: {string.Join(", ", KnownHosts)})"),
    };

    /// <summary>The *TestAdapter.dll files beside the tests, in name order — the VSTest host's marker and
    /// its load list (xunit.runner.visualstudio.testadapter.dll, NUnit3.TestAdapter.dll,
    /// Microsoft.VisualStudio.TestPlatform.MSTest.TestAdapter.dll, MSTest.TestAdapter.dll, ...). The name must
    /// END in TestAdapter.dll, VSTest's own rule: a name that only contains it is MSTest's
    /// MSTestAdapter.PlatformServices*.dll, a dependency the adapter resolves itself, and loading it ahead of the
    /// adapter crashed MSTest 2.x discovery (#762). Name order, because directory order changes as the build
    /// rewrites the output dir, and the load order must not change with it.</summary>
    public static string[] AdapterFiles(string testDir) =>
        Directory.Exists(testDir)
            ? Directory.GetFiles(testDir, "*.dll")
                .Where(f => Path.GetFileName(f).EndsWith("testadapter.dll", StringComparison.OrdinalIgnoreCase))
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : Array.Empty<string>();

    /// <summary>The filter for a bare cold `dotnet exec tests.dll` that runs exactly
    /// <paramref name="selection"/>, spelled for whatever runner that exec invokes, and naming the classes it
    /// resolved to among <paramref name="classes"/> rather than passing its patterns on (see
    /// <see cref="TestSelection"/>). Passing xUnit's native `-class` to an MTP assembly (TUnit, or xUnit v3 built
    /// for MTP) makes it reject the option and exit non-zero, scoring the mutant Killed spuriously; an unknown
    /// runner gets nothing, which the run refuses before it starts (<see cref="ColdExecCanFilter"/>).</summary>
    public static string[] ColdExecFilterArgs(string testDir, TestSelection selection, IReadOnlyList<string> classes)
    {
        // TUnit first, as in Resolve: its engine means a TUnit entry point, while xunit.v3.core beside it is some
        // reference's dependency (mutato's own Cli.Tests), and TUnit rejects xUnit's `-class`.
        if (IsTUnitSuite(testDir))
        {
            return ["--treenode-filter", selection.TUnitTreeFilter(classes)];
        }

        // Then xUnit v3: even with an mtp-v2 adapter deployed, `dotnet exec tests.dll`
        // enters xunit's native in-proc console runner, which takes `-class` and REJECTS
        // `--filter-class` (exits non-zero -> every cold mutant scored Killed spuriously;
        // seen on the Brighter port). The mtp flavour only drives under an MTP host.
        if (File.Exists(Path.Combine(testDir, "xunit.v3.core.dll")))
        {
            return selection.XunitClassArgs(classes, DeployedXunitV3Core(testDir));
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
    /// <paramref name="classes"/>.</summary>
    public static string[] MtpFilterArgs(string testDir, TestSelection selection, IReadOnlyList<string> classes)
    {
        if (IsTUnitSuite(testDir))
        {
            return ["--treenode-filter", selection.TUnitTreeFilter(classes)];
        }

        if (File.Exists(Path.Combine(testDir, "xunit.v3.mtp-v2.dll"))
            || File.Exists(Path.Combine(testDir, "xunit.v3.mtp-v1.dll")))
        {
            return selection.XunitMtpClassArgs(classes);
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

    /// <summary>Build the warm host for the child's protocol loop. The tunit → mtp fallback
    /// decision lives HERE: a suite whose TUnit the in-process driver cannot bind sends the WHOLE
    /// run to the MTP host so verdicts are never silently wrong.</summary>
    /// <returns>The host, the name it goes by, and why that differs from
    /// <paramref name="hostKind"/> when it does.</returns>
    public static async Task<(ITestHost Host, string Name, string? FallbackReason)> CreateWarmHostAsync(
        string hostKind, string testDll, TestSelection? selection)
    {
        switch (hostKind)
        {
#if MUTATO_AGENT
            // The test-owned agent carries no copy of a framework: the 3.x xUnit and VSTest hosts bind mutato's
            // own packages, so they stay on the classic worker until they have drivers of their own.
            case "xunit":
                return (await XunitDriverHost.CreateAsync(testDll, selection), hostKind, null);
#else
            case "xunit":
                return (UsesXunitDriver(DeployedXunitV3Core(Path.GetDirectoryName(testDll)!))
                    ? await XunitDriverHost.CreateAsync(testDll, selection)
                    : await XunitV3Host.CreateAsync(testDll, selection), hostKind, null);
            case "vstest":
                return (VsTestHost.Create(testDll, selection), hostKind, null);
#endif
            case "nunit":
                return (NUnitHost.Create(testDll, selection), hostKind, null);
            case "tunit":
                try
                {
                    return (await TUnitRunnerHost.CreateAsync(testDll, selection), hostKind, null);
                }
                catch (Exception e) when (e is TypeLoadException or MissingMemberException or FileLoadException or FileNotFoundException or System.Reflection.TargetInvocationException)
                {
                    // The suite's TUnit or MTP has moved an internal the driver binds. The MTP host
                    // runs every TUnit, so the run goes there.
                    var reason = $"the in-process TUnit driver could not bind this suite ({e.GetType().Name}: {e.Message})";
                    Console.Error.WriteLine($"[tunit] {reason} — falling back to the MTP host for this run.");
                    return (MtpHost.Create(testDll, selection), "mtp", reason);
                }
            case "mtp":
                // The driver loads in a test-rooted ALC where the suite's own MTP wins the
                // bind (see IsolatedMtpHost).
                return (MtpHost.Create(testDll, selection), hostKind, null);
            default:
                // A wiring assertion, not a user error: GateHost validated --host in the
                // parent, so an unknown string here means the spawn recipe and this switch
                // have drifted.
                throw new InvalidOperationException(
                    $"no warm host for '{hostKind}' (expected one of: {string.Join(", ", KnownHosts)})");
        }
    }

    /// <summary>The cold one-shot entry, for the hosts whose <see cref="TestHostInfo.ColdViaWorker"/>
    /// is set. Explicit, not a catch-all: routing an unimplemented host into the wrong runner
    /// would report a confident verdict from a suite that never ran. The orchestrator only
    /// sends hosts listed here, so the throw is a wiring assertion.</summary>
    public static async Task<int> RunColdAsync(
        string hostKind,
        string testDll,
        TestSelection? selection) => hostKind switch
        {
#if MUTATO_AGENT
            "nunit" => await NUnitHost.RunCold(testDll, selection),
            "xunit" => await XunitDriverHost.RunCold(testDll, selection),
#else
            "vstest" => await VsTestHost.RunCold(testDll, selection),
            "nunit" => await NUnitHost.RunCold(testDll, selection),
            "xunit" => UsesXunitDriver(DeployedXunitV3Core(Path.GetDirectoryName(testDll)!))
                ? await XunitDriverHost.RunCold(testDll, selection)
                : await XunitV3Worker.RunCold(testDll, selection),
#endif
            _ => throw new InvalidOperationException($"no cold runner for host '{hostKind}'"),
        };
}
