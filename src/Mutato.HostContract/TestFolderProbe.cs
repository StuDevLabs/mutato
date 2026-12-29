using System.Runtime.Loader;

namespace Mutato.HostContract;

/// <summary>
/// What testhost does for a VSTest run: answer a name nothing else bound with the file of that name beside the tests.
/// It is what makes two kinds of suite green under <c>dotnet test</c>:
/// <list type="bullet">
/// <item>One whose deployed copy of a dependency is older than an assembly was compiled against, which the runtime
/// refuses. Any older version is accepted, as testhost accepts it.</item>
/// <item>One whose adapter package copies its own dependencies there without a deps.json entry (NUnit3TestAdapter's
/// nunit.engine.api, xunit.runner.visualstudio's runner utilities).</item>
/// </list>
/// For the hosts that stand in for testhost only: an xUnit v3, TUnit or MTP suite runs as its own app, where nothing
/// probes and such a name fails without mutato too.
/// </summary>
public static class TestFolderProbe
{
    /// <summary>Only names the default context failed to bind reach the handler, so it never replaces a copy the
    /// suite's deps.json binds. It does run before the suite's own <see cref="AppDomain.AssemblyResolve"/> handlers:
    /// testhost probes on the same event, so a copy beside the tests beats theirs under <c>dotnet test</c> too. Install
    /// it before anything loads the test assembly's types.</summary>
    public static void Install(string testDir)
    {
        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            var path = name.Name is null ? null : Path.Combine(testDir, name.Name + ".dll");
            if (path is null || !File.Exists(path))
            {
                return null;
            }

            // A native or corrupt file, or one whose identity clashes with a loaded one, stays unresolved: throwing out
            // of a Resolving handler would fail the original load with this exception instead.
            try
            {
                return context.LoadFromAssemblyPath(path);
            }
            catch
            {
                return null;
            }
        };
    }
}
