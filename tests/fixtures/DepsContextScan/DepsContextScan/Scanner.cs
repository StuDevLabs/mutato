using System.Reflection;
using Microsoft.Extensions.DependencyModel;

namespace DepsContextScan;

// Carter-shaped module discovery: resolve the APP's DependencyContext (the entry
// assembly's deps.json) and scan its runtime libraries for the one that references this
// library. Under a real test run the application deps file handed to the host is the
// TEST project's deps.json, so the test assembly is in the graph; the in-process warm
// worker must present the same view.
public static class Scanner
{
    public static bool AppGraphHasLibraryReferencingThis(string libraryName)
    {
        var ctx = DependencyContext.Load(Assembly.GetEntryAssembly()!);
        if (ctx is null)
        {
            return false;
        }

        return ctx.RuntimeLibraries.Any(l =>
            string.Equals(l.Name, libraryName, StringComparison.OrdinalIgnoreCase)
            && l.Dependencies.Any(d => d.Name == "DepsContextScan"));
    }

    // Ordinary mutatable logic so the fixture yields real warm verdicts (a kill and a
    // covered survivor); the point of the fixture is the deps-context guard above.
    public static int Add(int a, int b) => a + b;

    // Deliberately only partially pinned by the tests -> its mutant survives.
    public static int Scale(int n) => n * 2;
}
