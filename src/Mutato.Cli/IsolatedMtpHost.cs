using System.Reflection;
using System.Runtime.Loader;
using Mutato.HostContract;

namespace Mutato.Cli;

/// <summary>
/// How the MTP host loads its driver (--host mtp): inside a test-rooted
/// AssemblyLoadContext instead of the default context. Inside that child context the
/// suite's OWN Microsoft.Testing.Platform is the only MTP — the driver's compiled MTP
/// version is an API floor that rolls forward onto it, never a runtime ceiling, so
/// mutato's baked MTP need not be >= every adapter's
/// (docs/PROPOSAL-ALC-ISOLATED-MTP-HOST.md; renovate #64 is the canonical symptom).
/// The host talks to the driver purely through the corlib-only Mutato.HostContract
/// interfaces, which resolve to the same shared assembly in both contexts — plain
/// virtual calls, no MTP type crosses.
/// </summary>
internal static class IsolatedMtpHost
{
    public static IMutatoDriver CreateDriver(string testDll) =>
        Create<IMutatoDriver>(testDll, "Mutato.MtpDriver", "Mutato.MtpDriver.MtpTestDriver");

    /// <summary>The same loading for the xUnit v3 4.x driver: the suite's own xUnit wins the bind.</summary>
    public static IMutatoXunitDriver CreateXunitDriver(string testDll) =>
        Create<IMutatoXunitDriver>(testDll, "Mutato.XunitDriver", "Mutato.XunitDriver.XunitTestDriver");

    /// <summary>The same loading for the in-process TUnit driver: the suite's own TUnit wins the bind.</summary>
    public static IMutatoTUnitDriver CreateTUnitDriver(string testDll) =>
        Create<IMutatoTUnitDriver>(testDll, "Mutato.MtpDriver", "Mutato.MtpDriver.TUnitSessionDriver");

    /// <summary>The context a driver and the suite's framework load in. In the test-owned agent that is the process's
    /// default context: the process is the suite's own, so its trusted assemblies are the suite's and nothing of
    /// mutato's can shadow them. In the classic worker, a test-rooted child context (below).</summary>
    internal static AssemblyLoadContext TestContext(string testPath, string mutatoBin) =>
#if MUTATO_AGENT
        SuiteBoundLoadContext.Instance;
#else
        new TestScopedLoadContext(testPath, mutatoBin);
#endif

    private static T Create<T>(string testDll, string driverAssembly, string implementation)
    {
        var mutatoBin = Path.GetDirectoryName(typeof(IsolatedMtpHost).Assembly.Location)!;
        var testPath = Path.GetFullPath(testDll);
        var alc = TestContext(testPath, mutatoBin);
        var driverAsm = alc.LoadFromAssemblyPath(Path.Combine(mutatoBin, driverAssembly + ".dll"));
        var implType = driverAsm.GetType(implementation, throwOnError: true)!;
        // The cast works because the interface lives in Mutato.HostContract, which the
        // child context defers to the default context — one shared type identity.
        return (T)Activator.CreateInstance(implType, testPath)!;
    }
}

/// <summary>
/// The combined resolver (proposal §4.4). Routing policy, in order:
///   1. Mutato.HostContract → defer to the default context (shared identity — this is
///      what makes host↔driver calls ordinary virtual calls).
///   2. The test's own dependency graph (AssemblyDependencyResolver over the test
///      dll's deps.json) — MTP, the framework adapter, the test assembly's transitive
///      closure. The closest thing to a real testhost's view.
///   3. A file beside the test dll (covers anything the deps graph doesn't name —
///      mirrors the worker's long-standing test-dir probe).
///   4. Microsoft.Testing.* ONLY: mutato's bin, loaded INTO the child context — the
///      driver still needs a platform when a suite somehow deploys none. Never wider:
///      a broad mutato-bin fallback would quietly re-introduce mutato's copies.
///   5. null → the default context (framework assemblies, corlib).
/// Native libraries resolve from the same deps.json (LoadUnmanagedDll).
/// </summary>
internal sealed class TestScopedLoadContext : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver? _testResolver;
    private readonly string _testDir;
    private readonly string _mutatoBin;

    public TestScopedLoadContext(string testDll, string mutatoBin) : base(
            name: "mutato-test-scope",
            isCollectible: false) // worker-lifetime, deliberately non-collectible
    {
        _testDir = Path.GetDirectoryName(testDll)!;
        _mutatoBin = mutatoBin;
        _testResolver = SuiteNativeLibraries.TryResolver(testDll); // null: dir probing still applies
    }

    /// <summary>The suite's native libraries from its deps.json (runtimes/&lt;rid&gt;/native), as
    /// the test project's own launch finds them; see <see cref="SuiteNativeLibraries"/>.</summary>
    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        var path = _testResolver?.ResolveUnmanagedDllToPath(unmanagedDllName);
        return path is null ? IntPtr.Zero : LoadUnmanagedDllFromPath(path);
    }

    protected override Assembly? Load(AssemblyName name)
    {
        if (name.Name is "Mutato.HostContract")
        {
            return null; // the parent's: the contract is shared
        }

        var path = _testResolver?.ResolveAssemblyToPath(name);
        if (path is null)
        {
            var beside = Path.Combine(_testDir, name.Name + ".dll");
            if (File.Exists(beside))
            {
                path = beside;
            }
        }

        if (path is null && name.Name!.StartsWith("Microsoft.Testing.", StringComparison.Ordinal))
        {
            var ours = Path.Combine(_mutatoBin, name.Name + ".dll");
            if (File.Exists(ours))
            {
                path = ours;
            }
        }

        return path is null ? null : LoadFromAssemblyPath(path);
    }
}

#if MUTATO_AGENT
/// <summary>
/// The test-owned agent's context for a framework driver. The process is the suite's, so the suite's assemblies are
/// already the default context's; this context holds the driver alone and answers each of its references with the
/// default context's copy BY SIMPLE NAME, so a driver compiled against a newer framework than the suite ships (the MTP
/// driver's 2.3.1 on Pidgin's 2.1.0) binds the suite's copy, as the classic worker's test-rooted context does, and every
/// type stays one identity with the suite's. The default context itself would refuse the older copy.
/// </summary>
internal sealed class SuiteBoundLoadContext() : AssemblyLoadContext(Mutato.HostContract.TestEntry.SuiteBoundContext)
{
    public static readonly SuiteBoundLoadContext Instance = new();

    protected override Assembly? Load(AssemblyName name)
    {
        try
        {
            return Default.LoadFromAssemblyName(new AssemblyName(name.Name!));
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }
}
#endif
