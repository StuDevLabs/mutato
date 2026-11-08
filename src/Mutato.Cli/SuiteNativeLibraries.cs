using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

namespace Mutato.Cli;

/// <summary>
/// Resolves the suite's native libraries the way its own launch would. A `dotnet test` or `dotnet run`
/// of the test project starts the runtime with the TEST's deps.json, so the host adds every
/// <c>runtimes/&lt;rid&gt;/native</c> folder it names to the native search path, and a DllImport of a
/// library shipped only there (SQLitePCLRaw's <c>e_sqlite3</c>, under Microsoft.Data.Sqlite) loads.
/// The worker is <c>dotnet exec Mutato.Cli.dll</c>: the runtime's native search path is mutato's, and
/// the load contexts the suite lands in resolve managed assemblies from the test's deps.json but
/// nothing resolved its native assets, so such a DllImport failed in every in-process host
/// (thomhurst/Kevlar's EF Core tests: "The type initializer for 'SqliteConnection' threw").
///
/// <see cref="Install"/> hooks the Default context, where tunit-direct, mtp-inproc and the shared
/// vstest tier load the suite; the test-rooted contexts call <see cref="Resolve"/> from their own
/// <c>LoadUnmanagedDll</c>. Either way the suite's answer is asked for only after the runtime's own
/// probing has run (Default) or for a library the suite's graph names (test-rooted contexts), as a
/// testhost would.
/// </summary>
internal static class SuiteNativeLibraries
{
    private static AssemblyDependencyResolver? suite;

    /// <summary>Points the worker at the suite whose native assets it resolves, and hooks the Default
    /// context's last-chance native resolution. Call once, before any host loads the suite.</summary>
    public static void Install(string testDll)
    {
        suite = TryResolver(testDll);
        AssemblyLoadContext.Default.ResolvingUnmanagedDll += Load;
    }

    /// <summary>Hooks another context the worker creates for the suite's assemblies.</summary>
    public static void Hook(AssemblyLoadContext context) => context.ResolvingUnmanagedDll += Load;

    /// <summary>The path of a native library the installed suite's deps.json names, or null.</summary>
    public static string? Resolve(string libraryName) => suite?.ResolveUnmanagedDllToPath(libraryName);

    /// <summary>A resolver over a test assembly's deps.json; null when it has none to read.</summary>
    public static AssemblyDependencyResolver? TryResolver(string testDll)
    {
        try
        {
            return new AssemblyDependencyResolver(testDll);
        }
        catch (InvalidOperationException)
        {
            return null; // no deps.json beside the tests
        }
    }

    private static IntPtr Load(Assembly requester, string libraryName)
    {
        var path = Resolve(libraryName);
        return path is not null && NativeLibrary.TryLoad(path, out var handle) ? handle : IntPtr.Zero;
    }
}
