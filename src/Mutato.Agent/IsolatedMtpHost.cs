using System.Reflection;
using System.Runtime.Loader;
using Mutato.HostContract;

namespace Mutato.Cli;

/// <summary>
/// How the hosts load their framework drivers (MTP, TUnit, xUnit v3 3.x and 4.x, VSTest): each driver is compiled
/// against its framework family's oldest supported version and loads into <see cref="SuiteBoundLoadContext"/>, where
/// every framework reference binds the suite's own copy. A driver's compiled version is an API floor that rolls
/// forward onto the suite's, never a ceiling. The host talks to the driver
/// purely through the corlib-only Mutato.HostContract interfaces, which resolve to one shared assembly: plain virtual
/// calls, no framework type crosses.
/// </summary>
internal static class IsolatedMtpHost
{
    public static IMutatoDriver CreateDriver(string testDll, bool mstest) =>
        Create<IMutatoDriver>(testDll, "Mutato.MtpDriver", "Mutato.MtpDriver.MtpTestDriver", mstest);

    /// <summary>The same loading for the xUnit v3 4.x driver: the suite's own xUnit wins the bind.</summary>
    public static IMutatoXunitDriver CreateXunitDriver(string testDll) =>
        Create<IMutatoXunitDriver>(testDll, "Mutato.XunitDriver", "Mutato.XunitDriver.XunitTestDriver");

    /// <summary>The same loading for the in-process TUnit driver: the suite's own TUnit wins the bind.</summary>
    public static IMutatoTUnitDriver CreateTUnitDriver(string testDll) =>
        Create<IMutatoTUnitDriver>(testDll, "Mutato.MtpDriver", "Mutato.MtpDriver.TUnitSessionDriver");

    /// <summary>The xUnit v3 3.x driver: the same source as the 4.x one, compiled against the 3.x floor.</summary>
    public static IMutatoXunitDriver CreateXunit3Driver(string testDll) =>
        Create<IMutatoXunitDriver>(testDll, "Mutato.Xunit3Driver", "Mutato.XunitDriver.XunitTestDriver");

    /// <summary>The xUnit v2 driver: the suite's own xunit.execution.dotnet.dll wins the bind.</summary>
    public static IMutatoXunit2Driver CreateXunit2Driver(string testDll) =>
        Create<IMutatoXunit2Driver>(testDll, "Mutato.Xunit2Driver", "Mutato.Xunit2Driver.Xunit2TestDriver");

    /// <summary>The VSTest driver: the suite's own adapters, through the suite's own ObjectModel.</summary>
    public static IMutatoVsTestDriver CreateVsTestDriver(string testDll) =>
        Create<IMutatoVsTestDriver>(testDll, "Mutato.VsTestDriver", "Mutato.VsTestDriver.VsTestDriver");

    /// <summary>The context a driver loads in: see <see cref="SuiteBoundLoadContext"/>.</summary>
    internal static AssemblyLoadContext TestContext => SuiteBoundLoadContext.Instance;

    private static T Create<T>(string testDll, string driverAssembly, string implementation, params object[] args)
    {
        var mutatoBin = Path.GetDirectoryName(typeof(IsolatedMtpHost).Assembly.Location)!;
        var testPath = Path.GetFullPath(testDll);
        var driverAsm = TestContext.LoadFromAssemblyPath(Path.Combine(mutatoBin, driverAssembly + ".dll"));
        var implType = driverAsm.GetType(implementation, throwOnError: true)!;
        // The cast works because the interface lives in Mutato.HostContract, which the driver's context binds from the
        // default context: one shared type identity.
        return (T)Activator.CreateInstance(implType, [testPath, .. args])!;
    }
}

/// <summary>
/// The agent's context for a framework driver. The process is the suite's, so the suite's assemblies are
/// already the default context's; this context holds the driver alone and answers each of its references with the
/// default context's copy BY SIMPLE NAME, so a driver compiled against a newer framework than the suite ships binds
/// the suite's copy, and every type stays one identity with the suite's. The
/// default context itself would refuse the older copy. Version floors stay real: an API missing from the suite's copy
/// still fails at the call.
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
